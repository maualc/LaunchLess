using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Downloads;
using System.Globalization;
using System.Windows;

namespace LauncherLess.Desktop;

public partial class DownloadScheduleWindow : Window
{
    public DateTimeOffset ScheduledForUtc { get; private set; }

    public DownloadScheduleWindow(string jobTitle, DateTimeOffset? initialScheduledForUtc = null)
    {
        InitializeComponent();
        Title = LocalizationService.Translate("Schedule download");
        var suggested = initialScheduledForUtc?.ToLocalTime().LocalDateTime ?? DateTime.Now.AddHours(1);
        DateInput.SelectedDate = suggested.Date;
        TimeInput.Text = suggested.ToString("HH:mm", CultureInfo.InvariantCulture);
        ScheduleGameTitle.Text = jobTitle;
        UpdatePreview();
    }

    private void Input_Changed(object sender, RoutedEventArgs e) => UpdatePreview();

    private void UpdatePreview()
    {
        if (DateInput is null || TimeInput is null || PreviewText is null || ConfirmButton is null) return;
        try
        {
            var local = ReadLocalDateTime();
            if (!DownloadScheduleTime.TryConvertLocal(local, TimeZoneInfo.Local, DateTimeOffset.Now, out var localUtc, out var error))
                throw new InvalidOperationException(error);
            var localOffset = localUtc.ToLocalTime();
            PreviewText.Text = LocalizationService.Format("The download will be added to the queue for {0}.",
                localOffset.ToString("f", CultureInfo.CurrentCulture));
            ValidationText.Visibility = Visibility.Collapsed;
            ConfirmButton.IsEnabled = true;
        }
        catch (InvalidOperationException error)
        {
            ValidationText.Text = LocalizationService.Translate(error.Message);
            ValidationText.Visibility = Visibility.Visible;
            ConfirmButton.IsEnabled = false;
        }
    }

    private DateTime ReadLocalDateTime()
    {
        if (DateInput.SelectedDate is not DateTime selectedDate)
            throw new InvalidOperationException("Choose a date for this download.");
        if (!TimeOnly.TryParseExact(TimeInput.Text?.Trim(), "HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time))
            throw new InvalidOperationException("Enter a time in 24-hour HH:mm format.");

        var local = DateTime.SpecifyKind(selectedDate.Date.Add(time.ToTimeSpan()), DateTimeKind.Unspecified);
        if (!DownloadScheduleTime.TryConvertLocal(local, TimeZoneInfo.Local, DateTimeOffset.Now, out _, out var error))
            throw new InvalidOperationException(error);
        return local;
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var local = ReadLocalDateTime();
            if (!DownloadScheduleTime.TryConvertLocal(local, TimeZoneInfo.Local, DateTimeOffset.Now, out var utc, out var error))
                throw new InvalidOperationException(error);
            ScheduledForUtc = utc;
            DialogResult = true;
        }
        catch (InvalidOperationException error)
        {
            ValidationText.Text = LocalizationService.Translate(error.Message);
            ValidationText.Visibility = Visibility.Visible;
            ConfirmButton.IsEnabled = false;
        }
    }
}
