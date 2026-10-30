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
    StoreCapability Achievements);

public sealed record StoreAccountIdentity(string Provider, string AccountId, string DisplayName);

public sealed record StoreConnectionSummary(StoreAccountIdentity Account, string Method, StoreCapabilities Capabilities);

public enum StoreNavigationDecision
{
    AllowOfficialPage,
    CaptureAuthorization,
    OpenVerifiedFederatedPopup,
    Reject
}
