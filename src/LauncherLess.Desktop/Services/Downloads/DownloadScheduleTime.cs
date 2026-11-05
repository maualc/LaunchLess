namespace LauncherLess.Desktop.Services.Downloads;

public static class DownloadScheduleTime
{
    public static bool TryConvertLocal(DateTime localDateTime, TimeZoneInfo timeZone, DateTimeOffset now,
        out DateTimeOffset scheduledForUtc, out string error)
    {
        scheduledForUtc = default;
        error = "";
        var local = DateTime.SpecifyKind(localDateTime, DateTimeKind.Unspecified);
        if (timeZone.IsInvalidTime(local))
        {
            error = "This local time does not exist because the clocks move forward. Choose another time.";
            return false;
        }
        if (timeZone.IsAmbiguousTime(local))
        {
            error = "This local time occurs twice because the clocks move back. Choose another time.";
            return false;
        }

        var offset = new DateTimeOffset(local, timeZone.GetUtcOffset(local));
        if (offset <= now)
        {
            error = "Choose a time in the future.";
            return false;
        }
        scheduledForUtc = offset.ToUniversalTime();
        return true;
    }
}
