using LaunchLess.Desktop.Services;
using System.Globalization;

namespace LaunchLess.Desktop.Models;

public sealed record Game(
    long Id,
    string Title,
    string Platform,
    string ExecutablePath,
    string Arguments,
    string WorkingDirectory,
    string? CoverPath,
    string Tags,
    bool IsFavorite,
    bool IsHidden,
    long PlaytimeSeconds,
    DateTimeOffset? LastPlayedAtUtc,
    string Collections,
    IReadOnlyList<GameCopy>? AvailableCopies = null)
{
    public IReadOnlyList<GameCopy> Copies => AvailableCopies ?? [];
    public IReadOnlyList<GameCopy>? AllCopies { get; init; }
    public IReadOnlyList<GameCopy> SourceCopies => AllCopies ?? AvailableCopies ?? [];
    public string SidebarGroup => LocalizationService.Translate(IsFavorite ? "Favoritos" : "Todos");
    public string? MetadataCoverPath { get; init; }
    public string? MetadataBackgroundPath { get; init; }
    public string? MetadataIconPath { get; init; }
    public string? MetadataLogoPath { get; init; }
    public MetadataImagePresentation MetadataBackgroundPresentation { get; init; } = MetadataImagePresentation.Standard;
    public string? StableId { get; init; }
    public string? MediaSteamAppId { get; init; }
    public string CompletionStatus { get; init; } = GameCompletionStatus.None;
    public string CompletionStatusLabel => GameCompletionStatus.TranslateLabel(CompletionStatus);
    public bool HasCompletionStatus => !string.Equals(CompletionStatus, GameCompletionStatus.None, StringComparison.Ordinal);
    internal bool CanUseSteamMediaFallback => Copies.Any(copy => !copy.IsRetired && copy.Store is not ("Steam" or "Epic"));
    internal bool CanUseSteamArtworkFallback => Copies.Any(copy => !copy.IsRetired && copy.Store != "Steam");
    public string? LogoSource => MetadataLogoPath is { } metadataLogo && File.Exists(metadataLogo)
        ? metadataLogo
        : GameArtworkResolver.SteamLibraryLogo(SteamAppId) ?? GameArtworkResolver.ForSteamApp(SteamAppId, "logo.png")
            ?? SourceCopies.Select(GameArtworkResolver.BattleNetLogo).FirstOrDefault(path => path is not null);

    private string? SteamAppId => SourceCopies.FirstOrDefault(copy => copy.Store == "Steam")?.ExternalId ?? MediaSteamAppId;

    public string? IconSource => CoverPath ?? MetadataIconPath
        ?? SourceCopies.Select(copy => copy.IconUrl).FirstOrDefault(icon => !string.IsNullOrWhiteSpace(icon))
        ?? MetadataCoverPath ?? SourceCopies.Select(GameArtworkResolver.StoreCover).FirstOrDefault(path => path is not null);

    public IEnumerable<string> ArtworkCandidates => new string?[]
        { IsUserAdded && File.Exists(MetadataCoverPath) && !File.Exists(CoverPath) ? null : CoverPath, MetadataCoverPath }
        .Concat(SourceCopies.Select(GameArtworkResolver.StoreCover))
        .Append(GameArtworkResolver.ForSteamApp(SteamAppId, "library_600x900.jpg"))
        .Append(GameArtworkResolver.ForSteamApp(SteamAppId, "header.jpg"))
        .Where(path => !string.IsNullOrWhiteSpace(path))
        .Distinct(StringComparer.Ordinal)
        .Select(path => path!);

    internal (string? CoverPath, string? MetadataCoverPath, string? MediaSteamAppId, IReadOnlyList<GameCopy>? AvailableCopies, IReadOnlyList<GameCopy>? AllCopies, string? Result, bool IsEpicArtwork)? CachedArtworkState { get; init; }

    public string? ArtworkSource => CachedArtworkState is { } cached
        && string.Equals(cached.CoverPath, CoverPath, StringComparison.Ordinal)
        && string.Equals(cached.MetadataCoverPath, MetadataCoverPath, StringComparison.Ordinal)
        && string.Equals(cached.MediaSteamAppId, MediaSteamAppId, StringComparison.Ordinal)
        && ReferenceEquals(cached.AvailableCopies, AvailableCopies)
        && ReferenceEquals(cached.AllCopies, AllCopies)
        ? cached.Result
        : ArtworkCandidates.FirstOrDefault();

    public bool IsEpicArtwork => CachedArtworkState is { } cached
        && string.Equals(cached.CoverPath, CoverPath, StringComparison.Ordinal)
        && string.Equals(cached.MetadataCoverPath, MetadataCoverPath, StringComparison.Ordinal)
        && string.Equals(cached.MediaSteamAppId, MediaSteamAppId, StringComparison.Ordinal)
        && ReferenceEquals(cached.AvailableCopies, AvailableCopies)
        && ReferenceEquals(cached.AllCopies, AllCopies)
        ? cached.IsEpicArtwork
        : EvaluateIsEpicArtwork();

    private bool EvaluateIsEpicArtwork() => CoverPath is null && MetadataCoverPath is null
        && SourceCopies.FirstOrDefault(copy => GameArtworkResolver.StoreCover(copy) is not null)?.Store == "Epic";

    internal Game WithCachedArtworkState() => this with
    {
        CachedArtworkState = (CoverPath, MetadataCoverPath, MediaSteamAppId, AvailableCopies, AllCopies, ArtworkCandidates.FirstOrDefault(), EvaluateIsEpicArtwork())
    };

    // An official promotional picture stored for the game (Console fills it in). It is the game's background when no dedicated
    // hero art exists: a game with a Steam identity keeps the hero Steam made for it.
    public string? PromotionalBackgroundPath { get; init; }

    public bool BackgroundFollowsPromotionalPictures => SteamAppId is null
        && !SourceCopies.Any(copy => copy is { IsRetired: false, Store: "BattleNet" or "Xbox" }
            && !string.IsNullOrWhiteSpace(GameArtworkResolver.StoreBackground(copy)));

    public IEnumerable<string> HeroArtworkCandidates => new string?[] { MetadataBackgroundPath }
        .Concat(BackgroundFollowsPromotionalPictures ? new string?[] { PromotionalBackgroundPath } : [])
        .Concat(SourceCopies.Select(GameArtworkResolver.StoreBackground))
        .Append(GameArtworkResolver.SteamLibraryHero(SteamAppId))
        .Append(GameArtworkResolver.ForSteamApp(SteamAppId, "library_hero.jpg"))
        .Where(path => !string.IsNullOrWhiteSpace(path))
        .Select(path => path!);

    public string? HeroArtworkSource => HeroArtworkCandidates.FirstOrDefault();

    public string SourcesLabel => string.Join(" · ", SourceCopies.Select(copy => copy.DisplayLabel).Distinct());

    public IEnumerable<GameCopy> SourcePlatforms => SourceCopies.DistinctBy(copy => copy.Store, StringComparer.OrdinalIgnoreCase);

    public IEnumerable<string> LibraryStoreIds => SourceCopies.Count == 0
        ? [Platform]
        : SourceCopies.Where(copy => !copy.IsRetired)
            .Select(copy => copy.Store).Distinct(StringComparer.OrdinalIgnoreCase);

    public string CopiesLabel => SourceCopies.Count > 1 ? LocalizationService.Format("{0} copias disponibles", SourceCopies.Count) : SourcesLabel;

    public static bool IsPluginStore(string? store) =>
        !string.IsNullOrWhiteSpace(store) && store.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase);

    public string PlaytimeLabel => PlaytimeSeconds==0 && SourceCopies.Count>0 && SourceCopies.All(c=>(c.Store is "Epic" or "GOG" or "Amazon" or "EA" or "Ubisoft" or "BattleNet" or "Rockstar" or "Xbox" or "Itch" || IsPluginStore(c.Store)) && c.PlaytimeState=="Unknown") ? LocalizationService.Translate("Horas sin datos") : FormatDuration(PlaytimeSeconds);

    internal const string NoPlaytimeLabel = "No time";

    public string LibraryPlaytimeLabel => PlaytimeSeconds > 0 ? PlaytimeLabel : NoPlaytimeLabel;

    public string LastPlayedLabel => LastPlayedAtUtc is null
        ? LocalizationService.Translate(PlaytimeSeconds > 0 ? "Última partida no disponible" : "Sin última partida registrada")
        : LocalizationService.Format("Última partida {0}", LastPlayedAtUtc.Value.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture));

    public string Initials => string.Concat(Title.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Take(2).Select(word => char.ToUpperInvariant(word[0])));

    public bool IsInstalled => SourceCopies.Count > 0
        ? SourceCopies.Any(copy => copy.IsInstalled)
        : !string.IsNullOrWhiteSpace(ExecutablePath) && File.Exists(ExecutablePath);

    public bool HasSteamCopy => SourceCopies.Any(copy => copy.Store == "Steam");

    public bool IsUserAdded => SourceCopies.Count > 0 && SourceCopies.All(copy => copy.Store is "Equipo" or "Emulador");

    public string AvailabilityLabel => LocalizationService.Translate(IsInstalled
        ? "Instalado en este equipo"
        : HasSteamCopy ? "Disponible en la biblioteca de Steam" : SourceCopies.Any(copy => copy.Store is "Epic" or "GOG" or "Amazon" or "EA" or "Ubisoft" or "BattleNet" or "Rockstar" or "Xbox" or "Itch" || IsPluginStore(copy.Store)) ? "Guardado en tu biblioteca · consulta la copia para ver su cuenta" : "No se encuentra el ejecutable");

    public string PrimaryStoreLabel => !string.IsNullOrWhiteSpace(SourcesLabel) ? SourcesLabel : Platform;

    public string InstalledStateLabel => LocalizationService.TranslateKey(IsInstalled ? "LibraryTableInstalled" : "LibraryTableInAccount");

    public string PrimaryProvenanceLabel
    {
        get
        {
            var copy = SourceCopies.FirstOrDefault(c => c.IsInstalled) ?? SourceCopies.FirstOrDefault();
            return copy?.ProvenanceBadgeText ?? "";
        }
    }

    public string FavoriteDisplayLabel => IsFavorite ? "★" : "";

    public string HltbCompactSummary { get; init; } = "—";

    public int? HltbMainMinutes { get; init; }

    public string LastPlayedShortLabel => LastPlayedAtUtc is null
        ? "—"
        : LastPlayedAtUtc.Value.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture);

    public static string FormatDuration(long totalSeconds)
    {
        if (totalSeconds < 60)
        {
            return totalSeconds > 0 ? $"{totalSeconds} {LocalizationService.Translate("s")}" : $"0 {LocalizationService.Translate("h")}";
        }

        var totalMinutes = totalSeconds / 60;
        var hours = totalMinutes / 60;
        var minutes = totalMinutes % 60;
        var hourUnit = LocalizationService.Translate("h");
        var minuteUnit = LocalizationService.Translate("min");
        return hours == 0 ? $"{minutes} {minuteUnit}" : minutes == 0 ? $"{hours} {hourUnit}" : $"{hours} {hourUnit} {minutes} {minuteUnit}";
    }
}

