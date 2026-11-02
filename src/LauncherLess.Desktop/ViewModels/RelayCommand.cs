using System.Windows.Input;
using System.Diagnostics;

namespace LauncherLess.Desktop.ViewModels;

public sealed class RelayCommand(Action execute, Func<bool>? canExecute = null) : ICommand
{
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;
    public void Execute(object? parameter) => execute();
    public void NotifyCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class RelayCommand<T>(Action<T> execute, Func<bool>? canExecute = null) : ICommand
{
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;
    public void Execute(object? parameter)
    {
        if (parameter is T value)
        {
            execute(value);
            return;
        }

        if (typeof(T) == typeof(int) && int.TryParse(parameter?.ToString(), out var integer))
        {
            execute((T)(object)integer);
        }
    }

    public void NotifyCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class AsyncCommandFailureEventArgs(Exception exception) : EventArgs
{
    public Exception Exception { get; } = exception;
}

public sealed class AsyncRelayCommand(Func<Task> execute, Func<bool>? canExecute = null, Action<Exception>? onError = null) : ICommand
{
    private bool _isRunning;
    public event EventHandler? CanExecuteChanged;
    public event EventHandler<AsyncCommandFailureEventArgs>? ExecutionFailed;

    public bool CanExecute(object? parameter) => !_isRunning && (canExecute?.Invoke() ?? true);

    public async void Execute(object? parameter)
    {
        try { await ExecuteAsync(); }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            try
            {
                onError?.Invoke(error);
                ExecutionFailed?.Invoke(this, new AsyncCommandFailureEventArgs(error));
            }
            catch (Exception reportingError)
            {
                Trace.TraceError("Async command error handler failed: {0}; original failure: {1}", reportingError, error);
            }
            if (onError is null && ExecutionFailed is null)
                Trace.TraceError("Async command execution failed: {0}", error);
        }
    }

    public async Task ExecuteAsync()
    {
        if (!CanExecute(null))
        {
            return;
        }

        _isRunning = true;
        NotifyCanExecuteChanged();
        try
        {
            await execute();
        }
        finally
        {
            _isRunning = false;
            NotifyCanExecuteChanged();
        }
    }

    public void NotifyCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
