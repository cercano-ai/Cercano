using Xunit;
namespace Cercano.Desktop.Tests;
public class ApprovalAlertsTests
{
    [Fact]
    public async Task OnlyExplicitOptInRequestsPermissionAndOnlyBackgroundNotifies()
    {
        var path = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString());
        int asks = 0, posts = 0;
        bool background = true;
        ApprovalAlerts Load() => new(path, () => Task.FromResult(++asks > 1), () => posts++, () => background);
        try
        {
            var alerts = Load();
            alerts.Pending();
            Assert.Equal(0, asks);
            Assert.False(await alerts.SetAsync(true));
            alerts.Pending();
            Assert.False(Load().Enabled);
            Assert.True(await alerts.SetAsync(true));
            background = false;
            Load().Pending();
            Assert.Equal(0, posts);
            background = true;
            Load().Pending();
            Assert.True(await alerts.SetAsync(false));
            Load().Pending();
            Assert.Equal(1, posts);
            Assert.Equal(2, asks);
        }
        finally { File.Delete(path); }
    }
}
