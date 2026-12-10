using System.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace LaunchLess.Desktop.Services;

public sealed partial class GameLaunchService
{
    internal const string QuickResumePreference = "overlay.quickResume.enabled";
    private readonly object _quickResumeGate = new();
    private readonly Dictionary<string, QuickResumeState> _quickResume = new(StringComparer.Ordinal);
    private readonly HashSet<string> _quickResumeClosing = new(StringComparer.Ordinal);
    private bool _quickResumeEnabled, _quickResumeStopping;
    internal event Action? QuickResumeChanged;

    private sealed class QuickResumeState
    {
        internal SafeFileHandle? Handle;
        internal long PausedAt;
        internal TimeSpan Total;

        internal TimeSpan PausedDuration => Total + (Handle is null ? TimeSpan.Zero : Stopwatch.GetElapsedTime(PausedAt));

        internal void Release()
        {
            if (Handle is null) return;
            Total = PausedDuration;
            Handle.Dispose();
            Handle = null;
        }
    }

    internal void ConfigureQuickResume(bool enabled)
    {
        lock (_quickResumeGate) _quickResumeEnabled = enabled;
    }

    internal bool CanOfferQuickResume(GameLaunchSnapshot launch)
    {
        lock (_quickResumeGate)
        {
            return IsQuickResumePaused(launch.LaunchId)
                || _quickResumeEnabled && !_quickResumeStopping && WindowsGameSuspension.IsSupported
                && CanSuspend(launch);
        }
    }

    internal IReadOnlyList<GameLaunchSnapshot> GetPausedLaunches()
    {
        lock (_quickResumeGate)
            return _quickResume.Where(pair => pair.Value.Handle is not null)
                .Select(pair => _launches.GetValueOrDefault(pair.Key)).OfType<GameLaunchSnapshot>()
                .Where(launch => !launch.IsTerminal).ToArray();
    }

    internal bool IsQuickResumePaused(string id)
    {
        lock (_quickResumeGate) return _quickResume.GetValueOrDefault(id)?.Handle is not null;
    }

    internal Task<bool> IsCopyApprovedForPauseAsync(GameLaunchSnapshot launch) =>
        ReadCopyApprovalAsync(QuickResumeCopyKey(launch.GameCopyId));

    private async Task<bool> ReadCopyApprovalAsync(string key) =>
        await store.GetPreferenceAsync(key).ConfigureAwait(false) == "true";

    internal Task ApproveCopyForPauseAsync(GameLaunchSnapshot launch) =>
        store.SetPreferenceAsync(QuickResumeCopyKey(launch.GameCopyId), "true");

    private static string QuickResumeCopyKey(long copyId) => FormattableString.Invariant($"overlay.quickResume.copy.{copyId}");

    internal bool TryPauseGame(string id)
    {
        lock (_quickResumeGate)
        {
            if (_quickResumeClosing.Contains(id) || !_launches.TryGetValue(id, out var launch)
                || !CanOfferQuickResume(launch) || IsQuickResumePaused(id)
                || launch.Process is not { } evidence) return false;
            try
            {
                if (LocalProcessTree.HasQuickResumeBlockingProcess(evidence.ProcessId)) return false;
                var handle = WindowsGameSuspension.TrySuspend(evidence, IsWindowOwnedBy);
                if (handle is null) return false;
                if (!_quickResume.TryGetValue(id, out var state)) _quickResume[id] = state = new();
                state.Handle = handle;
                state.PausedAt = Stopwatch.GetTimestamp();
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                AppDiagnosticsLog.Warning("QuickResume", "Could not suspend the game", error);
                return false;
            }
        }
        QuickResumeChanged?.Invoke();
        return true;
    }

    private bool CanSuspend(GameLaunchSnapshot launch)
    {
        const string unsupportedEmulator = "Emulador";
        if (launch.GameCopyId <= 0 || launch.State is not (GameLaunchState.WindowAvailable or GameLaunchState.Running)
            || launch.Process is not { IsElevated: false, ProcessId: > 0, WindowHandle: not 0 } process
            || process.ProcessId == Environment.ProcessId) return false;
        var reservation = _launchReservations.Values.FirstOrDefault(item => item.Id == launch.LaunchId);
        return reservation is { } && !string.Equals(reservation.Store, unsupportedEmulator, StringComparison.OrdinalIgnoreCase)
            && !_launches.Values.Any(other => !other.IsTerminal && other.LaunchId != launch.LaunchId && other.Process?.ProcessId == process.ProcessId);
    }

    internal bool ResumePausedGame(string id)
    {
        lock (_quickResumeGate)
        {
            if (!_quickResume.TryGetValue(id, out var state) || state.Handle is null) return false;
            state.Release();
        }
        QuickResumeChanged?.Invoke();
        return true;
    }

    private bool BeginGameClose(string id)
    {
        lock (_quickResumeGate) return _quickResumeClosing.Add(id);
    }

    private void EndGameClose(string id)
    {
        lock (_quickResumeGate) _quickResumeClosing.Remove(id);
    }

    internal void ReleaseAndStopPauses()
    {
        lock (_quickResumeGate)
        {
            _quickResumeStopping = true;
            foreach (var state in _quickResume.Values) state.Release();
        }
    }

    private TimeSpan PausedDuration(string id)
    {
        lock (_quickResumeGate) return _quickResume.GetValueOrDefault(id)?.PausedDuration ?? TimeSpan.Zero;
    }

    private long ActivePlaySeconds(string launchId, long seconds) => Math.Max(0, seconds - (long)PausedDuration(launchId).TotalSeconds);

    internal TimeSpan SeenGameElapsed(GameLaunchSnapshot launch, DateTimeOffset now)
    {
        var active = now - (launch.ObservedAtUtc ?? launch.UpdatedAtUtc) - PausedDuration(launch.LaunchId);
        return active > TimeSpan.Zero ? active : TimeSpan.Zero;
    }

    internal long PresenceStartUnixSeconds(GameLaunchSnapshot launch) =>
        ((launch.ObservedAtUtc ?? launch.UpdatedAtUtc) + PausedDuration(launch.LaunchId)).ToUnixTimeSeconds();

    internal GameLaunchSnapshot? GetPresenceLaunch(string? preferredLaunch) => _launches.Values
        .Where(launch => launch.State is GameLaunchState.GameObserved or GameLaunchState.WindowAvailable or GameLaunchState.Running
            && launch.Process is { } process && !IsQuickResumePaused(launch.LaunchId) && IsSameProcess(process))
        .OrderByDescending(launch => launch.LaunchId == preferredLaunch)
        .ThenByDescending(launch => launch.ObservedAtUtc ?? launch.UpdatedAtUtc)
        .FirstOrDefault();
}
