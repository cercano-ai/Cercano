using System.Text.Json;
using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class ChatNavigationTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"cercano-navigation-{Guid.NewGuid():N}");
    private string StorePath => Path.Combine(root, "navigation.json");

    [Fact]
    public void OnlyExplicitOpensAffectRecentsAndReopeningMovesToFront()
    {
        var navigation = new ChatNavigation(StorePath);
        navigation.SetPinned("agent", "a", true);
        navigation.SetPinned("agent", "b", true);
        navigation.SetPinned("agent", "a", true);
        var beforeOpens = navigation.Get("agent");
        Assert.Equal(["a", "b"], beforeOpens.Pins);
        Assert.Empty(beforeOpens.Recents);

        navigation.RecordExplicitOpen("agent", "a");
        navigation.RecordExplicitOpen("agent", "b");
        navigation.RecordExplicitOpen("agent", "a");
        navigation.RecordExplicitOpen("agent", "a");
        navigation.SetPinned("agent", "b", false);
        navigation.PruneStale("agent", ["b", "a", "edited-but-not-opened"]);

        var snapshot = new ChatNavigation(StorePath).Get("agent");
        Assert.Equal(["a"], snapshot.Pins);
        Assert.Equal(["a", "b"], snapshot.Recents);
        Assert.Equal(["a", "b"], beforeOpens.Pins);
        Assert.Empty(beforeOpens.Recents);
    }

    [Fact]
    public void AgentPreferencesSurviveRestartAndAnotherDeviceStartsEmpty()
    {
        var navigation = new ChatNavigation(StorePath);
        navigation.SetPinned("agent-one", "shared-id", true);
        navigation.RecordExplicitOpen("agent-one", "a");
        navigation.RecordExplicitOpen("agent-two", "shared-id");
        navigation.SetPinned("agent-two", "b", true);

        var reopened = new ChatNavigation(StorePath);
        Assert.Equal(["shared-id"], reopened.Get("agent-one").Pins);
        Assert.Equal(["a"], reopened.Get("agent-one").Recents);
        Assert.Equal(["b"], reopened.Get("agent-two").Pins);
        Assert.Equal(["shared-id"], reopened.Get("agent-two").Recents);
        Assert.Empty(reopened.Get("Agent-one").Pins);
        var otherDevice = new ChatNavigation(Path.Combine(root, "other-device.json")).Get("agent-one");
        Assert.Empty(otherDevice.Pins);
        Assert.Empty(otherDevice.Recents);
    }

    [Fact]
    public void PruneAndConfirmedDeletionRemoveStaleIdsOnlyForThatAgent()
    {
        var navigation = new ChatNavigation(StorePath);
        foreach (var id in new[] { "a", "deleted", "b", "stale" })
        {
            navigation.SetPinned("agent", id, true);
            navigation.RecordExplicitOpen("agent", id);
        }
        navigation.SetPinned("other", "deleted", true);
        navigation.RecordExplicitOpen("other", "stale");

        navigation.RemoveDeleted("agent", "deleted");
        var afterDelete = new ChatNavigation(StorePath);
        Assert.Equal(["a", "b", "stale"], afterDelete.Get("agent").Pins);
        Assert.Equal(["stale", "b", "a"], afterDelete.Get("agent").Recents);
        afterDelete.PruneStale("agent", ["b", "a"]);

        var reopened = new ChatNavigation(StorePath);
        Assert.Equal(["a", "b"], reopened.Get("agent").Pins);
        Assert.Equal(["b", "a"], reopened.Get("agent").Recents);
        Assert.Equal(["deleted"], reopened.Get("other").Pins);
        Assert.Equal(["stale"], reopened.Get("other").Recents);
        reopened.PruneStale("agent", []);
        var cleared = new ChatNavigation(StorePath).Get("agent");
        Assert.Empty(cleared.Pins);
        Assert.Empty(cleared.Recents);
    }

    [Fact]
    public void RecentLimitDoesNotEvictPins()
    {
        var navigation = new ChatNavigation(StorePath);
        navigation.SetPinned("agent", "0", true);
        for (var i = 0; i <= ChatNavigation.RecentLimit; i++)
            navigation.RecordExplicitOpen("agent", i.ToString());

        var snapshot = new ChatNavigation(StorePath).Get("agent");
        Assert.Equal(["0"], snapshot.Pins);
        Assert.Equal(Enumerable.Range(1, ChatNavigation.RecentLimit).Reverse().Select(i => i.ToString()), snapshot.Recents);
    }

    [Fact]
    public void PersistenceContainsOnlyIdentifiersAndUsesPrivatePermissions()
    {
        var navigation = new ChatNavigation(StorePath);
        navigation.SetPinned("agent", "pin", true);
        navigation.RecordExplicitOpen("agent", "opened");

        using var json = JsonDocument.Parse(File.ReadAllText(StorePath));
        var agent = Assert.Single(json.RootElement.EnumerateObject());
        Assert.Equal("agent", agent.Name);
        Assert.Equal(2, agent.Value.EnumerateObject().Count());
        Assert.Equal("pin", Assert.Single(agent.Value.GetProperty("Pins").EnumerateArray()).GetString());
        Assert.Equal("opened", Assert.Single(agent.Value.GetProperty("Recents").EnumerateArray()).GetString());
        Assert.Equal(StorePath, Assert.Single(Directory.GetFileSystemEntries(root)));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(StorePath));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(root));
        }
    }

    [Fact]
    public void FailedReplacementCleansUpAndDoesNotPublishTheUpdate()
    {
        var navigation = new ChatNavigation(StorePath);
        Directory.CreateDirectory(StorePath); // A file cannot replace a directory.

        var error = Record.Exception(() => navigation.SetPinned("agent", "not-committed", true));
        Assert.True(error is IOException or UnauthorizedAccessException, $"Unexpected error: {error}");
        Assert.Empty(navigation.Get("agent").Pins);
        Assert.Equal(StorePath, Assert.Single(Directory.GetFileSystemEntries(root)));

        Directory.Delete(StorePath);
        navigation.SetPinned("agent", "committed", true);
        Assert.Equal(["committed"], new ChatNavigation(StorePath).Get("agent").Pins);
    }

    [Fact]
    public void CorruptPreferencesFallBackToEmptyAndCanBeReplaced()
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(StorePath, "{invalid JSON");
        var navigation = new ChatNavigation(StorePath);
        Assert.Empty(navigation.Get("agent").Pins);
        Assert.Empty(navigation.Get("agent").Recents);

        navigation.RecordExplicitOpen("agent", "opened");
        Assert.Equal(["opened"], new ChatNavigation(StorePath).Get("agent").Recents);
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
