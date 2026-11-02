namespace LauncherLess.Desktop.Services;

public static class ProductIdentity
{
    public static string VersionLabel { get; } = typeof(ProductIdentity).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    public static string UserAgent(string component) => $"LauncherLess/{VersionLabel} ({component}; https://github.com/LauncherLess/LauncherLess)";
}
