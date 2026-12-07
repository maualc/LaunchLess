using System.Text.Json;

namespace LaunchLess.Desktop.Services.Plugins;

/// <summary>
/// Tracks an in-progress startup with active code plugins. If LaunchLess crashes before
/// startup completes, the next launch enters plugin safe mode automatically so the user
/// is never locked out by a faulty plugin.
/// </summary>
public sealed class PluginStartupSentinel(string runtimeRoot)
{
    private readonly string _sentinelPath = Path.Combine(Path.GetFullPath(runtimeRoot), "plugin-startup.sentinel");

    public bool SafeModeTriggered { get; private set; }
    public IReadOnlyList<string> PreviousActivePluginIds { get; private set; } = [];

    public bool CheckPreviousCrashAndArm(IReadOnlyList<string> activeCodePluginIds, bool forceNoPlugins)
    {
        if (forceNoPlugins)
        {
            SafeModeTriggered = true;
            return true;
        }

        if (File.Exists(_sentinelPath))
        {
            try
            {
                var json = File.ReadAllText(_sentinelPath);
                PreviousActivePluginIds = JsonSerializer.Deserialize<string[]>(json) ?? [];
            }
            catch (Exception error)
            {
                AppDiagnosticsLog.Warning("Plugins", "Failed reading plugin startup sentinel", error);
                PreviousActivePluginIds = [];
            }

            SafeModeTriggered = true;
            Clear();
            return true;
        }

        if (activeCodePluginIds.Count > 0)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_sentinelPath)!);
                File.WriteAllText(_sentinelPath, JsonSerializer.Serialize(activeCodePluginIds));
            }
            catch (Exception error)
            {
                AppDiagnosticsLog.Warning("Plugins", "Failed writing plugin startup sentinel", error);
            }
        }

        return false;
    }

    public void Clear()
    {
        try
        {
            if (File.Exists(_sentinelPath)) File.Delete(_sentinelPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            AppDiagnosticsLog.Warning("Plugins", "Failed clearing plugin startup sentinel", error);
        }
    }

    public void EnterInSessionSafeMode(IReadOnlyList<string> suspectPluginIds)
    {
        SafeModeTriggered = true;
        PreviousActivePluginIds = suspectPluginIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        Clear();
    }

    public void ResetSafeMode()
    {
        SafeModeTriggered = false;
        PreviousActivePluginIds = [];
        Clear();
    }
}
