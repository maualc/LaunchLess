using LaunchLess.Desktop.Models;

namespace LaunchLess.Desktop.Services.Metadata;

public sealed record PreparedMetadataImage(MetadataImageRole Role, string LocalPath,
    MetadataFieldSource Source, string? ProviderUrl, bool IsManual);
