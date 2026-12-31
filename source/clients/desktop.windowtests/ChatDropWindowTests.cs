using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using Xunit;

namespace Cercano.Desktop.WindowTests;

public class ChatDropWindowTests
{
    public static TheoryData<string> MainAreas => new() { "message", "transcript-blank", "input-blank", "prompt" };

    [AvaloniaTheory]
    [MemberData(nameof(MainAreas))]
    public async Task ImageDroppedOnMainConversationAttachesOnceWithoutSending(string area)
    {
        var path = Png();
        var vm = new WorkspaceViewModel { Draft = "ab" };
        if (area == "message")
            for (int i = 0; i < 40; i++) vm.Transcript.Append(new($"row-{i}", TranscriptKind.Assistant, $"Synthetic message {i}"));
        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            Settle(window);
            var rows = vm.Transcript.Count;
            var composer = window.FindControl<ChatEditor>("Composer")!;
            ((TextBox)composer.Child!).CaretIndex = 2; // drops insert at the prompt caret, like + Image
            var (target, at) = area switch
            {
                "message" => (window.FindControl<Control>("MainHistory")!, new Point(60, 20)),
                "transcript-blank" => (window.FindControl<Control>("MainHistory")!, (Point?)null),
                "input-blank" => (window.FindControl<Control>("ChatInput")!, new Point(4, 4)),
                _ => ((Control)composer, (Point?)null),
            };
            var hit = HitAt(window, target, at);
            Assert.Equal(area == "prompt", hit.FindAncestorOfType<ChatEditor>(includeSelf: true) == composer);
            await Drop(window, target, path, at);
            Assert.Equal("ab[image 1]", vm.Draft);
            Assert.Single(vm.Thumbnails);
            Assert.Equal(rows, vm.Transcript.Count);
            Assert.Equal("ab[image 1]", vm.Draft);
        }
        finally { window.Close(); File.Delete(path); }
    }

    public static TheoryData<string> Excluded => new() { "sidebar", "preview", "tab-strip", "task-tab", "viewer" };

    [AvaloniaTheory]
    [MemberData(nameof(Excluded))]
    public async Task DropsOutsideMainConversationOrWithoutPermissionAreIgnored(string scenario)
    {
        var path = Png();
        var vm = new WorkspaceViewModel { Draft = "ab" };
        if (scenario == "viewer") await vm.WatchAsync(new EmptyViewer(), default);
        var window = new MainWindow { DataContext = vm };
        window.Show();
        try
        {
            if (scenario == "preview" && !window.FindControl<Control>("PreviewPane")!.IsVisible)
                window.FindControl<ToggleButton>("PreviewToggle")!.IsChecked = true;
            if (scenario == "task-tab")
            {
                var tab = new TaskTab(1, "task", "child", WorkspaceViewModel.NewTaskRows(), () => { }, () => { });
                typeof(WorkspaceViewModel).GetMethod("SwitchTab", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(vm, [tab]);
                Assert.False(vm.ShowComposer);
            }
            Settle(window);
            var target = window.FindControl<Control>(scenario switch
            {
                "sidebar" => "ChatList",
                "preview" => "PreviewPane",
                "tab-strip" => "MainTab",
                "task-tab" => "TaskHistory",
                _ => "MainHistory",
            })!;
            Assert.True(target.IsEffectivelyVisible, scenario);
            await Drop(window, target, path);
            Assert.Equal("ab", vm.Draft);
            Assert.Empty(vm.Thumbnails);
        }
        finally { window.Close(); File.Delete(path); }
    }

    private static string Png()
    {
        var path = Path.Combine(AppContext.BaseDirectory, $"dropped {Guid.NewGuid()}.png");
        using var pixels = new SKBitmap(8, 6);
        pixels.Erase(SKColors.Red);
        using var png = pixels.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, png.ToArray());
        return path;
    }

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(); // hit testing reads the rendered scene
    }

    private static Point WindowPoint(MainWindow window, Control target, Point? at) =>
        target.TranslatePoint(at ?? new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;

    private static Visual HitAt(MainWindow window, Control target, Point? at) =>
        Assert.IsAssignableFrom<Visual>(window.InputHitTest(WindowPoint(window, target, at)));

    private static async Task Drop(MainWindow window, Control target, string path, Point? at = null)
    {
        var file = await window.StorageProvider.TryGetFileFromPathAsync(new Uri(path));
        Assert.NotNull(file);
        var data = new DataTransfer();
        data.Add(DataTransferItem.CreateFile(file!));
        var point = WindowPoint(window, target, at);
        const DragDropEffects allowed = DragDropEffects.Copy | DragDropEffects.Move;
        window.DragDrop(point, RawDragEventType.DragEnter, data, allowed, RawInputModifiers.None);
        window.DragDrop(point, RawDragEventType.DragOver, data, allowed, RawInputModifiers.None);
        window.DragDrop(point, RawDragEventType.Drop, data, allowed, RawInputModifiers.None);
        // The drop handler reads the file off the UI thread; give it time to land (or not).
        for (var i = 0; i < 30; i++) await Task.Delay(10);
    }

    private sealed class EmptyViewer : IReplyViewer
    {
        public IAsyncEnumerable<Agent.StreamProcessResponse> Replies(CancellationToken token) =>
            AsyncEnumerable.Empty<Agent.StreamProcessResponse>();
        public Task<Agent.GetConversationTurnsResponse> Snapshot(CancellationToken token) =>
            throw new NotSupportedException();
    }
}
