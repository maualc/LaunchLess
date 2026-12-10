using System.Runtime.InteropServices;

namespace LaunchLess.App.Avalonia;

internal static partial class LinuxFontShaping
{
    private const string Library = "libHarfBuzzSharp.so";
    private const int ResolveImmediately = 0x2;
    private const int PreferOwnSymbols = 0x8;

    internal static void LoadBundledLibrary()
    {
        var root = AppContext.BaseDirectory;
        var file = Path.Combine(root, Library);
        if (!File.Exists(file))
            file = Path.Combine(root, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", Library);
        if (!File.Exists(file)) return;

        // Make HarfBuzzSharp's internal calls resolve against its bundled engine even when
        // a native desktop library has already loaded a different system HarfBuzz.
        // Keep the handle open for the life of Avalonia's text renderer.
        if (OpenLibrary(file, ResolveImmediately | PreferOwnSymbols) == 0)
            throw new InvalidOperationException("The bundled HarfBuzz text renderer could not be loaded.");
    }

    [LibraryImport("libdl.so.2", EntryPoint = "dlopen", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint OpenLibrary(string file, int flags);
}