public enum CopyEvidenceKind
{
    LocalExecutable,
    InstalledManifest,
    OwnedInAccount,
    SubscriptionCatalog,
    AccountHistoryOnly,
    ImportedFromExternalTool,
    EmulatedRom
}

public sealed record GameCopy(
    long Id,
    long GameId,
    string Store,
    string ExternalId,
    string LaunchTarget,
    string Arguments,
    string WorkingDirectory,
    long PlaytimeSeconds,
    DateTimeOffset? LastPlayedAtUtc,
    string? IconUrl = null,
    string? ProviderNamespace = null,
    string? CatalogItemId = null,
    string? ArtifactId = null,
    string InstallState = "Unknown",
    string OwnershipStatus = "Local",
    string? ManagedBy = null,
    string? CoverUrl = null, string? BackgroundUrl = null, string? CoverCachePath = null, string? BackgroundCachePath = null,
    string PlaytimeState = "Unknown",
    string SourceTitle = "",
    DateTimeOffset? LastSyncedAtUtc = null,
    DateTimeOffset? GameAddedAtUtc = null,
    string? InstallBackend = null,
    string? StableId = null,
    string? LibraryIdentity = null,
    bool IsRetired = false,
    string EvidenceKind = "")
{
    public string PlaytimeLabel => (Store is "Epic" or "GOG" or "Amazon" or "EA" or "Ubisoft" or "BattleNet" or "Rockstar" or "Xbox" or "Itch" || Game.IsPluginStore(Store)) && PlaytimeState == "Unknown" && PlaytimeSeconds == 0 ? LocalizationService.Translate("Horas sin datos") : Game.FormatDuration(PlaytimeSeconds);
    public string LastPlayedLabel => LastPlayedAtUtc is null
        ? LocalizationService.Translate(PlaytimeSeconds > 0 ? "Última partida no disponible" : "Sin última partida registrada")
        : LocalizationService.Format("Última partida {0}", LastPlayedAtUtc.Value.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture));
    public string PlaytimeStatusLabel => Store == "Epic" ? PlaytimeState switch
        { "Available" => LocalizationService.Format("Horas importadas de {0}", DisplayLabel), "Stale" => LocalizationService.Translate("Horas guardadas · actualización pendiente"), _ => "" }
        : Store is "GOG" or "Amazon" or "EA" or "Ubisoft" or "BattleNet" or "Rockstar" or "Xbox" or "Itch" || Game.IsPluginStore(Store) ? PlaytimeState switch
        { "Available" => LocalizationService.Format("Horas importadas de {0}", DisplayLabel), "Stale" => LocalizationService.Translate("Horas guardadas · actualización pendiente"), _ => LocalizationService.Format("{0} aún no ha proporcionado las horas", DisplayLabel) }
        : "";

    // The name of a store as it reads on its own, without the notes a copy adds (managed by LaunchLess, retired).
    public static string StoreLabel(string store)
    {
        if (Game.IsPluginStore(store))
            return Services.Storefronts.ConnectionProviderRegistry.Find(store)?.Name ?? store["plugin:".Length..];
        return LocalizationService.Translate(store switch
        {
            "Equipo" => "Este equipo",
            "Steam" => "Steam",
            "Epic" => "Epic Games",
            "Amazon" => "Amazon Games",
            "EA" => "EA app",
            "Ubisoft" => "Ubisoft Connect",
            "Rockstar" => "Rockstar Games",
            "BattleNet" => "Battle.net",
            "Xbox" => "Xbox",
            "Itch" => "itch.io",
            "Emulador" => "Emulador",
            _ => store
        });
    }

    public string DisplayLabel => StoreLabel(Store) + (IsManagedInstallation ? " · LaunchLess" : "") + (IsRetired ? " · " + LocalizationService.Translate("Retirada") : "");

    public bool IsManagedInstallation => (Store == "Epic" && InstallBackend == "Legendary")
        || (Store == "GOG" && InstallBackend == "Gogdl") || (Store == "Amazon" && InstallBackend == "Nile");

    public string StatusLabel => IsRetired ? LocalizationService.Translate("Copia retirada de la biblioteca")
        : IsManagedInstallation && IsInstalled ? LocalizationService.Translate("Installed with LaunchLess") : LocalizationService.Translate(Store switch
    {
        "Steam" => OwnershipStatus switch
        {
            "SharedAccount" => IsInstalled ? "Steam Families · instalado" : "Steam Families · compartido · no instalado",
            "Missing" => "No aparece en la última biblioteca de Steam",
            "OtherAccount" => "Guardado de otra cuenta · verifica el acceso en el cliente",
            "Disconnected" => "Cuenta sin conexión · acceso sin verificar",
            _ => IsInstalled ? "Instalado en Steam" : "Disponible en la biblioteca de Steam · no instalado"
        },
        "GOG" => OwnershipStatus switch
        {
            "OtherAccount" => "Guardado de otra cuenta · verifica el acceso en el cliente",
            "Missing" => "No aparece en la última biblioteca de la cuenta",
            "Disconnected" => "Cuenta sin conexión · acceso sin verificar",
            "Local" => IsInstalled ? "Instalado en este equipo" : "No se encuentra el ejecutable local",
            _ => IsInstalled ? "Instalado en este equipo" : "Disponible en la biblioteca de cuenta"
        },
        "Amazon" => OwnershipStatus switch
        {
            "CurrentAccount" => IsInstalled ? "Instalado" : "Disponible en la biblioteca de cuenta",
            "OtherAccount" => "Guardado de otra cuenta · verifica el acceso en el cliente",
            "Missing" => "No aparece en la última biblioteca de la cuenta",
            _ => "Cuenta sin conexión · acceso sin verificar"
        },
        "EA" => IsInstalled ? "Installed through EA app" : AccountLibraryStatus ?? "Local EA installation not found",
        "Ubisoft" => IsInstalled ? "Installed through Ubisoft Connect" : AccountLibraryStatus ?? "Local Ubisoft installation not found",
        "BattleNet" => IsInstalled ? "Instalado en este equipo" : AccountLibraryStatus ?? "No se encuentra la instalación local",
        "Rockstar" => IsInstalled ? "Local Rockstar installation found" : AccountLibraryStatus ?? "Local Rockstar installation not found",
        "Xbox" => string.Equals(ManagedBy, "PC Game Pass", StringComparison.OrdinalIgnoreCase)
            ? IsInstalled ? "PC Game Pass · instalado" : "PC Game Pass · disponible en suscripción"
            : IsInstalled ? "Instalado en Xbox" : AccountLibraryStatus ?? "No se encuentra la instalación local de Xbox",
        "Itch" => IsInstalled ? "Instalado en itch.io" : AccountLibraryStatus ?? "No se encuentra la instalación local de itch.io",
        "Epic" => IsInstalled ? "Instalado en Epic Games" : OwnershipStatus switch
        {
            "CurrentAccount" => "Adquirido en Epic · no instalado",
            "OtherAccount" => "Guardado de otra cuenta de Epic · verifica el acceso en el cliente",
            "Disconnected" => "Cuenta Epic desconectada · acceso sin verificar",
            "Missing" => "No aparece en la última biblioteca de Epic",
            _ => "Instalación de Epic sin verificar"
        },
        "Emulador" => IsInstalled ? "Emulador y ROM disponibles" : "Falta el emulador o la ROM",
        _ => File.Exists(LaunchTarget) ? "Instalado" : "Ruta no disponible"
    });

    // The state of a copy imported from an account library read through the store's web session (EA, Ubisoft, Battle.net).
    private string? AccountLibraryStatus => OwnershipStatus switch
    {
        "CurrentAccount" => "Disponible en la biblioteca de cuenta",
        "OtherAccount" => "Guardado de otra cuenta · verifica el acceso en el cliente",
        "Missing" => "No aparece en la última biblioteca de la cuenta",
        "Disconnected" => "Cuenta sin conexión · acceso sin verificar",
        _ => null
    };

    public CopyEvidenceKind EffectiveEvidenceKind
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(EvidenceKind)
                && Enum.TryParse<CopyEvidenceKind>(EvidenceKind, ignoreCase: true, out var parsed))
                return parsed;
            if (string.Equals(Store, "Emulador", StringComparison.OrdinalIgnoreCase))
                return CopyEvidenceKind.EmulatedRom;
            if (string.Equals(Store, "Equipo", StringComparison.OrdinalIgnoreCase))
                return CopyEvidenceKind.LocalExecutable;
            if (string.Equals(Store, "Xbox", StringComparison.OrdinalIgnoreCase)
                && string.Equals(ManagedBy, "PC Game Pass", StringComparison.OrdinalIgnoreCase))
                return CopyEvidenceKind.SubscriptionCatalog;
            if (string.Equals(InstallState, "Installed", StringComparison.OrdinalIgnoreCase) || IsInstalled)
                return CopyEvidenceKind.InstalledManifest;
            if (string.Equals(Store, "Xbox", StringComparison.OrdinalIgnoreCase))
                return CopyEvidenceKind.AccountHistoryOnly;
            return CopyEvidenceKind.OwnedInAccount;
        }
    }

    public string ProvenanceBadgeText
    {
        get
        {
            var store = StoreLabel(Store);
            if (OwnershipStatus == "Disconnected" && !IsInstalled)
                return LocalizationService.FormatKey("CopyProvenanceDisconnected", store);
            return EffectiveEvidenceKind switch
            {
                CopyEvidenceKind.LocalExecutable => LocalizationService.TranslateKey("CopyProvenanceLocalExecutable"),
                CopyEvidenceKind.EmulatedRom => LocalizationService.TranslateKey("CopyProvenanceEmulatedRom"),
                CopyEvidenceKind.ImportedFromExternalTool => LocalizationService.TranslateKey("CopyProvenanceImportedExternal"),
                CopyEvidenceKind.SubscriptionCatalog => IsInstalled
                    ? LocalizationService.TranslateKey("CopyProvenanceSubscriptionInstalled")
                    : LocalizationService.TranslateKey("CopyProvenanceSubscription"),
                CopyEvidenceKind.AccountHistoryOnly => IsInstalled
                    ? LocalizationService.FormatKey("CopyProvenanceInstalledStore", store)
                    : LocalizationService.FormatKey("CopyProvenanceHistoryOnly", store),
                CopyEvidenceKind.InstalledManifest => LocalizationService.FormatKey("CopyProvenanceInstalledStore", store),
                _ => IsInstalled
                    ? LocalizationService.FormatKey("CopyProvenanceInstalledStore", store)
                    : LocalizationService.FormatKey("CopyProvenanceOwnedStore", store)
            };
        }
    }

    public string ProvenanceDetailText => string.IsNullOrWhiteSpace(StatusLabel)
        ? ProvenanceBadgeText
        : $"{ProvenanceBadgeText} · {StatusLabel}";

    public string WillLaunchWithClientText
    {
        get
        {
            if (IsManagedInstallation)
                return LocalizationService.FormatKey("CopyWillLaunchManaged", InstallBackend ?? "LaunchLess");
            if (string.Equals(Store, "Emulador", StringComparison.OrdinalIgnoreCase))
            {
                var emulator = Path.GetFileName(LaunchTarget);
                return string.IsNullOrWhiteSpace(emulator)
                    ? LocalizationService.TranslateKey("CopyWillLaunchDirect")
                    : LocalizationService.FormatKey("CopyWillLaunchWithClient", emulator);
            }
            if (string.Equals(Store, "Equipo", StringComparison.OrdinalIgnoreCase))
                return LocalizationService.TranslateKey("CopyWillLaunchDirect");
            if (string.Equals(Store, "GOG", StringComparison.OrdinalIgnoreCase)
                && IsInstalled
                && !LaunchTarget.Contains("://", StringComparison.Ordinal))
                return LocalizationService.TranslateKey("CopyWillLaunchDirect");
            return LocalizationService.FormatKey("CopyWillLaunchWithClient", StoreLabel(Store));
        }
    }

    public string LaunchDescription => IsManagedInstallation ? "LaunchLess · " + (Store == "Epic" ? "Epic Games" : Store == "Amazon" ? "Amazon Games" : "GOG") : LocalizationService.Translate(Store switch
    {
        "Steam" => $"Steam · AppID {ExternalId}",
        "Epic" => string.IsNullOrWhiteSpace(ManagedBy) ? "Epic Games" : $"Epic Games · requiere {ManagedBy}",
        "Xbox" => string.Equals(ManagedBy, "PC Game Pass", StringComparison.OrdinalIgnoreCase)
            ? "Xbox · PC Game Pass"
            : LaunchTarget.StartsWith("xbox-app://", StringComparison.OrdinalIgnoreCase)
                ? "Xbox · " + LaunchTarget["xbox-app://".Length..]
                : "Xbox",
        "Itch" => Path.GetFileName(LaunchTarget).Equals("itch-setup.exe", StringComparison.OrdinalIgnoreCase)
            ? $"itch.io · {ExternalId}"
            : LaunchTarget,
        "Emulador" => $"{Path.GetFileName(LaunchTarget)} · {ExternalId}",
        _ => LaunchTarget
    });

    internal (string Store, bool IsRetired, string InstallState, string WorkingDirectory, string LaunchTarget, string ExternalId, string? InstallBackend, bool Result)? CachedInstallState { get; init; }

    public bool IsInstalled => !IsRetired && (
        CachedInstallState is { } cached
        && string.Equals(cached.Store, Store, StringComparison.Ordinal)
        && cached.IsRetired == IsRetired
        && string.Equals(cached.InstallState, InstallState, StringComparison.Ordinal)
        && string.Equals(cached.WorkingDirectory, WorkingDirectory, StringComparison.Ordinal)
        && string.Equals(cached.LaunchTarget, LaunchTarget, StringComparison.Ordinal)
        && string.Equals(cached.ExternalId, ExternalId, StringComparison.Ordinal)
        && string.Equals(cached.InstallBackend, InstallBackend, StringComparison.Ordinal)
            ? cached.Result
            : EvaluateInstalled());

    public bool EvaluateInstalled() => !IsRetired && (Store switch
    {
        "Epic" => InstallState != "NotInstalled" && Directory.Exists(WorkingDirectory),
        "GOG" when InstallBackend == "Gogdl" => InstallState == "Installed" && Directory.Exists(WorkingDirectory),
        "Amazon" when InstallBackend == "Nile" => InstallState == "Installed" && Directory.Exists(WorkingDirectory),
        "Emulador" => File.Exists(LaunchTarget) && File.Exists(ExternalId),
        "Steam" => InstallState == "Installed" && Directory.Exists(WorkingDirectory),
        // A Battle.net game starts through the client, which stays installed after the game is removed.
        "BattleNet" => File.Exists(LaunchTarget) && Directory.Exists(WorkingDirectory),
        // Packaged Xbox games activate by AUMID (xbox-app://PFN!AppId); Win32 installs also have an executable on disk.
        "Xbox" => (LaunchTarget.StartsWith("xbox-app://", StringComparison.OrdinalIgnoreCase)
            && InstallState == "Installed"
            && (string.IsNullOrWhiteSpace(WorkingDirectory) || Directory.Exists(WorkingDirectory)))
            || File.Exists(LaunchTarget),
        // An itch.io game launched through itch-setup.exe stays installed only while its cave folder exists.
        "Itch" => File.Exists(LaunchTarget) && (string.IsNullOrWhiteSpace(WorkingDirectory) || Directory.Exists(WorkingDirectory)),
        _ => File.Exists(LaunchTarget)
    });

    internal GameCopy WithCachedInstallState() => this with
    {
        CachedInstallState = (Store, IsRetired, InstallState, WorkingDirectory, LaunchTarget, ExternalId, InstallBackend, EvaluateInstalled())
    };

}

