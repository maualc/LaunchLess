using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;

namespace LaunchLess.Desktop.Services.Import;

public sealed record LibraryExchangeDocument(
    int SchemaVersion,
    string Format,
    DateTimeOffset ExportedAtUtc,
    bool UsesRelativePaths,
    IReadOnlyList<LibraryExchangeGameEntry> Games);

public sealed record LibraryExchangeGameEntry(
    string ImportKey,
    string Title,
    string Store,
    string ExternalId,
    string? LaunchTarget,
    string? InstallDirectory,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> Collections,
    string CompletionStatus,
    bool IsFavorite,
    bool IsHidden,
    string Notes,
    int? UserRating,
    long? PlaytimeSeconds,
    DateTimeOffset? LastPlayedAtUtc);

/// <summary>
/// Reads and writes LaunchLess's human-readable, portable JSON exchange format (launchless-exchange.v1.json).
/// </summary>
public static class LibraryExchangeService
{
    public const int CurrentSchemaVersion = 1;
    public const string FormatIdentifier = "launchless-exchange.v1";
    public const string SourceKind = "LaunchLessExchange";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static async Task<int> ExportAsync(
        LibraryStore store,
        string outputPath,
        bool relativePaths = false,
        string? baseDirectory = null,
        CancellationToken cancellationToken = default)
    {
        var games = await store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId, cancellationToken);
        var effectiveBase = relativePaths
            ? (string.IsNullOrWhiteSpace(baseDirectory) ? Path.GetDirectoryName(Path.GetFullPath(outputPath)) : Path.GetFullPath(baseDirectory))
            : null;

        var entries = new List<LibraryExchangeGameEntry>(games.Count);
        foreach (var game in games)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var note = await store.GetGameNoteAsync(game.Id, cancellationToken);
            var primaryCopy = game.Copies.FirstOrDefault(c => !c.IsRetired) ?? game.Copies.FirstOrDefault();
            var storeName = primaryCopy?.Store ?? "Equipo";
            var externalId = primaryCopy?.ExternalId ?? game.StableId ?? game.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var launchTarget = MaybeMakeRelative(primaryCopy?.LaunchTarget ?? game.ExecutablePath, effectiveBase);
            var installDir = MaybeMakeRelative(primaryCopy?.WorkingDirectory ?? game.WorkingDirectory, effectiveBase);
            var tags = game.Tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            entries.Add(new LibraryExchangeGameEntry(
                ImportKey: !string.IsNullOrWhiteSpace(game.StableId) ? game.StableId : $"{storeName}:{externalId}",
                Title: game.Title,
                Store: storeName,
                ExternalId: externalId,
                LaunchTarget: string.IsNullOrWhiteSpace(launchTarget) ? null : launchTarget,
                InstallDirectory: string.IsNullOrWhiteSpace(installDir) ? null : installDir,
                Tags: tags,
                Collections: game.Collections.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                CompletionStatus: GameCompletionStatus.Normalize(game.CompletionStatus),
                IsFavorite: game.IsFavorite,
                IsHidden: game.IsHidden,
                Notes: note.Content,
                UserRating: null,
                PlaytimeSeconds: game.PlaytimeSeconds > 0 ? game.PlaytimeSeconds : null,
                LastPlayedAtUtc: game.LastPlayedAtUtc));
        }

        var document = new LibraryExchangeDocument(
            CurrentSchemaVersion,
            FormatIdentifier,
            DateTimeOffset.UtcNow,
            relativePaths,
            entries);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        await using var stream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(stream, document, SerializerOptions, cancellationToken);
        return entries.Count;
    }

    public static async Task<ImportedLibraryPackage> ReadAsync(
        string inputPath,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(inputPath))
            throw new FileNotFoundException("No se encontró el archivo JSON de intercambio.", inputPath);

        var baseDir = Path.GetDirectoryName(Path.GetFullPath(inputPath));
        await using var stream = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var document = await JsonSerializer.DeserializeAsync<LibraryExchangeDocument>(stream, SerializerOptions, cancellationToken)
            ?? throw new InvalidDataException("El archivo JSON de intercambio está vacío o dañado.");

        if (document.SchemaVersion != CurrentSchemaVersion
            || !string.Equals(document.Format, FormatIdentifier, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Formato de intercambio no compatible (v{document.SchemaVersion} / {document.Format}).");

        var records = new List<ImportedGameRecord>(document.Games.Count);
        foreach (var item in document.Games)
        {
            if (string.IsNullOrWhiteSpace(item.Title)) continue;
            var launchTarget = ResolveMaybeRelative(item.LaunchTarget, baseDir, document.UsesRelativePaths);
            var installDir = ResolveMaybeRelative(item.InstallDirectory, baseDir, document.UsesRelativePaths);
            var store = string.IsNullOrWhiteSpace(item.Store) ? "Equipo" : item.Store.Trim();
            var externalId = !string.IsNullOrWhiteSpace(item.ExternalId) ? item.ExternalId.Trim() : item.ImportKey;

            records.Add(new ImportedGameRecord(
                SourceRecordId: string.IsNullOrWhiteSpace(item.ImportKey) ? $"{store}:{externalId}" : item.ImportKey.Trim(),
                Title: item.Title.Trim(),
                Store: store,
                ExternalId: externalId,
                LaunchTarget: launchTarget,
                InstallDirectory: installDir,
                CompletionStatus: GameCompletionStatus.Normalize(item.CompletionStatus),
                RawCompletionStatusName: item.CompletionStatus,
                Tags: item.Tags ?? [],
                Collections: item.Collections ?? [],
                IsFavorite: item.IsFavorite,
                IsHidden: item.IsHidden,
                Notes: item.Notes ?? string.Empty,
                UserRating: item.UserRating,
                PlaytimeSeconds: item.PlaytimeSeconds,
                LastPlayedAtUtc: item.LastPlayedAtUtc,
                LocalCoverPath: null,
                IsUnmappedPlugin: false,
                UnmappedPluginId: null,
                SkippedPluginFieldCount: 0));
        }

        return new ImportedLibraryPackage(
            SourceKind: SourceKind,
            SourceLabel: Path.GetFileName(inputPath),
            FormatVersion: FormatIdentifier,
            Games: records,
            Warnings: [],
            CustomCompletionStatuses: [],
            UnmappedPluginGamesCount: 0,
            SkippedPluginFieldsTotal: 0);
    }

    private static string? MaybeMakeRelative(string? path, string? baseDir)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(baseDir)) return path;
        if (path.Contains("://", StringComparison.Ordinal)) return path;
        try
        {
            if (!Path.IsPathRooted(path)) return path;
            return Path.GetRelativePath(baseDir, path);
        }
        catch { return path; }
    }

    private static string? ResolveMaybeRelative(string? path, string? baseDir, bool usesRelative)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        if (!usesRelative || string.IsNullOrWhiteSpace(baseDir) || path.Contains("://", StringComparison.Ordinal))
            return path;
        try
        {
            return Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(baseDir, path));
        }
        catch { return path; }
    }
}
