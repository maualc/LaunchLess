using LauncherLess.Desktop.Models;

namespace LauncherLess.Desktop.Services;

// Publisher-confirmed PC support. Exact storefront identities only: names, shared
// namespaces and installed executables are not proof of controller compatibility.
public static class VerifiedControllerCatalog
{
    public sealed record Evidence(string Store, string Namespace, string CatalogId, string Artifact, string Source, ControllerSupport Support = ControllerSupport.Full);
    private static readonly Evidence[] Entries =
    [
        new("Epic", "fn", "4fe75bbc5a674f4f9b356b5c90567da5", "Fortnite", "https://store.epicgames.com/en-US/p/fortnite"),
        new("Epic", "9773aa1aa54f4f7b80e44bef04986cea", "530145df28a24424923f5828cc9031a1", "Sugar", "https://store.epicgames.com/en-US/p/rocket-league"),
        new("Epic", "0584d2013f0149a791e7b9bad0eec102", "6e563a2c0f5f46e3b4e88b5f4ed50cca", "9d2d0eb64d5c44529cece33fe2a46482", "https://media.rockstargames.com/broadcast/20150413/en_US_web.html", ControllerSupport.Partial),
        new("Epic", "b30b6d1b4dfd4dcc93b5490be5e094e5", "22a7b503221442daa2fb16ad37b6ccbf", "Heather", "https://store.steampowered.com/app/1174180/Red_Dead_Redemption_2/", ControllerSupport.Partial),
        new("Epic", "b0cd075465c44f87be3b505ac04a2e46", "122e5e90b7b8424d930be8bc1a7e05fb", "8769e24080ea413b8ebca3f1b8c50951", "https://store.steampowered.com/app/3240220/", ControllerSupport.Partial)
    ];
    public static Evidence? Find(GameCopy copy) => Entries.FirstOrDefault(e => e.Store == copy.Store && e.Namespace == copy.ProviderNamespace && e.CatalogId == copy.CatalogItemId && e.Artifact == (copy.ArtifactId ?? copy.ExternalId));
    public static ControllerSupport Resolve(GameCopy copy, IReadOnlyDictionary<string, string> preferences)
    {
        if (preferences.TryGetValue(ControllerLibraryService.OverrideKey(copy), out var manual))
            return Enum.TryParse<ControllerSupport>(manual, out var edited) && Enum.IsDefined(edited) ? edited : ControllerSupport.Unknown;
        if (preferences.TryGetValue(ControllerLibraryService.SupportKey(copy), out var automatic) && Enum.TryParse<ControllerSupport>(automatic, out var support) && Enum.IsDefined(support) && support != ControllerSupport.Unknown)
            return support;
        return Find(copy)?.Support ?? ControllerSupport.Unknown;
    }
}
