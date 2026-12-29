using Avalonia.Media;
using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class ChatBannerTests
{
    [Theory]
    [InlineData(0, -6)]
    [InlineData(350, 4)]
    [InlineData(700, 14)]
    [InlineData(1399, 33.97142857142857)]
    [InlineData(1400, double.PositiveInfinity)]
    [InlineData(2399, double.PositiveInfinity)]
    [InlineData(2400, -6)]
    [InlineData(5500, 14)]
    public void SweepUsesCliPhaseAndCadence(int milliseconds, double expected)
    {
        Assert.Equal(expected, ChatBanner.SweepHead(TimeSpan.FromMilliseconds(milliseconds)), 9);
        Assert.Equal(TimeSpan.FromMilliseconds(33), ChatBanner.TickInterval);
    }

    [Fact]
    public void ShimmerUsesHalfCellLeanAndBothColorRamps()
    {
        Color primary = Color.FromRgb(10, 20, 30), bright = Color.FromRgb(110, 120, 130), peak = Color.FromRgb(210, 220, 230);
        Color At(double head, int row, int col) => ChatBanner.CellColor(primary, bright, peak, head, row, col);
        Assert.Equal(peak, At(9.5, 0, 10));
        Assert.Equal(peak, At(10.5, 1, 10));
        Assert.Equal(bright, At(7, 0, 10));
        Assert.Equal(Color.FromRgb(90, 100, 110), At(6.5, 0, 10));
        Assert.Equal(Color.FromRgb(170, 180, 190), At(9.5, 1, 10));
        Assert.Equal(primary, At(4.5, 0, 10));
        Assert.Equal(primary, At(double.PositiveInfinity, 0, 10));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("1.0.0+build", null)]
    [InlineData("2.3.4-beta+build", "v2.3.4-beta")]
    public void VersionOmitsUnstampedBuilds(string? version, string? expected) =>
        Assert.Equal(expected, ChatBanner.DisplayVersion(version));
}
