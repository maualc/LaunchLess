namespace LaunchLess.Core.Services.Steam;

/// <summary>
/// Raised when Steam rejects the active API key or web session and requires the user to reconnect.
/// </summary>
public sealed class CoreSteamConnectionRequiredException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException)
{
}
