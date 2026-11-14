using LauncherLess.Desktop.Presentation;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal static partial class Program
{
    private static BitmapSource GreyPicture(int width, int height, Func<int, int, byte> shade)
    {
        var pixels = new byte[width * height];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++) pixels[y * width + x] = shade(x, y);
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Gray8, null, pixels, width);
        bitmap.Freeze();
        return bitmap;
    }

    // blocks of black and white: plenty of edges, like lettering or a face
    private static byte Detailed(int x, int y) => (byte)(((x / 4 + y / 4) % 2) * 255);

    private static void RunCoverSquareCropChecks()
    {
        Check(CoverSquareCrop.Choose(GreyPicture(100, 200, (_, _) => 90)) == new Int32Rect(0, 50, 100, 100),
            "Una portada alta sin detalle destacado se recorta por el centro");
        Check(CoverSquareCrop.Choose(GreyPicture(100, 200, (x, y) => y >= 140 ? Detailed(x, y) : (byte)90)) == new Int32Rect(0, 100, 100, 100),
            "Una portada alta con el título abajo muestra la parte de abajo");
        Check(CoverSquareCrop.Choose(GreyPicture(100, 200, (x, y) => y < 60 ? Detailed(x, y) : (byte)90)) == new Int32Rect(0, 0, 100, 100),
            "Una portada alta con el título arriba muestra la parte de arriba");
        Check(CoverSquareCrop.Choose(GreyPicture(200, 100, (x, y) => x >= 140 ? Detailed(x, y) : (byte)90)) == new Int32Rect(100, 0, 100, 100),
            "Una portada ancha con el detalle a la derecha muestra la parte de la derecha");
        Check(CoverSquareCrop.Choose(GreyPicture(100, 104, Detailed)) is null && CoverSquareCrop.Choose(GreyPicture(4, 4, Detailed)) is null,
            "Una portada casi cuadrada o demasiado pequeña no se recorta");
    }
}