public sealed record GameAchievement(
    string ExternalId,
    string Name,
    string Description,
    string? IconUrl,
    bool IsUnlocked,
    DateTimeOffset? UnlockedAtUtc,
    bool IsSecret,
    string Provider = "Steam",
    string State = "Unlocked",
    long? ProgressValue = null,
    long? ProgressTarget = null,
    int? ExperiencePoints = null,
    string? Tier = null,
    double? RarityPercent = null,
    bool IsVerified = true,
    DateTimeOffset? ObservedAtUtc = null,
    int? ScoreValue = null,
    string? ScoreUnit = null)
{
    public string StateLabel => LocalizationService.Translate(!IsVerified ? "Sin verificar"
        : IsUnlocked ? "Desbloqueado"
        : State == LaunchLess.Desktop.Models.Achievements.AchievementState.Locked ? "Pendiente"
        : "Sin datos");
    public string UnlockedAtLabel => IsUnlocked && UnlockedAtUtc is not null
        ? LocalizationService.Translate("Conseguido") + " " + UnlockedAtUtc.Value.ToLocalTime().ToString("d MMM yyyy", System.Globalization.CultureInfo.GetCultureInfo(LocalizationService.CurrentCode)) : "";
    public string MetadataLabel => FormatMetadata(includeRarity: true);
    public string MetadataWithoutRarityLabel => FormatMetadata(includeRarity: false);
    public string? GlobalUnlockPercentageLabel => RarityPercent is >= 0 and <= 100
        ? (RarityPercent.Value / 100d).ToString("0.#%", System.Globalization.CultureInfo.CurrentCulture)
        : null;

    private string FormatMetadata(bool includeRarity) => string.Join(" · ", new[]
        {
            ExperiencePoints is > 0 ? $"{ExperiencePoints} XP" : null,
            ScoreValue is > 0 && !string.IsNullOrWhiteSpace(ScoreUnit) ? $"{ScoreValue} {ScoreUnit}" : null,
            string.IsNullOrWhiteSpace(Tier) ? null : Tier,
            includeRarity && RarityPercent is >= 0 and <= 100 ? $"{RarityPercent.Value.ToString("0.#", System.Globalization.CultureInfo.CurrentCulture)} {LocalizationService.Translate("de jugadores")}" : null
        }.Where(value => value is not null));
    public string DetailLabel => string.Join(" · ", new[]
        { string.IsNullOrWhiteSpace(UnlockedAtLabel) ? null : UnlockedAtLabel, string.IsNullOrWhiteSpace(MetadataLabel) ? null : MetadataLabel }
        .Where(value => value is not null));
}

