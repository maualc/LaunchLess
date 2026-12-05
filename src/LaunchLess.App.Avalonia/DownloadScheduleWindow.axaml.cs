using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed partial class DownloadScheduleWindow : Window
{
    private readonly DatePicker _date;
    private readonly TimePicker _time;
    private readonly Control[] _focus;

    public DownloadScheduleWindow(DateTimeOffset initial)
    {
        AvaloniaXamlLoader.Load(this);
        _date = this.FindControl<DatePicker>("DateBox")!;
        _time = this.FindControl<TimePicker>("TimeBox")!;
        _date.SelectedDate = initial.ToLocalTime();
        _time.SelectedTime = initial.ToLocalTime().TimeOfDay;
        _focus = [_date, _time, this.FindControl<Button>("SaveButton")!, this.FindControl<Button>("CloseButton")!];
        Opened += (_, _) => _focus[2].Focus();
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        var index = Array.FindIndex(_focus, control => control.IsKeyboardFocusWithin);
        switch (action)
        {
            case GamepadNavigationAction.Back: Close(); break;
            case GamepadNavigationAction.Up or GamepadNavigationAction.Down:
                _focus[Math.Clamp(index + (action == GamepadNavigationAction.Up ? -1 : 1), 0, _focus.Length - 1)].Focus();
                break;
            case GamepadNavigationAction.Left or GamepadNavigationAction.Right when index is 0 or 1:
                var change = action == GamepadNavigationAction.Left ? -1 : 1;
                if (index == 0) _date.SelectedDate = _date.SelectedDate?.AddDays(change);
                else AdjustTime(change);
                break;
            case GamepadNavigationAction.Play when index == 2: SaveClicked(null, new()); break;
            case GamepadNavigationAction.Play when index == 3: Close(); break;
        }
    }

    private void AdjustTime(int direction)
    {
        if (_time.SelectedTime is not { } current) return;
        var next = current.Add(TimeSpan.FromMinutes(15 * direction));
        if (next < TimeSpan.Zero) next += TimeSpan.FromDays(1);
        if (next >= TimeSpan.FromDays(1)) next -= TimeSpan.FromDays(1);
        _time.SelectedTime = next;
    }

    private void SaveClicked(object? sender, RoutedEventArgs e)
    {
        if (_date.SelectedDate is { } date && _time.SelectedTime is { } time)
        {
            var local = DateTime.SpecifyKind(date.Date + time, DateTimeKind.Unspecified);
            if (!TimeZoneInfo.Local.IsInvalidTime(local))
            {
                var requested = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
                if (requested > DateTimeOffset.Now)
                {
                    Close(requested.ToUniversalTime());
                    return;
                }
            }
        }
        this.FindControl<TextBlock>("StatusText")!.Text = "Choose a future date and local time.";
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
}
