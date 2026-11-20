namespace LauncherLess.Desktop.Services.AccountLibraries;

/// <summary>
/// A Battle.net product: the code the client launches it with, the prefix of the uid its installation registers,
/// the title id the account pages give it and, for the classic games, the executable of their own installer.
/// </summary>
public sealed record BattleNetProduct(string Code, string Uid, long? TitleId, string Name, string? ClassicExecutable = null)
{
    public string ExternalId => "bnet:" + Code;
    public bool IsClassic => ClassicExecutable is not null;
}

/// <summary>The Battle.net products LauncherLess can name, detect and open in the client.</summary>
public static class BattleNetCatalog
{
    public static IReadOnlyList<BattleNetProduct> Products { get; } =
    [
        new("WoW", "wow", 5730135, "World of Warcraft"),
        new("D3", "diablo3", 17459, "Diablo III"),
        new("S2", "s2", 21298, "StarCraft II"),
        new("S1", "s1", 21297, "StarCraft"),
        new("WTCG", "hs_beta", 1465140039, "Hearthstone"),
        new("Hero", "heroes", 1214607983, "Heroes of the Storm"),
        new("Pro", "prometheus", 5272175, "Overwatch 2"),
        new("VIPR", "viper", 1447645266, "Call of Duty: Black Ops 4"),
        new("ODIN", "odin", 1329875278, "Call of Duty: Modern Warfare"),
        new("LAZR", "lazarus", 1279351378, "Call of Duty: Modern Warfare 2 Campaign Remastered"),
        new("ZEUS", "zeus", 1514493267, "Call of Duty: Black Ops Cold War"),
        new("FORE", "fore", 1179603525, "Call of Duty: Vanguard"),
        new("AUKS", "auks", 1096108883, "Call of Duty: Modern Warfare II"),
        new("PNTA", "pinta", 1096108883, "Call of Duty: Modern Warfare III"),
        new("W3", "w3", 22323, "Warcraft III: Reforged"),
        new("W1", "w1", 1463898673, "Warcraft: Orcs & Humans"),
        new("W2", "w2", 1462911566, "Warcraft II: Battle.net Edition"),
        new("W1R", "w1r", 5714258, "Warcraft: Remastered"),
        new("W2R", "w2r", 5714514, "Warcraft II: Remastered"),
        new("GRY", "gryphon", 4674137, "Warcraft Rumble"),
        new("WLBY", "wlby", 1464615513, "Crash Bandicoot 4: It's About Time"),
        new("OSI", "osi", 5198665, "Diablo II: Resurrected"),
        new("D1", "d1", 1146246220, "Diablo"),
        new("Fen", "fen", 4613486, "Diablo IV"),
        new("ANBS", "anbs", 1095647827, "Diablo Immortal"),
        new("RTRO", "rtro", 1381257807, "Blizzard Arcade Collection"),
        new("ARIS", "aris", 1095911763, "DOOM: The Dark Ages"),
        new("SCOR", "scorpio", 1396920146, "Sea of Thieves"),
        new("ARK", "arkansas", 4280907, "The Outer Worlds 2"),
        new("LBRA", "libra", 1279414849, "Tony Hawk's Pro Skater 3 + 4"),
        new("AQUA", "aqua", 1095849281, "Avowed"),
        new("D2", "Diablo II", null, "Diablo II", "Diablo II.exe"),
        new("D2X", "Diablo II", null, "Diablo II: Lord of Destruction", "Diablo II.exe"),
        new("W3C", "Warcraft III", null, "Warcraft III: Reign of Chaos", "Warcraft III.exe"),
        new("W3CX", "Warcraft III", null, "Warcraft III: The Frozen Throne", "Frozen Throne.exe")
    ];

    // The longest uid prefix wins, so "w1r" never reads as "w1".
    private static readonly BattleNetProduct[] ByUidLength = Products.Where(product => !product.IsClassic)
        .OrderByDescending(product => product.Uid.Length).ToArray();

    public static BattleNetProduct? FindByCode(string code) =>
        Products.FirstOrDefault(product => product.Code.Equals(code, StringComparison.OrdinalIgnoreCase));

    /// <summary>The product a client installation uid belongs to (such as "fenris" for Diablo IV).</summary>
    public static BattleNetProduct? FindByUid(string uid) =>
        string.IsNullOrWhiteSpace(uid) ? null
            : ByUidLength.FirstOrDefault(product => uid.Trim().StartsWith(product.Uid, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The product of an account title id. Two products can share one id (Modern Warfare II and III); the account's
    /// own name for the game then decides, and an id that stays ambiguous names no product.
    /// </summary>
    public static BattleNetProduct? FindByTitleId(long titleId, string accountTitle)
    {
        var candidates = Products.Where(product => product.TitleId == titleId).ToArray();
        if (candidates.Length <= 1) return candidates.FirstOrDefault();
        var key = TitleKey(accountTitle);
        var named = candidates.Where(product => TitleKey(product.Name) == key).ToArray();
        return named.Length == 1 ? named[0] : null;
    }

    internal static string TitleKey(string value) =>
        new(Infrastructure.LibraryStore.StripMarks(value).Normalize(System.Text.NormalizationForm.FormKC).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
