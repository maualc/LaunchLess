namespace LaunchLess.Desktop.Models.Plugins;

public enum PluginKind
{
    Declarative,
    DotNet
}

public enum PluginHealthState
{
    Disabled,
    Ready,
    NeedsApproval,
    Incompatible,
    Faulted,
    Quarantined
}

public sealed record PluginPermissions(
    string Library = "none",
    IReadOnlyList<string>? Launch = null,
    IReadOnlyList<string>? NetworkHosts = null,
    bool Notifications = false,
    bool Secrets = false,
    bool ExternalProcess = false)
{
    public IReadOnlyList<string> LaunchHooks => Launch ?? [];
    public IReadOnlyList<string> AllowedNetworkHosts => NetworkHosts ?? [];
    public bool AllowsLibraryRead => Library is "read" or "writeMetadata" or "writeCopies";
    public bool AllowsMetadataWrite => Library is "writeMetadata" or "writeCopies";
    public bool AllowsCopyWrite => Library == "writeCopies";
    public bool HasAnyPermission =>
        AllowsLibraryRead || LaunchHooks.Count > 0 || AllowedNetworkHosts.Count > 0
        || Notifications || Secrets || ExternalProcess;
}

public sealed record PluginSettingOption(string Value, string Label);

public sealed record PluginSettingField(
    string Key,
    string Label,
    string Type = "text",
    string? Description = null,
    string? DefaultValue = null,
    IReadOnlyList<PluginSettingOption>? Options = null,
    bool Required = false);

public sealed record PluginDeclarativeAction(
    string Id,
    string Label,
    string UrlTemplate,
    IReadOnlyList<string>? Stores = null,
    bool OnlyInstalled = false);

public sealed record PluginThemeContribution(
    string Id,
    string Name,
    IReadOnlyList<string> Surface,
    string Accent,
    string? Backdrop = null);

public sealed record PluginNewsFeedContribution(
    string Name,
    string Url,
    string Group = "Media",
    string Language = "en",
    string? Site = null);

public sealed record PluginEmulationSystemContribution(
    string Key,
    string DisplayName,
    string ShortName,
    int RaConsoleId,
    IReadOnlyList<string> Extensions,
    IReadOnlyList<string>? PreferredCores = null,
    bool SupportsOpticalDiscs = false,
    string? HashNotes = null);

public sealed record PluginContributions(
    IReadOnlyList<string>? Themes = null,
    IReadOnlyList<string>? NewsFeeds = null,
    IReadOnlyList<string>? EmulationSystems = null,
    IReadOnlyDictionary<string, string>? Localizations = null,
    IReadOnlyList<PluginDeclarativeAction>? GameActions = null,
    IReadOnlyList<PluginSettingField>? SettingsSchema = null);

public sealed record PluginManifest(
    int SchemaVersion,
    string Id,
    string Name,
    string Version,
    string ApiVersion,
    PluginKind Kind,
    string Author,
    string Description,
    string? MinAppVersion = null,
    string? Homepage = null,
    string? License = null,
    string? Icon = null,
    string? EntryAssembly = null,
    string? EntryType = null,
    IReadOnlyList<string>? Capabilities = null,
    PluginPermissions? Permissions = null,
    PluginContributions? Contributions = null)
{
    public IReadOnlyList<string> DeclaredCapabilities => Capabilities ?? [];
    public PluginPermissions EffectivePermissions => Permissions ?? new PluginPermissions();
    public PluginContributions EffectiveContributions => Contributions ?? new PluginContributions();
}

public sealed record StoredPluginState(
    string PluginId,
    bool IsEnabled,
    string InstalledVersion,
    string GrantedPermissionsJson,
    PluginHealthState HealthState,
    int ConsecutiveFailures,
    string? LastError,
    DateTimeOffset UpdatedAtUtc);

public sealed record PluginAssociationRecord(
    string PluginId,
    string EntityType,
    long EntityId,
    string ExternalId,
    string? MetadataJson,
    DateTimeOffset UpdatedAtUtc);

public sealed record InstalledPluginRecord(
    PluginManifest Manifest,
    string InstallDirectory,
    string PackageHashSha256,
    StoredPluginState? State,
    bool IsCompatible,
    string? CompatibilityError)
{
    public string Id => Manifest.Id;
    public bool IsEnabled => State?.IsEnabled == true && IsCompatible && EffectiveHealth is PluginHealthState.Ready or PluginHealthState.Faulted;
    public PluginHealthState EffectiveHealth
    {
        get
        {
            if (!IsCompatible) return PluginHealthState.Incompatible;
            if (State is null) return PluginHealthState.Disabled;
            if (State.HealthState == PluginHealthState.Quarantined) return PluginHealthState.Quarantined;
            if (State.HealthState == PluginHealthState.NeedsApproval) return PluginHealthState.NeedsApproval;
            if (State.HealthState == PluginHealthState.Faulted) return PluginHealthState.Faulted;
            return State.IsEnabled ? PluginHealthState.Ready : PluginHealthState.Disabled;
        }
    }
}
