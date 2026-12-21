using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class WorkspaceImageTests
{
    [Fact]
    public async Task RestoresOnlyExplicitSelectionAndRejectsDetachedRows()
    {
        using var session = new History();
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        var a = new ChatSummary("a", "a", "", "");
        var b = new ChatSummary("b", "b", "", "");
        async Task Open(ChatSummary chat)
        {
            vm.Selected = chat;
            await vm.HistoryLoaded;
            Assert.Equal(1, vm.Transcript.Count);
        }
        await Open(a);
        var row = vm.Transcript[0];
        Assert.Null(vm.PreviewImage);
        Assert.Collection(row.Blocks!, x => Assert.Equal("before", x.Text), x => Assert.Equal(new byte[]{1}, x.Data),
            x => Assert.Equal("after", x.Text), x => Assert.Equal("[Image unavailable]", x.Text));
        row.OpenImage(3);
        Assert.Null(vm.PreviewImage);
        row.OpenImage(1);
        Assert.Same(row.Blocks![1], vm.PreviewImage);
        await Open(b);
        row.OpenImage(1);
        Assert.Null(vm.PreviewImage);
        await Open(a);
        Assert.Same(vm.Transcript[0].Blocks![1], vm.PreviewImage);
        vm.ClosePreview();
        await Open(b);
        await Open(a);
        Assert.Null(vm.PreviewImage);
    }

    [Fact]
    public async Task ProjectsRejectedImagesWithoutTreatingMatchingUserTextAsAnImage()
    {
        using var session = new History(new HistoryPage(false, [
            new() { Id = "invalid", Role = "user", Content = "flat summary", ContentJson = """
                [{"type":"text","text":"before"},{"type":"image","media_type":"image/png","image_data":"private!"},
                 {"type":"image","media_type":"image/png","image_url":"https://example.test/private"},
                 {"type":"text","text":"after"}]
                """ },
            new() { Id = "literal", Role = "user", Content = "[Image has malformed base64]",
                ContentJson = """[{"type":"text","text":"[Image has malformed base64]"}]""" }
        ]));
        var vm = await OpenHistoryAsync(session);

        var row = vm.Transcript[0];
        Assert.Collection(row.Blocks!,
            block => Assert.Equal("before", block.Text),
            block => Assert.Equal(new SavedBlock("[Image has malformed base64]", "text/plain", null), block),
            block => Assert.Equal(new SavedBlock("[Image unavailable]", "text/plain", null), block),
            block => Assert.Equal("after", block.Text));
        row.OpenImage(1);
        row.OpenImage(2);
        Assert.Null(vm.PreviewImage);
        Assert.Null(vm.Transcript[1].Blocks);
    }

    [Fact]
    public async Task UsesHistoryLimitPlaceholderAcrossPagesWithoutChargingRejectedImage()
    {
        // Each image fits its turn budget, but three 22 MiB images exceed the history budget.
        var encoded = new string('A', ((22 * 1024 * 1024) / 3) * 4);
        var largeImage = $$"""[{"type":"image","media_type":"image/png","image_data":"{{encoded}}"}]""";
        using var session = new History(
            new(false, [
                new() { Id = "first", Role = "user", ContentJson = largeImage },
                new() { Id = "second", Role = "user", ContentJson = largeImage }
            ]),
            new(false, [
                new() { Id = "capped", Role = "user", ContentJson = largeImage },
                new() { Id = "small", Role = "user", ContentJson = """
                    [{"type":"image","media_type":"image/png","image_data":"AQ=="}]
                    """ }
            ]));
        var vm = await OpenHistoryAsync(session);

        Assert.NotNull(Assert.Single(vm.Transcript[0].Blocks!).Data);
        Assert.NotNull(Assert.Single(vm.Transcript[1].Blocks!).Data);
        var capped = vm.Transcript[2];
        Assert.Equal(new SavedBlock("[Image exceeds saved history limit]", "text/plain", null),
            Assert.Single(capped.Blocks!));
        capped.OpenImage(0);
        Assert.Null(vm.PreviewImage);
        Assert.Equal(new byte[] { 1 }, Assert.Single(vm.Transcript[3].Blocks!).Data);
    }

    private static async Task<WorkspaceViewModel> OpenHistoryAsync(History session)
    {
        var vm = new WorkspaceViewModel();
        await vm.LoadAsync(session, "local", default);
        vm.Selected = new ChatSummary("saved", "saved", "", "");
        await vm.HistoryLoaded;
        return vm;
    }

    private sealed class History(params HistoryPage[] pages) : IAgentSession
    {
        public void Dispose() { }
        public Task SetCloudProfileKeyAsync(string name,string key,CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<ChatSummary>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<ChatSummary>>([]);
        public async IAsyncEnumerable<HistoryPage> ReadHistoryAsync(string id, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            if (pages.Length != 0)
            {
                foreach (var page in pages) yield return page;
                yield break;
            }
            yield return new(false, [new() { Id = "same-id", Role = "user", ContentJson = """
                [{"type":"text","text":"before"},{"type":"image","media_type":"image/png","image_data":"AQ=="},
                 {"type":"text","text":"after"},{"type":"image","url":"https://invalid.invalid"}]
                """ }]);
        }
    }
}
