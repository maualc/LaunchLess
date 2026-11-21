using LauncherLess.Desktop.Models;
using Microsoft.Win32;
using System.Text;
using System.Text.RegularExpressions;

namespace LauncherLess.Desktop.Services.AccountLibraries;

/// <summary>
/// Imports Battle.net installations from their uninstall registrations and, for the ones the client did not register,
/// from its product database. An installation is never taken as proof that the account owns the game.
/// </summary>
public sealed class BattleNetInstalledGameScanner
{
    private static readonly Regex UninstallUid = new(@"Battle\.net[^""]*\.exe""?\s+.*?--uid=""?(?<uid>[^""\s]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly string[] ExcludedUidMarkers = ["_ptr", "_beta", "_test", "_alpha", "_classic", "_vendor", "_event"];
    private const long MaximumProductDatabaseBytes = 16 * 1024 * 1024;

    public IReadOnlyList<InstalledGameImport> Scan(IEnumerable<string>? otherStoreInstallations = null)
    {
        var client = FindClient();
        var others = InstalledStoreScanner.NormalizeInstallDirectories(otherStoreInstallations);
        var games = new Dictionary<string, InstalledGameImport>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in InstalledStoreScanner.GetInstalledUninstallEntries())
            if (Parse(entry, client, others) is { } game) games.TryAdd(game.ExternalId, game);
        if (client is not null)
            foreach (var game in ReadProductDatabase(ProductDatabasePath(), client, others))
                games.TryAdd(game.ExternalId, game);
        return games.Values.ToArray();
    }

