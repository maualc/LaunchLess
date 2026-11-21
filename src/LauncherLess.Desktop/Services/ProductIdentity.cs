namespace LauncherLess.Desktop.Services;

public static class ProductIdentity
{
    private static readonly Version? AssemblyVersion = typeof(ProductIdentity).Assembly.GetName().Version;

    public static string VersionLabel { get; } = AssemblyVersion?.ToString(AssemblyVersion.Revision > 0 ? 4 : 3) ?? "0.0.0";

    public static string UserAgent(string component) => $"LauncherLess/{VersionLabel} ({component}; https://github.com/LauncherLess/LauncherLess)";
}
