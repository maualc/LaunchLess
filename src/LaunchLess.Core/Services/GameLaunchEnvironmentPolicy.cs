namespace LaunchLess.Desktop.Services;

internal static class GameLaunchEnvironmentPolicy
{
    private static readonly HashSet<string> BlockedVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "COMSPEC", "PATHEXT", "SYSTEMROOT", "WINDIR",
        "LD_PRELOAD", "COR_PROFILER", "CORECLR_PROFILER", "DOTNET_STARTUP_HOOKS",
        "COR_ENABLE_PROFILING", "CORECLR_ENABLE_PROFILING",
        "COR_PROFILER_PATH", "COR_PROFILER_PATH_32", "COR_PROFILER_PATH_64",
        "CORECLR_PROFILER_PATH", "CORECLR_PROFILER_PATH_32", "CORECLR_PROFILER_PATH_64",
        "DOTNET_ADDITIONAL_DEPS", "DOTNET_SHARED_STORE",
        "DOTNET_ROOT", "DOTNET_ROOT_X86", "DOTNET_ROOT_X64",
        "COMPLUS_ENABLEPROFILING", "COMPLUS_PROFILER"
    };

    public static bool IsVariableAllowed(string? key, out string? reason)
    {
        reason = null;
        var trimmed = key?.Trim() ?? "";
        if (trimmed.Length == 0 || trimmed.Contains('=') || trimmed.Contains('\0'))
        {
            reason = LocalizationService.TranslateKey("LaunchToolsInvalidEnvName");
            return false;
        }
        if (BlockedVariables.Contains(trimmed))
        {
            reason = LocalizationService.FormatKey("LaunchToolsBlockedEnvName", trimmed);
            return false;
        }
        return true;
    }
}