public sealed record SteamOwnedGame(
    uint AppId,
    string Name,
    long PlaytimeSeconds,
    DateTimeOffset? LastPlayedAtUtc,
    string? IconUrl = null,
    bool IsFamilyShared = false,
    IReadOnlyList<string>? OwnerSteamIds = null);

public sealed record SteamSyncReport(int AddedGames, int LinkedCopies, int UpdatedGames, int TotalGames, int MetadataGamesUpdated = 0,
    bool HasPendingMetadata = false);

public sealed record InstalledGameImport(
    string Store,
    string ExternalId,
    string Name,
    string LaunchTarget,
    string Arguments,
    string WorkingDirectory,
    string? ProviderNamespace = null,
    string? CatalogItemId = null,
    string? CoverUrl = null);

public sealed record InstalledImportReport(int AddedGames, int LinkedCopies, int UpdatedCopies, int TotalGames);

public sealed record SteamAchievementDefinition(
    string ApiName,
    string Name,
    string Description,
    string? IconUrl,
    bool IsUnlocked,
    DateTimeOffset? UnlockedAtUtc,
    bool IsSecret);

public sealed record GameDraft(
    string Title,
    string Platform,
    string ExecutablePath,
    string Arguments,
    string WorkingDirectory,
    string? CoverPath,
    string Tags,
    string Collection,
    bool IsEmulated = false,
    string RomPath = "");

