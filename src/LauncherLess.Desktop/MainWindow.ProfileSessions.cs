using System.Diagnostics;
using System.Windows;
using LauncherLess.Desktop.Infrastructure;

namespace LauncherLess.Desktop;

// Each local profile has its own library, store connections, subscriptions and settings. Changing profile opens that profile's
// session (a new window bound to its library) and closes this one, which stops its work as when LauncherLess exits.
public partial class MainWindow
{
    private readonly TaskCompletionSource _consolePresented = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _closedCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal LibraryStore Store => _store;

    /// <summary>Opens straight into Console (or the desktop) regardless of the profile's startup choice.</summary>
    internal bool? OpenInConsole { get; set; }

    /// <summary>The profile was already chosen: Console enters it without showing the profile selector again.</summary>
    internal bool SkipConsoleProfileSelector { get; set; }

    /// <summary>Completes when Console has shown its first view.</summary>
    internal Task ConsolePresented => _consolePresented.Task;

    internal async Task<bool> HasRunningGameAsync() =>
        _viewModel.GameLauncher.ActiveGameLaunch is not null || await _store.HasRunningPlaySessionAsync();

    internal async Task<bool> PauseDownloadsForProfileSwitchAsync()
    {
        try { return await _viewModel.Downloads.PauseForProfileSwitchAsync(); }
        catch (ObjectDisposedException) { return false; }
    }

    internal async Task ResumeDownloadsAfterProfileSwitchAsync()
    {
        try { await _viewModel.Downloads.SetQueuePausedAsync(false, CancellationToken.None, persistPreference: false); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Closes this session after another profile's session has been shown, without exiting LauncherLess.</summary>
    internal async Task CloseForProfileSwitchAsync()
    {
        _allowExit = true;
        if (_closingSessions || _sessionsStopped)
        {
            await _closedCompletion.Task;
            return;
        }
        _closingSessions = true;
        _controllerWindow?.Close();
        Hide();
        try { await StopSessionsAsync(); }
        catch (Exception error)
        {
            Trace.WriteLine($"Closing the previous profile session: {error.GetType().Name}");
            _sessionsStopped = true;
        }
        Close();
        await _closedCompletion.Task;
    }

    private async Task SwitchProfileFromConsoleAsync(string profileId)
    {
        var next = await App.PrepareProfileSessionAsync(this, profileId, console: true, _exitCancellation.Token);
        await App.CompleteProfileSwitchAsync(this, next);
    }

    // The profile of this session was deleted while it was open (from the Console selector): the next profile takes its place.
    private async Task<bool> LeaveRemovedProfileAsync(bool console)
    {
        if (_store.Profiles is not { } profiles || _allowExit || !await _store.IsLocalProfileRemovedAsync()) return false;
        try
        {
            var next = await App.PrepareProfileSessionAsync(this, await profiles.GetActiveProfileIdAsync(), console, _exitCancellation.Token);
            await App.CompleteProfileSwitchAsync(this, next);
            return true;
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Leaving a removed profile: {error.GetType().Name}");
            return false;
        }
    }
}
