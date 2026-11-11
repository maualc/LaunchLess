using LauncherLess.Desktop.Infrastructure;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace LauncherLess.Desktop.Services.Media;

public sealed class PersonalMediaThumbnailService
{
    private readonly LibraryStore _store;
    private readonly Lazy<Task<MediaFileStore>> _imageStore;

    public PersonalMediaThumbnailService(LibraryStore store)
    {
        _store = store;
        _imageStore = new Lazy<Task<MediaFileStore>>(() => MediaStorageSettings.CreateStoreAsync(_store));
    }

    public async Task<BitmapSource?> GetThumbnailAsync(MediaAsset asset, int maximumDimension = 180, CancellationToken ct = default)
    {
        if (asset.Availability != MediaAvailability.LocalReady || string.IsNullOrWhiteSpace(asset.LocalPath) || !File.Exists(asset.LocalPath)) return null;
        if (asset.Kind == GameMediaKind.PersonalScreenshot)
        {
            try
            {
                var storage = await _imageStore.Value;
                var thumbnailPath = await storage.GetThumbnailAsync(asset, maximumDimension, ct);
                return await Task.Run(() => LoadBitmap(thumbnailPath), ct);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
            { return null; }
        }
        if (asset.Kind == GameMediaKind.PersonalClip)
            return await Task.Run(() => GetShellThumbnail(asset.LocalPath, maximumDimension), ct);
        return null;
    }

    private static BitmapSource LoadBitmap(string path)
    {
        using var stream = File.OpenRead(path);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames.FirstOrDefault() ?? throw new InvalidDataException("La miniatura está vacía.");
        frame.Freeze();
        return frame;
    }

    private static BitmapSource? GetShellThumbnail(string path, int maximumDimension)
    {
        if (!OperatingSystem.IsWindows()) return null;
        IShellItemImageFactory? factory = null;
        IntPtr bitmap = IntPtr.Zero;
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            var result = SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out factory);
            if (result < 0 || factory is null) return null;
            var size = new SizeI(maximumDimension, maximumDimension);
            if (factory.GetImage(size, 0x00, out bitmap) < 0 || bitmap == IntPtr.Zero) return null;
            var source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty,
                BitmapSizeOptions.FromWidthAndHeight(maximumDimension, maximumDimension));
            source.Freeze();
            return source;
        }
        catch (Exception error) when (error is COMException or IOException or UnauthorizedAccessException or InvalidOperationException)
        { return null; }
        finally
        {
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (factory is not null) Marshal.ReleaseComObject(factory);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct SizeI(int width, int height)
    {
        public readonly int Width = width;
        public readonly int Height = height;
    }

    [ComImport, Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SizeI size, uint flags, out IntPtr bitmap);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr bindingContext, ref Guid interfaceId,
        out IShellItemImageFactory? shellItem);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);
}
