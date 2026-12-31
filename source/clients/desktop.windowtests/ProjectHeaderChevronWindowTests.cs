using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Cercano.Desktop.WindowTests;

// Sidebar project header: the disclosure chevron must sit optically centered on the
// bold orange project name (midpoint between the name's ink top and its baseline, so
// underscores/descenders don't skew the reference), expanded and collapsed, at 1x and 2x.
public sealed class ProjectHeaderChevronWindowTests(ITestOutputHelper output)
{
    private const string Name = "glyph_jumpy_qa"; // synthetic: underscore, descenders, ascenders

    [AvaloniaFact]
    public async Task ChevronIsOpticallyCenteredOnProjectNameExpandedAndCollapsed()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var project = Path.Combine(home, "synthetic_fixture", Name);
        var session = new Session([new("one", "Typography chat", project, "")]);
        var root = Directory.CreateTempSubdirectory("desktop-chevron-");
        var model = new WorkspaceViewModel();
        await model.LoadAsync(session, "fixture", CancellationToken.None);
        await model.ConfigureNavigationAsync("fixture", new ChatNavigation(Path.Combine(root.FullName, "navigation.json")));
        model.ToggleProject(project); // Folders start folded; open it to probe both states.
        var window = new MainWindow { DataContext = model, Width = 1440, Height = 860 };
        Palette.Apply(window, Palette.Names[0]);
        try
        {
            window.Show();
            Settle(window);
            var failures = new List<string>();
            foreach (var state in new[] { "Collapse", "Expand" })
            {
                var header = Header(window, $"{state} {Name}");
                var (chevron, name) = Texts(header);
                var path = chevron.GetVisualChildren().OfType<Avalonia.Controls.Shapes.Path>().Single(p => p.IsVisible);
                Assert.Equal(((Avalonia.Media.ISolidColorBrush)name.Foreground!).Color, ((Avalonia.Media.ISolidColorBrush)path.Stroke!).Color);
                foreach (var scale in new[] { 1.0, 2.0 })
                {
                    var (chevInk, nameInk, baseline) = Probe(window, header, chevron, name, scale);
                    var optical = (nameInk.Top + baseline) / 2;
                    var line = $"state={(state == "Collapse" ? "expanded" : "collapsed")} @{scale}x " +
                               $"chevron ink {chevInk} | name ink {nameInk} baseline={baseline:F2} optical={optical:F2} " +
                               $"delta={chevInk.Center - optical:F2} | chevron box h={chevron.Bounds.Height:F2} header h={header.Bounds.Height:F2} name box h={name.Bounds.Height:F2}";
                    output.WriteLine(line);
                    if (Math.Abs(chevInk.Center - optical) > 1.0) failures.Add(line);
                }
                // Interaction preserved: clicking toggles state.
                header.Command!.Execute(null);
                Settle(window);
            }
            Assert.True(failures.Count == 0, string.Join("\n", failures));
            Assert.NotNull(Header(window, $"Collapse {Name}")); // toggled twice: back to expanded
        }
        finally
        {
            window.Close();
            root.Delete(true);
        }
    }

    private readonly record struct Span(double Top, double Bottom)
    {
        public double Center => (Top + Bottom) / 2;
        public override string ToString() => $"{Top:F2}..{Bottom:F2} c={Center:F2}";
    }

    // Renders the header button at the given scale and returns ink spans in header DIPs.
    private static (Span Chevron, Span Name, double Baseline) Probe(Window window, Button header, Control chevron, TextBlock name, double scale)
    {
        var size = new PixelSize((int)Math.Ceiling(header.Bounds.Width * scale), (int)Math.Ceiling(header.Bounds.Height * scale));
        using var bmp = new RenderTargetBitmap(size, new Vector(96 * scale, 96 * scale));
        bmp.Render(header);
        using var wb = new WriteableBitmap(size, new Vector(96 * scale, 96 * scale), Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);
        byte[] data;
        int stride;
        using (var fb = wb.Lock())
        {
            bmp.CopyPixels(new PixelRect(size), fb.Address, fb.RowBytes * size.Height, fb.RowBytes);
            stride = fb.RowBytes;
            data = new byte[stride * size.Height];
            System.Runtime.InteropServices.Marshal.Copy(fb.Address, data, 0, data.Length);
        }
        Span Ink(Control t)
        {
            var o = t.TranslatePoint(default, header)!.Value;
            int x0 = (int)(o.X * scale), x1 = (int)((o.X + t.Bounds.Width) * scale);
            int top = int.MaxValue, bottom = int.MinValue;
            for (var y = 0; y < size.Height; y++)
                for (var x = Math.Max(0, x0); x < Math.Min(size.Width, x1); x++)
                    if (data[y * stride + x * 4 + 3] > 64) { top = Math.Min(top, y); bottom = Math.Max(bottom, y + 1); break; }
            Assert.True(top != int.MaxValue, $"no ink for {t}");
            return new(top / scale, bottom / scale);
        }
        var no = name.TranslatePoint(default, header)!.Value;
        return (Ink(chevron), Ink(name), no.Y + name.Padding.Top + name.TextLayout.Baseline);
    }

    private static (Control Chevron, TextBlock Name) Texts(Button header)
    {
        var chevron = header.GetVisualDescendants().OfType<Panel>().Single(p => p.Classes.Contains("project-chevron"));
        var name = header.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("project-name") && t.Text == Name);
        return (chevron, name);
    }

    private static Button Header(Window window, string name)
    {
        Settle(window);
        return Assert.Single(window.GetVisualDescendants().OfType<Button>(),
            b => b.IsEffectivelyVisible && b.DataContext is SidebarEntry { ProjectHeader: true } e
                 && e.ProjectName == Name && AutomationProperties.GetName(b)!.StartsWith(name.Split(' ')[0] + " "));
    }

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private sealed class Session(IReadOnlyList<ChatSummary> chats) : IAgentSession
    {
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult(chats);

        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            yield return new(false, [new() { Id = $"{id}-turn", Role = "assistant", Content = "History" }]);
        }

        public Task SetCloudProfileKeyAsync(string name, string key, CancellationToken token) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
