using Xunit;
using Wire = global::Agent;

namespace Cercano.Desktop.Tests;

public sealed class SavedBlocksTests
{
    [Fact]
    public void ReadsOrderedTextAndInlineImageWithoutUsingFlatContent()
    {
        const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a1uoAAAAASUVORK5CYII=";
        var turn = new Wire.PersistedTurn
        {
            Content = "flat summary",
            ContentJson = $$"""
                [
                  {"type":"text","text":"before\n"},
                  {"type":"image","media_type":"image/png","image_data":"{{png}}"},
                  {"type":"reasoning","reasoning_data":"private"},
                  {"type":"tool_result","content":"private"},
                  {"type":"text","text":" after"}
                ]
                """
        };

        Assert.Collection(SavedBlocks.Read(turn),
            block => AssertText(block, "before\n"),
            block =>
            {
                Assert.Empty(block.Text);
                Assert.Equal("image/png", block.MediaType);
                Assert.Equal(Convert.FromBase64String(png), block.Data);
            },
            block => AssertText(block, " after"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \n")]
    [InlineData("[{\"type\":\"text\",\"text\":\"private\"},")]
    [InlineData("{\"type\":\"text\",\"text\":\"private\"}")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("[null, 1, {\"type\":\"tool_use\",\"input\":\"private\"}, {\"type\":\"text\",\"text\":42}]")]
    public void UsesOnlyFlatContentWhenThereAreNoDisplayableBlocks(string json)
    {
        AssertText(Assert.Single(SavedBlocks.Read(new() { ContentJson = json, Content = "legacy" })), "legacy");
        Assert.Empty(SavedBlocks.Read(new() { ContentJson = json }));
    }

    [Theory]
    [InlineData("\"media_type\":\"image/png\",\"image_url\":\"https://example.test/private\"", "[Image unavailable]")]
    [InlineData("\"media_type\":\"image/png\",\"image_data\":\"private!\"", "[Image has malformed base64]")]
    [InlineData("\"media_type\":\"image/png\",\"image_data\":\"AQ=\"", "[Image has malformed base64]")]
    [InlineData("\"media_type\":\"image/png\",\"image_data\":\"\\uD800\"", "[Image has malformed base64]")]
    [InlineData("\"media_type\":\"image/png\",\"image_data\":\"\"", "[Image unavailable]")]
    [InlineData("\"media_type\":\"image/png\",\"image_data\":\" \\t\"", "[Image unavailable]")]
    [InlineData("\"media_type\":\"image/png\",\"image_data\":null", "[Image unavailable]")]
    [InlineData("\"media_type\":\"image/png\",\"image_data\":{\"private\":true}", "[Image unavailable]")]
    [InlineData("\"media_type\":\"image/svg+xml\",\"image_data\":\"private!\"", "[Image unavailable]")]
    [InlineData("\"image_data\":\"QUJD\"", "[Image unavailable]")]
    public void UsesSafeInOrderPlaceholderForInvalidOrExternalImages(string imageFields, string placeholder)
    {
        var turn = new Wire.PersistedTurn
        {
            Content = "flat summary",
            ContentJson = $$"""
                [{"type":"image",{{imageFields}}},{"type":"text","text":"after"}]
                """
        };

        Assert.Collection(SavedBlocks.Read(turn),
            block => AssertText(block, placeholder),
            block => AssertText(block, "after"));
    }

    [Fact]
    public void EnforcesExactAggregateBudgetWithoutChargingRejectedImages()
    {
        const int budget = 32 * 1024 * 1024;
        // Each large block is 16 MiB minus one byte. The reader recovers bytes, not pixels.
        var part = new string('A', ((budget / 2 - 1) / 3) * 4);
        var turn = new Wire.PersistedTurn
        {
            ContentJson = $$"""
                [
                  {"type":"image","media_type":"image/png","image_data":"{{part}}"},
                  {"type":"image","media_type":"image/png","image_data":"{{part}}"},
                  {"type":"image","media_type":"image/png","image_data":"AAAA"},
                  {"type":"image","media_type":"image/png","image_data":"AAA="},
                  {"type":"image","media_type":"image/png","image_data":"AA=="},
                  {"type":"text","text":"after"}
                ]
                """
        };

        Assert.Collection(SavedBlocks.Read(turn),
            block => Assert.Equal(budget / 2 - 1, block.Data?.Length),
            block => Assert.Equal(budget / 2 - 1, block.Data?.Length),
            block => AssertText(block, "[Image exceeds saved turn limit]"),
            block => Assert.Equal(2, block.Data?.Length),
            block => AssertText(block, "[Image exceeds saved turn limit]"),
            block => AssertText(block, "after"));
    }

    [Fact]
    public void ToolResultImagesGoToTheirCallAndNeverIntoTheTurn()
    {
        const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a1uoAAAAASUVORK5CYII=";
        var image = $$"""{"type":"image","media_type":"image/png","image_data":"{{png}}"}""";
        var turn = new Wire.PersistedTurn
        {
            ContentJson = $$"""
                [
                  {"type":"tool_result","tool_use_id":"a","content":"x"},{{image}},
                  {"type":"tool_result","tool_use_id":"b","content":"y"},{{image}},{{image}},
                  {"type":"tool_result","content":"no id"},{{image}},
                  {"type":"text","text":"caption"},{{image}}
                ]
                """
        };
        var tools = new Dictionary<string, List<SavedBlock>>();
        var blocks = SavedBlocks.Read(turn, out var hasImages, tools);

        Assert.True(hasImages); // only the image after the text block stays in the turn
        Assert.Collection(blocks, block => AssertText(block, "caption"), block => Assert.NotNull(block.Data));
        Assert.Equal(["a", "b"], tools.Keys.Order());
        Assert.Single(tools["a"]);
        Assert.Equal(2, tools["b"].Count);

        // Without a sink the existing reader is unchanged: every image stays in order.
        Assert.Equal(5, SavedBlocks.Read(turn, out _).Count(b => b.Data != null));
    }

    private static void AssertText(SavedBlock block, string text) =>
        Assert.Equal(new SavedBlock(text, "text/plain", null), block);
}
