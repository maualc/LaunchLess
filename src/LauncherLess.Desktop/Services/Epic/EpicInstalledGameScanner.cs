using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Epic;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.Epic;

public interface IEpicInstalledGameScanner { EpicInstalledScan Scan(); }

public sealed class EpicInstalledGameScanner : IEpicInstalledGameScanner
{
    public EpicInstalledScan Scan() => Scan(null);
    public EpicInstalledScan Scan(IEnumerable<string>? manifestDirectories)
    {
        var games = new Dictionary<string, InstalledGameImport>(StringComparer.Ordinal);
        var pending = 0;
        foreach (var directory in manifestDirectories ?? InstalledStoreScanner.GetEpicManifestDirectories())
        {
            if (!Directory.Exists(directory)) continue;
            string[] paths;
            try { paths = Directory.GetFiles(directory, "*.item"); }
            catch (IOException) { pending++; continue; }
            catch (UnauthorizedAccessException) { pending++; continue; }
            foreach (var path in paths)
            {
                try
                {
                    using var json = JsonDocument.Parse(File.ReadAllText(path));
                    var root = json.RootElement;
                    if (InstalledStoreScanner.ReadBoolean(root, "bIsIncompleteInstall")) { pending++; continue; }
                    if (root.TryGetProperty("bIsApplication", out var isApplication) && isApplication.ValueKind == JsonValueKind.False) continue;
                    var app = InstalledStoreScanner.ReadString(root, "AppName");
                    var title = InstalledStoreScanner.ReadString(root, "DisplayName");
                    var location = InstalledStoreScanner.ReadString(root, "InstallLocation");
                    if (app.Length == 0 || location.Length == 0) { pending++; continue; }
                    if (!Directory.Exists(location)) { pending++; continue; }
                    games[app] = new InstalledGameImport("Epic", app, title.Length > 0 ? title : app,
                        InstalledStoreScanner.BuildEpicLaunchUri(root, app), "", Path.GetFullPath(location),
                        InstalledStoreScanner.ReadString(root,"CatalogNamespace") is {Length:>0} ns ? ns : null,
                        InstalledStoreScanner.ReadString(root,"CatalogItemId") is {Length:>0} catalog ? catalog : null);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { pending++; }
            }
        }
        return new EpicInstalledScan(games.Values.ToArray(), pending == 0, pending);
    }
}
