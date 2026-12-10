namespace LaunchLess.Desktop.Services.Downloads;

public sealed record DownloadTelemetrySample(DateTimeOffset TimestampUtc, double? DownloadMiBPerSecond,
    double? ReadMiBPerSecond, double? WriteMiBPerSecond);
