namespace LauncherLess.Desktop.Models.Authentication;

public enum StoreSignInState
{
    Idle,
    OpeningBrowser,
    WaitingForUser,
    CapturingAuthorization,
    VerifyingAccount,
    ReadyToActivate,
    Completed,
    Cancelled,
    NeedsSignIn,
    Failed
}

public enum StoreCapabilityState
{
    Available,
    NotVerified,
    Unsupported,
    NeedsSignIn
}

public sealed record StoreCapability(StoreCapabilityState State, string Reason);

public sealed record StoreCapabilities(
    StoreCapability Library,
    StoreCapability Playtime,
    StoreCapability Achievements)
{
    // Null means that this capability has not yet been evaluated by the provider.
    public StoreCapability? LocalDetection { get; init; }
    public StoreCapability? Launch { get; init; }
    public StoreCapability? Installation { get; init; }
    public StoreCapability? Updates { get; init; }
    public StoreCapability? Uninstallation { get; init; }
}

public sealed record StoreAccountIdentity(string Provider, string AccountId, string DisplayName);

public enum StoreNavigationDecision
{
    AllowOfficialPage,
    CaptureAuthorization,
    OpenVerifiedFederatedPopup,
    Reject
}
