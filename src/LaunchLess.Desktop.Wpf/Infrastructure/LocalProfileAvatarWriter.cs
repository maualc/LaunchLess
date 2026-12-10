using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LaunchLess.Desktop.Presentation;

namespace LaunchLess.Desktop.Infrastructure;

/// <summary>Saves a profile's name with a new picture: a square 256 px PNG, or the original GIF so it keeps moving.</summary>
internal static class LocalProfileAvatarWriter
{
    public static async Task SaveStillAsync(LibraryStore store, LocalProfileInfo profile, string name, BitmapSource image)
    {
        var side = Math.Min(image.PixelWidth, image.PixelHeight);
        var cropped = new CroppedBitmap(image, new Int32Rect((image.PixelWidth - side) / 2, (image.PixelHeight - side) / 2, side, side));
        var normalized = new TransformedBitmap(cropped, new ScaleTransform(256d / side, 256d / side));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(normalized));
        await ReplaceAsync(store, profile, name, LocalProfileAvatarStorage.RelativePathFor(profile.Id), temporary =>
        {
            using var output = File.Create(temporary);
            encoder.Save(output);
        }, crop: null);
    }

    public static Task SaveAnimatedAsync(LibraryStore store, LocalProfileInfo profile, string name, string gifFile, AvatarCropMetadata? crop = null) =>
        ReplaceAsync(store, profile, name, LocalProfileAvatarStorage.AnimatedRelativePathFor(profile.Id),
            temporary => File.Copy(gifFile, temporary, overwrite: true), crop);

    private static async Task ReplaceAsync(LibraryStore store, LocalProfileInfo profile, string name, string relative, Action<string> write, AvatarCropMetadata? crop)
    {
        var target = LocalProfileAvatarStorage.GetFullPath(store.AppDataRoot, profile with { AvatarPath = relative }, createPath: true);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var previous = File.Exists(target) ? await File.ReadAllBytesAsync(target) : null;
        try
        {
            write(temporary);
            File.Move(temporary, target, overwrite: true);
            AvatarCropMetadata.SaveSidecar(target, crop);
            await store.UpdateLocalProfileIdentityAsync(profile.Id, name, relative);
            LocalProfileAvatarStorage.DeleteOtherFormat(store.AppDataRoot, profile, relative);
            var otherRelative = relative.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)
                ? LocalProfileAvatarStorage.RelativePathFor(profile.Id)
                : LocalProfileAvatarStorage.AnimatedRelativePathFor(profile.Id);
            try { AvatarCropMetadata.DeleteSidecar(LocalProfileAvatarStorage.GetFullPath(store.AppDataRoot, profile with { AvatarPath = otherRelative })); }
            catch (InvalidOperationException) { }
        }
        catch
        {
            if (previous is not null) await File.WriteAllBytesAsync(target, previous);
            else if (File.Exists(target)) File.Delete(target);
            throw;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
