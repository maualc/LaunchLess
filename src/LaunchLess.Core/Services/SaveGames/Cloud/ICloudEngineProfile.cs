using LaunchLess.Desktop.Models;

namespace LaunchLess.Desktop.Services.SaveGames.Cloud;

internal interface ICloudEngineProfile
{
    Task<bool> IsConnectedAsync(GameCopy copy, CancellationToken ct);
    Task<T> UseAsync<T>(GameCopy copy, Func<string, Task<T>> action, CancellationToken ct);
}