public sealed record ActivityBar(string Label, int Sessions, double Height)
{
    public DateTimeOffset StartsAt { get; init; }
    public DateTimeOffset EndsAt { get; init; }
    public long DurationSeconds { get; init; }
    public IReadOnlyList<ActivityGameTime> TopGames { get; init; } = [];
    public string Tooltip => Label + " · " + Game.FormatDuration(DurationSeconds) +
        (TopGames.Count == 0 ? "\n" + LocalizationService.Translate("Sin actividad") : "\n" + string.Join("\n", TopGames.Select(game => game.Title + " · " + Game.FormatDuration(game.Seconds))));
}

public enum ActivityPeriod { Year, Fortnight, Week }
public sealed record ActivityGameTime(long GameId, string Title, long Seconds);
public sealed record ActivitySession(long GameId, string Title, DateTimeOffset StartedAt, DateTimeOffset? EndedAt, long Seconds);

public sealed record AchievementRecentUnlock(
    string GameTitle,
    string AchievementName,
    string Provider,
    DateTimeOffset UnlockedAtUtc,
    long GameId = 0,
    string? IconUrl = null,
    double? RarityPercent = null)
{
    public string ProviderLabel => GameCopy.StoreLabel(Provider);
    public string DetailLabel => $"{ProviderLabel} · {UnlockedAtUtc.ToLocalTime():d MMM yyyy}";
    public string? RarityLabel => RarityPercent is >= 0 and <= 100
        ? $"{RarityPercent.Value.ToString("0.#", CultureInfo.CurrentCulture)}%"
        : null;
    public bool HasRarity => RarityLabel is not null;
    public bool HasIcon => !string.IsNullOrWhiteSpace(IconUrl);
    public bool CanOpenGame => GameId > 0;
}

