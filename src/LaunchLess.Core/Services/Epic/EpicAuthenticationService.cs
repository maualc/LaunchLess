using LaunchLess.Desktop.Models.Epic;
using System.Diagnostics;

namespace LaunchLess.Desktop.Services.Epic;

public sealed class EpicAuthenticationService(EpicApiClient api)
{
    public static Uri IntegratedLoginUri { get; } = new("https://www.epicgames.com/id/login?responseType=code");

    public static Uri AuthorizationCodeUri { get; } =
        new("https://www.epicgames.com/id/api/redirect?clientId=34a02cf8f4414e29b15921876da36f9a&responseType=code");

    public static Uri SignInForAuthorizationCodeUri { get; } =
        new("https://www.epicgames.com/id/login?redirectUrl=" + Uri.EscapeDataString(AuthorizationCodeUri.AbsoluteUri));

    public static void OpenSignIn() => Process.Start(new ProcessStartInfo
    {
        FileName = "https://www.epicgames.com/id/login",
        UseShellExecute = true
    })?.Dispose();

    public static void OpenSignInForAuthorizationCode() => Process.Start(new ProcessStartInfo
    {
        FileName = SignInForAuthorizationCodeUri.AbsoluteUri,
        UseShellExecute = true
    })?.Dispose();

    public static void OpenAuthorizationCode() => Process.Start(new ProcessStartInfo
    {
        FileName = AuthorizationCodeUri.AbsoluteUri,
        UseShellExecute = true
    })?.Dispose();

    public async Task<EpicAuthenticationResult> AuthenticateAsync(string code, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        progress?.Report("Validando la cuenta de Epic…");
        var session = await api.ExchangeCodeAsync(code, ct);
        await api.ValidateAccountAsync(session, ct);
        var library = await api.GetLibraryAsync(session, progress, ct);
        return new EpicAuthenticationResult(session, library);
    }
}
