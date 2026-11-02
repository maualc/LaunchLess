namespace LauncherLess.Desktop.Services;

public sealed class ProviderConnectionRequiredException(string message) : InvalidOperationException(message) { }
