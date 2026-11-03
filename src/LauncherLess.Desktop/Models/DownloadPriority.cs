namespace LauncherLess.Desktop.Models;

public enum DownloadPriority { Low = 0, Normal = 1, High = 2 }

public sealed record DownloadPriorityOption(DownloadPriority Value, string Label);
