using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using LaunchLess.Desktop.Infrastructure;
using Microsoft.Win32;

namespace LaunchLess.Desktop.Services.Media;

internal static class WindowsPersonalMediaCatalog
{
    public static PersonalMediaCatalogService Create(LibraryStore store) =>
        new(store, DiscoverDefaultFolders, ReadImageSize, ReadFileIdentity);

    private static (int Width, int Height)? ReadImageSize(Stream stream)
    {
        try
        {
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            var frame = decoder.Frames.FirstOrDefault();
            return frame is { PixelWidth: > 0, PixelHeight: > 0 } ? (frame.PixelWidth, frame.PixelHeight) : null;
        }
        catch (Exception error) when (error is NotSupportedException or FileFormatException or ArgumentException)
        {
            return null;
        }
    }

    private static string? ReadFileIdentity(string path, DateTime creationTimeUtc)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (GetFileInformationByHandleEx(handle, 18, out var fileInfo, (uint)Marshal.SizeOf<FileIdInfo>()))
                return $"{fileInfo.VolumeSerialNumber:x16}:{fileInfo.FileId:N}:{creationTimeUtc.Ticks:x16}";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DllNotFoundException
            or EntryPointNotFoundException or System.Security.SecurityException) { }
        return null;
    }

    private static IEnumerable<string> DiscoverDefaultFolders()
    {
        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        foreach (var name in new[] { "Captures", "NVIDIA", "NVIDIA Corporation", "NVIDIA Share", "Radeon ReLive", "AMD" })
            if (!string.IsNullOrWhiteSpace(videos)) yield return Path.Combine(videos, name);

        foreach (var steamRoot in DiscoverSteamRoots())
        {
            var userData = Path.Combine(steamRoot, "userdata");
            if (!Directory.Exists(userData)) continue;
            IEnumerable<string> users;
            try { users = Directory.EnumerateDirectories(userData).ToArray(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { continue; }
            foreach (var user in users)
            {
                var remote = Path.Combine(user, "760", "remote");
                if (Directory.Exists(remote)) yield return remote;
            }
        }
    }

    private static IEnumerable<string> DiscoverSteamRoots()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddSteamRegistryRoot(RegistryHive.CurrentUser, RegistryView.Default, @"Software\Valve\Steam", roots);
        AddSteamRegistryRoot(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Valve\Steam", roots);
        AddSteamRegistryRoot(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\WOW6432Node\Valve\Steam", roots);
        AddSteamRegistryRoot(RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Valve\Steam", roots);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrWhiteSpace(programFiles)) roots.Add(Path.Combine(programFiles, "Steam"));
        return roots;
    }

    private static void AddSteamRegistryRoot(RegistryHive hive, RegistryView view, string key, HashSet<string> roots)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var subKey = baseKey.OpenSubKey(key);
            var path = subKey?.GetValue("SteamPath") as string ?? subKey?.GetValue("InstallPath") as string;
            if (!string.IsNullOrWhiteSpace(path)) roots.Add(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException) { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo { public ulong VolumeSerialNumber; public Guid FileId; }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(Microsoft.Win32.SafeHandles.SafeFileHandle file, int fileInformationClass,
        out FileIdInfo information, uint bufferSize);
}
