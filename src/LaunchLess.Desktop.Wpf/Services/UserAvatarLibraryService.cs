using System.IO;
using System.Windows.Media.Imaging;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Presentation;

namespace LaunchLess.Desktop.Services;

/// <summary>WPF wrapper around the cross-platform <see cref="UserAvatarLibraryCore"/>.</summary>
internal static class UserAvatarLibraryService
{
    public const string SourceHashPreferenceKey = UserAvatarLibraryCore.SourceHashPreferenceKey;

    public static string LibraryDirectory(string appDataRoot) => UserAvatarLibraryCore.LibraryDirectory(appDataRoot);

    public static IReadOnlyList<UserAvatarEntry> List(string appDataRoot) => UserAvatarLibraryCore.List(appDataRoot);

    public static async Task<UserAvatarEntry> AddFileAsync(string appDataRoot, string sourceFilePath, string? originalName = null, CancellationToken cancellationToken = default)
    {
        var bytes = await File.ReadAllBytesAsync(sourceFilePath, cancellationToken).ConfigureAwait(false);
        var isAnimated = AnimatedGifDecoder.HasGifHeader(bytes) && AnimatedGifDecoder.Decode(sourceFilePath, 128) is { Count: > 1 };
        return await UserAvatarLibraryCore.AddFileAsync(appDataRoot, sourceFilePath, originalName, isAnimated, cancellationToken).ConfigureAwait(false);
    }

    public static Task<UserAvatarEntry> AddStillBitmapAsync(string appDataRoot, BitmapSource bitmap, string originalName, CancellationToken cancellationToken = default)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return UserAvatarLibraryCore.AddBytesAsync(appDataRoot, stream.ToArray(), ".png", originalName, isAnimated: false, cancellationToken);
    }

    public static Task<UserAvatarEntry> AddBytesAsync(string appDataRoot, byte[] bytes, string extension, string originalName, bool isAnimated, CancellationToken cancellationToken = default) =>
        UserAvatarLibraryCore.AddBytesAsync(appDataRoot, bytes, extension, originalName, isAnimated, cancellationToken);

    public static Task<string?> FindUsingProfileNameAsync(LibraryStore store, string hash, CancellationToken cancellationToken = default) =>
        UserAvatarLibraryCore.FindUsingProfileNameAsync(store, hash, cancellationToken);

    public static Task<(bool Deleted, string? BlockingProfileName)> TryDeleteAsync(LibraryStore store, string hash, CancellationToken cancellationToken = default) =>
        UserAvatarLibraryCore.TryDeleteAsync(store, hash, cancellationToken);

    public static string ComputeSha256(ReadOnlySpan<byte> bytes) => UserAvatarLibraryCore.ComputeSha256(bytes);
}
