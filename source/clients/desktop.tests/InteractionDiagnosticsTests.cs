using System.Text.Json;
using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class InteractionDiagnosticsTests
{
    [Fact]
    public async Task FileLimitKeepsCompleteRecordsAndMostRecentBatchTail()
    {
        var root = Directory.CreateTempSubdirectory("interaction-limit-");
        try
        {
            const int limit = 512;
            var diagnostics = new InteractionDiagnostics(() => root.FullName, maxBytes: limit);
            var selection = Guid.NewGuid();
            for (var i = 0; i < 20; i++)
                diagnostics.Record(InteractionEvent.ResumeAttempt, new(selection), InteractionOutcome.Allowed, null);
            diagnostics.Record(InteractionEvent.ResumeOutcome, new(selection), InteractionOutcome.Succeeded, null);
            await diagnostics.CompleteAsync().WaitAsync(TimeSpan.FromSeconds(5));

            var file = Path.Combine(root.FullName, "Cercano", "Diagnostics", InteractionDiagnostics.FileName);
            Assert.InRange(new FileInfo(file).Length, 1, limit);
            var lines = await File.ReadAllLinesAsync(file);
            Assert.InRange(lines.Length, 1, 20);
            var events = lines.Select(line =>
            {
                using var json = JsonDocument.Parse(line);
                return json.RootElement.GetProperty("event").GetString();
            }).ToArray();
            Assert.Equal("resumeOutcome", events[^1]);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task BlockedStorageDoesNotBlockProducersOrSurfaceErrors()
    {
        var root = Directory.CreateTempSubdirectory("interaction-failure-");
        using var releaseWriter = new ManualResetEventSlim();
        var writerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockedRoot = Path.Combine(root.FullName, "not-a-directory");
        await File.WriteAllTextAsync(blockedRoot, "fixture");
        var diagnostics = new InteractionDiagnostics(() =>
        {
            writerStarted.TrySetResult();
            releaseWriter.Wait();
            return blockedRoot;
        });
        try
        {
            diagnostics.Record(InteractionEvent.Submit, new(Guid.NewGuid()), InteractionOutcome.Blocked, null);
            await writerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Run(() =>
            {
                for (var i = 0; i < 2000; i++)
                    diagnostics.Record(InteractionEvent.Submit, new(Guid.NewGuid()), InteractionOutcome.Blocked, null);
            }).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseWriter.Set();
            await diagnostics.CompleteAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("fixture", await File.ReadAllTextAsync(blockedRoot));
            root.Delete(recursive: true);
        }
    }
}
