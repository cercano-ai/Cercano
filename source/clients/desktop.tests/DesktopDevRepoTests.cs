using Cercano.Desktop;
using Xunit;

namespace Cercano.Desktop.Tests;

// Simulates the GUI launch shape: LaunchServices starts the app with the
// filesystem root as cwd and no CERCANO_REPO exported. DevelopmentAsync must
// still find the checkout by letting the shared resolver walk up from the
// launcher bundle. No agent contact happens on this path.
[Collection("Credential environment")]
public sealed class DesktopDevRepoTests
{
    [Fact]
    public async Task DevelopmentModeResolvesCheckoutFromBundleWhenLaunchedAtRoot()
    {
        var originalCwd = Environment.CurrentDirectory;
        var originalRepo = Environment.GetEnvironmentVariable("CERCANO_REPO");
        try
        {
            Environment.CurrentDirectory = Path.GetPathRoot(AppContext.BaseDirectory) ?? "/";
            Environment.SetEnvironmentVariable("CERCANO_REPO", null);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var (repo, prompt) = await LocalAgent.DevelopmentAsync("", timeout.Token);

            var root = Path.TrimEndingDirectorySeparator(repo);
            var baseDirectory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            Assert.True(Path.IsPathFullyQualified(root));
            Assert.True(baseDirectory.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) || baseDirectory == root,
                $"{repo} should enclose {AppContext.BaseDirectory}");
            // A Cercano checkout needs markers from both Go modules, so the
            // filesystem root itself can never satisfy the assertion.
            Assert.True(Directory.Exists(Path.Combine(root, "source", "server", "cmd", "cercano")),
                $"{repo} is not a Cercano checkout (missing source/server/cmd/cercano)");
            Assert.True(File.Exists(Path.Combine(root, "source", "clients", "cli", "main.go")),
                $"{repo} is not a Cercano checkout (missing source/clients/cli/main.go)");
            Assert.False(string.IsNullOrWhiteSpace(prompt));
            Assert.Contains(repo, prompt, StringComparison.Ordinal);
        }
        finally
        {
            Environment.CurrentDirectory = originalCwd;
            Environment.SetEnvironmentVariable("CERCANO_REPO", originalRepo);
        }
    }
}
