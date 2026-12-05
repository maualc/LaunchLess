namespace LaunchLess.Desktop.Services.Plugins.Host;

internal static partial class PluginHostEntryPoint
{
    internal static int Run(string[] args)
    {
        return RunAsync(args).GetAwaiter().GetResult();
    }

    private static partial Task<int> RunAsync(string[] args);
}
