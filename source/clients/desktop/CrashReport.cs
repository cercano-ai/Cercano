using System.Diagnostics;
using System.Text;

namespace Cercano.Desktop;

internal enum CrashStage { Startup, Sending, Waiting, Receiving, Rendering, Finished }

internal static class CrashReport
{
    private static volatile CrashStage lastStage;
    internal static void Mark(CrashStage stage) => lastStage = stage;

    internal static string LogRoot() => OperatingSystem.IsMacOS()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Logs")
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    internal static void Install()
    {
        var root = LogRoot();
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception error)
                Save(root, error, lastStage);
        };
    }

    // Never stringify the exception: messages, Data, paths and argument values are private.
    // This is a last-chance synchronous write, not a recovery handler.
    internal static void Save(string root, Exception error, CrashStage stage)
    {
        try
        {
            if (!Path.IsPathFullyQualified(root)) return;
            var now = DateTime.UtcNow;
            var assembly = typeof(CrashReport).Assembly;
            var report = new StringBuilder()
                .AppendLine($"UTC: {now:O}")
                .AppendLine($"Desktop: {assembly.GetName().Version}")
                .AppendLine($"Build: {assembly.ManifestModule.ModuleVersionId}")
                .AppendLine($"Runtime: .NET {Environment.Version}")
                .AppendLine($"Last observed activity: {stage}");
            Exception? cause = error;
            for (var n = 0; cause != null && n < 5; n++, cause = cause.InnerException)
            {
                report.AppendLine($"Exception: {cause.GetType().FullName}");
                foreach (var frame in new StackTrace(cause, false).GetFrames().Take(80))
                {
                    var method = frame.GetMethod();
                    if (method?.DeclaringType == null || method.Module.Assembly.IsDynamic) continue;
                    report.AppendLine($"  at {method.DeclaringType.FullName}.{method.Name} (IL {frame.GetILOffset()})");
                }
            }

            var directory = Path.Combine(root, "Cercano", "CrashReports");
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
            else
            {
                var owner = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                Directory.CreateDirectory(directory, owner | UnixFileMode.UserExecute);
                options.UnixCreateMode = owner;
            }
            var name = $"desktop-{now.Ticks:D19}-{Guid.NewGuid():N}.txt";
            using (var stream = new FileStream(Path.Combine(directory, name), options))
            using (var writer = new StreamWriter(stream)) writer.Write(report.ToString());

            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("desktop-*.txt")
                .Where(f => System.Text.RegularExpressions.Regex.IsMatch(f.Name, @"\Adesktop-[0-9]{19}-[a-f0-9]{32}\.txt\z"))
                .OrderByDescending(f => f.Name, StringComparer.Ordinal).Skip(5))
                file.Delete();
        }
        catch (Exception) { /* Reporting must never mask the original crash. */ }
    }
}