public sealed record ProfileData(
    int GamesTotal,
    long PlaytimeSeconds,
    int SessionsTotal,
    int SessionsLastYear,
    IReadOnlyList<ActivityGameSummary> RecentlyPlayed,
    IReadOnlyList<ActivityGameSummary> MostPlayed,
    IReadOnlyList<ActivityBar> ActivityWeeks,
    int AchievementsUnlocked = 0,
    int AchievementsTotal = 0,
    int PlatinumGames = 0)
{
    public string PlaytimeLabel => Game.FormatDuration(PlaytimeSeconds);
    public long LocalSessionSeconds { get; init; }
    public long RemoteProviderSeconds { get; init; }
    public string LocalSessionTimeLabel => Game.FormatDuration(Math.Max(0, LocalSessionSeconds));
    public string RemoteProviderTimeLabel => Game.FormatDuration(Math.Max(0, RemoteProviderSeconds));
    public IReadOnlyList<ActivityGameSummary> GamesToResume { get; init; } = Array.Empty<ActivityGameSummary>();
    public IReadOnlyList<Game> PendingLocalGames { get; init; } = Array.Empty<Game>();

    public IReadOnlyList<ProfilePlaytimeGame> MostPlayedOverall { get; init; } = Array.Empty<ProfilePlaytimeGame>();
    public IReadOnlyList<Game> RecentlyPlayedOverall { get; init; } = Array.Empty<Game>();
    public IReadOnlyList<ProfileAchievementGameSummary> TopAchievementGames { get; init; } = Array.Empty<ProfileAchievementGameSummary>();
    public IReadOnlyList<ProfileAchievementGameSummary> ClosestToCompletionGames { get; init; } = Array.Empty<ProfileAchievementGameSummary>();
    public IReadOnlyList<ProfileAchievementGameSummary> CompletedAchievementGames { get; init; } = Array.Empty<ProfileAchievementGameSummary>();
    public IReadOnlyList<AchievementRecentUnlock> RarestAchievements { get; init; } = Array.Empty<AchievementRecentUnlock>();
    public IReadOnlyList<ProfileStoreBreakdown> StoreBreakdown { get; init; } = Array.Empty<ProfileStoreBreakdown>();
    public IReadOnlyList<ProfileTagStat> TopGenres { get; init; } = Array.Empty<ProfileTagStat>();
    public bool TopGenresFromTags { get; init; }

    public int InstalledGamesCount { get; init; }
    public int FavoriteGamesCount { get; init; }
    public int PlayedGamesCount { get; init; }
    public int CollectionsCount { get; init; }
    public int CapturesCount { get; init; }
    public int GamesWithAchievementsCount { get; init; }
    public double AverageAchievementCompletion { get; init; }
    public long LongestSessionSeconds { get; init; }
    public long AverageSessionSeconds { get; init; }
    public int ActivePlayDaysLastYear { get; init; }
    public int CurrentPlayStreakDays { get; init; }
    public int BestPlayStreakDays { get; init; }
    public string? HeroBackdropSource { get; init; }

    public IReadOnlyList<AchievementRecentUnlock> RecentAchievements { get; init; } = Array.Empty<AchievementRecentUnlock>();
    public int AchievementsHundredPercentGames { get; init; }
    public int TrophyGoldUnlocked { get; init; }
    public int TrophyGoldTotal { get; init; }
    public int TrophySilverUnlocked { get; init; }
    public int TrophySilverTotal { get; init; }
    public int TrophyBronzeUnlocked { get; init; }
    public int TrophyBronzeTotal { get; init; }
    public int EpicAchievementXp { get; init; }
    public int EpicOfficialPlatinumAwards { get; init; }
    public string EpicAwardLabel => LocalizationService.Translate("Premios oficiales de Epic") + ": " + EpicOfficialPlatinumAwards.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);
    public int AchievementSyncPending { get; init; }
    public string AchievementCountLabel => $"{AchievementsUnlocked:N0} / {AchievementsTotal:N0}";
    public string AchievementPendingLabel => AchievementSyncPending == 0
        ? LocalizationService.Translate("No hay juegos pendientes de sincronizar")
        : AchievementSyncPending.ToString("N0", System.Globalization.CultureInfo.CurrentCulture) + " " + LocalizationService.Translate("juegos pendientes de sincronizar");
    public string EpicXpLabel => $"{EpicAchievementXp:N0} XP Epic";

    public string HoursTotalLabel => Game.FormatDuration(Math.Max(0, PlaytimeSeconds));
    public double OverallAchievementRatio => AchievementsTotal > 0 ? Math.Clamp((double)AchievementsUnlocked / AchievementsTotal, 0d, 1d) : 0d;
    public int OverallAchievementPercent => (int)Math.Round(OverallAchievementRatio * 100d);
    public int AverageAchievementCompletionPercent => (int)Math.Round(Math.Clamp(AverageAchievementCompletion, 0d, 1d) * 100d);
    public double PlayedGamesRatio => GamesTotal > 0 ? Math.Clamp((double)PlayedGamesCount / GamesTotal, 0d, 1d) : 0d;
    public int PlayedGamesPercent => (int)Math.Round(PlayedGamesRatio * 100d);
    public int UnplayedGamesCount => Math.Max(0, GamesTotal - PlayedGamesCount);
    public string LongestSessionLabel => LongestSessionSeconds > 0 ? Game.FormatDuration(LongestSessionSeconds) : "—";
    public string AverageSessionLabel => AverageSessionSeconds > 0 ? Game.FormatDuration(AverageSessionSeconds) : "—";
    public string BestPlayStreakLabel => BestPlayStreakDays > 0
        ? LocalizationService.FormatKey("ProfileStreakDays", BestPlayStreakDays)
        : "—";
    public string CurrentPlayStreakLabel => CurrentPlayStreakDays > 0
        ? LocalizationService.FormatKey("ProfileStreakDays", CurrentPlayStreakDays)
        : "—";
}
