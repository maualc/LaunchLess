using LaunchLess.PluginSdk;
using System.Reflection;
using System.Runtime.Loader;

namespace LaunchLess.Desktop.Services.Plugins.Host;

internal sealed class PluginLoadContext(string pluginId, string mainAssemblyPath)
    : AssemblyLoadContext(name: $"LaunchLessPlugin:{pluginId}", isCollectible: true)
{
    private static readonly string SdkAssemblyName = typeof(ILaunchLessPlugin).Assembly.GetName().Name!;
    private readonly AssemblyDependencyResolver _resolver = new(mainAssemblyPath);

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        // Always unify LaunchLess.PluginSdk and core runtime assemblies with the host default context
        // so contracts match across single-file and regular builds.
        if (string.Equals(assemblyName.Name, SdkAssemblyName, StringComparison.OrdinalIgnoreCase))
            return null;

        var assemblyPath = _resolver.ResolveAssemblyToPath(assemblyName);
        return assemblyPath is not null ? LoadFromAssemblyPath(assemblyPath) : null;
    }

    protected override nint LoadUnmanagedDll(string unmanagedDllName)
    {
        var libraryPath = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return libraryPath is not null ? LoadUnmanagedDllFromPath(libraryPath) : nint.Zero;
    }
}
