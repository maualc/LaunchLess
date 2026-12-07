using System.Text;
using System.Text.Json;

namespace LaunchLess.Desktop.Presentation;

/// <summary>
/// Normalized crop viewbox (<c>[0..1]</c> relative to the source image dimensions) persisted beside an animated GIF avatar
/// so the original GIF stays intact without lossy re-encoding and the crop is applied at draw time.
/// Shared across Windows (WPF) and Linux (Avalonia).
/// </summary>
public sealed record AvatarCropMetadata(double X, double Y, double Width, double Height)
{
    public static AvatarCropMetadata Identity { get; } = new(0, 0, 1, 1);

    public bool IsIdentity =>
        X <= 0.002 && Y <= 0.002 && Width >= 0.998 && Height >= 0.998;

    public (double X, double Y, double Width, double Height) ToClampedBounds()
    {
        var x = Math.Clamp(X, 0, 0.98);
        var y = Math.Clamp(Y, 0, 0.98);
        var w = Math.Clamp(Width, 0.02, 1.0 - x);
        var h = Math.Clamp(Height, 0.02, 1.0 - y);
        return (x, y, w, h);
    }

    public static AvatarCropMetadata FromCropBounds(double rectX, double rectY, double rectWidth, double rectHeight, double viewportSize)
    {
        if (rectWidth <= 0 || rectHeight <= 0 || viewportSize <= 0)
            return Identity;

        var x = Math.Clamp(-rectX / rectWidth, 0, 0.98);
        var y = Math.Clamp(-rectY / rectHeight, 0, 0.98);
        var w = Math.Clamp(viewportSize / rectWidth, 0.02, 1.0 - x);
        var h = Math.Clamp(viewportSize / rectHeight, 0.02, 1.0 - y);
        return new AvatarCropMetadata(x, y, w, h);
    }

    public static string SidecarPathFor(string avatarPath) => avatarPath + ".crop.json";

    public static AvatarCropMetadata? LoadSidecar(string? avatarPath)
    {
        if (string.IsNullOrWhiteSpace(avatarPath)) return null;
        try
        {
            var sidecar = SidecarPathFor(avatarPath);
            if (!File.Exists(sidecar)) return null;
            var loaded = JsonSerializer.Deserialize<AvatarCropMetadata>(File.ReadAllText(sidecar, Encoding.UTF8));
            if (loaded is null || !double.IsFinite(loaded.X) || !double.IsFinite(loaded.Y)
                || !double.IsFinite(loaded.Width) || !double.IsFinite(loaded.Height)
                || loaded.Width <= 0 || loaded.Height <= 0)
                return null;
            return loaded.IsIdentity ? null : loaded;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static void SaveSidecar(string avatarPath, AvatarCropMetadata? crop)
    {
        var sidecar = SidecarPathFor(avatarPath);
        try
        {
            if (crop is null || crop.IsIdentity)
            {
                if (File.Exists(sidecar)) File.Delete(sidecar);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(sidecar)!);
            var tmp = sidecar + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(crop), Encoding.UTF8);
            File.Move(tmp, sidecar, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public static void DeleteSidecar(string? avatarPath)
    {
        if (string.IsNullOrWhiteSpace(avatarPath)) return;
        try
        {
            var sidecar = SidecarPathFor(avatarPath);
            if (File.Exists(sidecar)) File.Delete(sidecar);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
