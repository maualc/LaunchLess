namespace LauncherLess.Desktop.Services.Downloads;

/// <summary>Resolves paths shown in setup to the same managed game folder used by the queue.</summary>
public static class DownloadInstallPaths
{
    public static string GetGameFolderName(string title)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var name = new string(title.Trim().Select(character => invalid.Contains(character) || character is '/' or '\\' ? '_' : character).ToArray())
            .Trim().TrimEnd('.');
        if (name.Length > 72) name = name[..72].TrimEnd();
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..")
            throw new InvalidOperationException("The game title cannot be used as an installation folder.");
        return name;
    }

    public static string GetGameInstallPath(string installRoot, string title) =>
        Path.GetFullPath(Path.Combine(Path.GetFullPath(installRoot.Trim()), GetGameFolderName(title)));
}