    internal static InstalledGameImport? Parse(InstalledStoreScanner.InstalledApplicationEntry entry, string? client, IReadOnlySet<string> otherStoreInstallations)
    {
        if (string.IsNullOrWhiteSpace(entry.InstallLocation) || IsTestBuild(entry.DisplayName)) return null;
        string root;
        try { root = Path.GetFullPath(Environment.ExpandEnvironmentVariables(entry.InstallLocation.Trim().Trim('"'))); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        if (!Directory.Exists(root) || InstalledStoreScanner.HasOtherStoreInstallation(root, otherStoreInstallations)) return null;

        var uid = UninstallUid.Match(entry.UninstallString ?? "");
        if (uid.Success)
        {
            if (client is null || IsExcludedUid(uid.Groups["uid"].Value) || BattleNetCatalog.FindByUid(uid.Groups["uid"].Value) is not { } product)
                return null;
            return Import(product, client, root);
        }

        // The classic games keep their own installer and start without the client.
        if (!entry.Publisher.Equals("Blizzard Entertainment", StringComparison.OrdinalIgnoreCase)) return null;
        var classic = BattleNetCatalog.Products.Where(product => product.IsClassic
            && product.Uid.Equals(entry.DisplayName.Trim(), StringComparison.OrdinalIgnoreCase)
            && File.Exists(Path.Combine(root, product.ClassicExecutable!))).ToArray();
        // Diablo II and its expansion share one installation; the expansion's executable is the same file.
        var chosen = classic.LastOrDefault();
        return chosen is null ? null
            : new InstalledGameImport("BattleNet", chosen.ExternalId, chosen.Name, Path.Combine(root, chosen.ClassicExecutable!), "", root);
    }

    private static InstalledGameImport Import(BattleNetProduct product, string client, string root) =>
        new("BattleNet", product.ExternalId, product.Name, client, LaunchArguments(product.Code), root);

    public static string LaunchArguments(string code) => $"--exec=\"launch {code}\"";

    internal static bool IsExcludedUid(string uid) =>
        ExcludedUidMarkers.Any(marker => uid.Contains(marker, StringComparison.OrdinalIgnoreCase)
            && !BattleNetCatalog.Products.Any(product => product.Uid.Contains(marker, StringComparison.OrdinalIgnoreCase)
                && uid.StartsWith(product.Uid, StringComparison.OrdinalIgnoreCase) && uid.Length == product.Uid.Length));

    private static bool IsTestBuild(string displayName)
    {
        var name = displayName.Trim();
        return name.EndsWith(" Test", StringComparison.OrdinalIgnoreCase) || name.EndsWith(" Beta", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(" PTR", StringComparison.OrdinalIgnoreCase) || name.Contains("Public Test", StringComparison.OrdinalIgnoreCase);
    }

    public static string ProductDatabasePath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Battle.net", "Agent", "product.db");

    /// <summary>The installations the client keeps in its product database (a protobuf list of uid, product code and path).</summary>
    internal static IReadOnlyList<InstalledGameImport> ReadProductDatabase(string path, string client, IReadOnlySet<string> otherStoreInstallations)
    {
        byte[] data;
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length is 0 or > MaximumProductDatabaseBytes) return [];
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            data = new byte[stream.Length];
            stream.ReadExactly(data);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
        return ParseProductDatabase(data)
            .Select(install =>
            {
                if (IsExcludedUid(install.Uid) || BattleNetCatalog.FindByCode(install.ProductCode) is not { IsClassic: false } product
                    || BattleNetCatalog.FindByUid(install.Uid) != product) return null;
                try
                {
                    var root = Path.GetFullPath(install.InstallPath);
                    return Directory.Exists(root) && !InstalledStoreScanner.HasOtherStoreInstallation(root, otherStoreInstallations)
                        ? Import(product, client, root) : null;
                }
                catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
            })
            .Where(game => game is not null).Select(game => game!).ToArray();
    }

    internal sealed record ProductInstall(string Uid, string ProductCode, string InstallPath);

    internal static IReadOnlyList<ProductInstall> ParseProductDatabase(ReadOnlySpan<byte> data)
    {
        var result = new List<ProductInstall>();
        try
        {
            var reader = new ProtoReader(data);
            while (reader.Next(out var field, out var type))
            {
                if (field != 1 || type != 2) { reader.Skip(type); continue; }
                var install = new ProtoReader(reader.Bytes());
                string uid = "", code = "", path = "";
                while (install.Next(out var installField, out var installType))
                {
                    if (installField == 1 && installType == 2) uid = install.Text();
                    else if (installField == 2 && installType == 2) code = install.Text();
                    else if (installField == 3 && installType == 2)
                    {
                        var settings = new ProtoReader(install.Bytes());
                        while (settings.Next(out var settingField, out var settingType))
                            if (settingField == 1 && settingType == 2) path = settings.Text();
                            else settings.Skip(settingType);
                    }
                    else install.Skip(installType);
                }
                if (uid.Length > 0 && code.Length > 0 && path.Length > 0) result.Add(new(uid, code, path));
                if (result.Count >= 512) break;
            }
        }
        catch (InvalidDataException) { }
        return result;
    }

    /// <summary>The Battle.net client, from its URL handler, its uninstall registration or its default folder.</summary>
    public static string? FindClient()
    {
        var candidates = new List<string>();
        try
        {
            using var command = Registry.ClassesRoot.OpenSubKey(@"battlenet\shell\open\command");
            if (command?.GetValue(null) is string value)
            {
                var match = Regex.Match(value, @"^\s*""(?<path>[^""]+\.exe)""|^\s*(?<path>\S+\.exe)", RegexOptions.IgnoreCase);
                if (match.Success) candidates.Add(Path.Combine(Path.GetDirectoryName(match.Groups["path"].Value) ?? "", "Battle.net.exe"));
            }
        }
        catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException or ArgumentException) { }
        candidates.AddRange(InstalledStoreScanner.GetInstalledUninstallEntries()
            .Where(entry => entry.UninstallString.Contains("--uid=battle.net", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(entry.InstallLocation))
            .Select(entry => Path.Combine(Environment.ExpandEnvironmentVariables(entry.InstallLocation.Trim().Trim('"')), "Battle.net.exe")));
        candidates.AddRange(new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles }
            .Select(Environment.GetFolderPath).Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(root => Path.Combine(root, "Battle.net", "Battle.net.exe")));
        foreach (var candidate in candidates)
        {
            try { if (File.Exists(candidate)) return Path.GetFullPath(candidate); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        return null;
    }

    private ref struct ProtoReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _position;

        public bool Next(out int field, out int type)
        {
            field = 0; type = 0;
            if (_position >= _data.Length) return false;
            var key = Varint();
            field = checked((int)(key >> 3)); type = (int)(key & 7);
            if (field <= 0) throw new InvalidDataException();
            return true;
        }

        public ReadOnlySpan<byte> Bytes()
        {
            var length = Varint();
            if (length > (ulong)(_data.Length - _position)) throw new InvalidDataException();
            var value = _data.Slice(_position, (int)length);
            _position += (int)length;
            return value;
        }

        public string Text() => Encoding.UTF8.GetString(Bytes());

        public void Skip(int type)
        {
            switch (type)
            {
                case 0: Varint(); break;
                case 1: Advance(8); break;
                case 2: Bytes(); break;
                case 5: Advance(4); break;
                default: throw new InvalidDataException();
            }
        }

        private void Advance(int count)
        {
            if (count > _data.Length - _position) throw new InvalidDataException();
            _position += count;
        }

        private ulong Varint()
        {
            ulong value = 0;
            for (var shift = 0; shift < 64; shift += 7)
            {
                if (_position >= _data.Length) throw new InvalidDataException();
                var current = _data[_position++];
                value |= (ulong)(current & 0x7F) << shift;
                if ((current & 0x80) == 0) return value;
            }
            throw new InvalidDataException();
        }
    }
}
