namespace Cercano.Desktop.TestFixtures;

internal static class WorkspaceTestFolder
{
    // macOS can create temp fixtures under the system /var symlink. Give the
    // no-follow reader a physical workspace before the test adds any links.
    internal static DirectoryInfo Create(string prefix)
    {
        var folder = Directory.CreateTempSubdirectory(prefix);
        return OperatingSystem.IsMacOS() ? PhysicalFolder(folder) : folder;
    }

    private static DirectoryInfo PhysicalFolder(DirectoryInfo folder)
    {
        if (folder.ResolveLinkTarget(returnFinalTarget: true) is DirectoryInfo target)
            return target;
        return folder.Parent is { } parent
            ? new DirectoryInfo(Path.Combine(PhysicalFolder(parent).FullName, folder.Name))
            : folder;
    }
}
