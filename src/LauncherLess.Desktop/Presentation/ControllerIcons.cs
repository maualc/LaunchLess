using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;

namespace LauncherLess.Desktop.Presentation;

public static class ControllerIcons
{
    private const string ProfilePath = "M16,6 A5,5 0 1 1 6,6 A5,5 0 1 1 16,6 M1,23 C1,12 21,12 21,23";
    private const string FavoritePath = "M12,21.35 L10.55,20.03 C5.4,15.36 2,12.28 2,8.5 C2,5.42 4.42,3 7.5,3 C9.24,3 10.91,3.81 12,5.08 C13.09,3.81 14.76,3 16.5,3 C19.58,3 22,5.42 22,8.5 C22,12.28 18.6,15.36 13.45,20.03 Z";
    private static readonly SolidColorBrush FavoriteBrushValue = new(Color.FromRgb(240, 68, 82));
    private static readonly SolidColorBrush WishlistBrushValue = new(Color.FromRgb(232, 196, 106));
    public static Geometry ProfileGeometry => Geometry.Parse(ProfilePath);
    public static Geometry FavoriteGeometry => Geometry.Parse(FavoritePath);
    public static Brush FavoriteBrush => FavoriteBrushValue;
    public static Brush WishlistBrush => WishlistBrushValue;
    public static Geometry SettingsGeometry => Geometry.Parse(GearPath());

    static ControllerIcons()
    {
        FavoriteBrushValue.Freeze();
        WishlistBrushValue.Freeze();
    }

    public static System.Windows.Shapes.Path CreateFaceButton(string name, double size = 20) => new()
    {
        Width = size, Height = size, Stretch = Stretch.Uniform,
        Stroke = Brushes.White, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round,
        StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        Data = Geometry.Parse(name switch
        {
            "Cross" => "M3,3 L21,21 M21,3 L3,21",
            "Circle" => "M12,2 A10,10 0 1 1 12,22 A10,10 0 1 1 12,2 Z",
            "Square" => "M5,5 H19 V19 H5 Z",
            "Triangle" => "M12,2 L22,20 H2 Z",
            _ => "M2,2 H22 V22 H2 Z"
        })
    };

    public static System.Windows.Shapes.Path Create(string name, double size = 24)
    {
        var isFavorite = name is "Favorito" or "Quitar favorito";
        var isWishlisted = name == "En deseados";
        return new()
        {
            Width = size, Height = size, Stretch = Stretch.Uniform,
            Stroke = isFavorite ? FavoriteBrushValue : isWishlisted ? WishlistBrushValue : Brushes.White,
            StrokeThickness = 1.7, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            Fill = name == "Quitar favorito" ? FavoriteBrushValue : isWishlisted ? WishlistBrushValue : null,
            Data = Geometry.Parse(name switch
            {
                "Inicio" => "M6,7 C3,7 2,10 1,17 C0,21 3,22 6,18 L8,16 H16 L18,18 C21,22 24,21 23,17 C22,10 21,7 18,7 Z M6,10 V16 M3,13 H9 M16,11 H16.1 M19,14 H19.1",
                "Biblioteca" => "M1,1 H8 V8 H1 Z M13,1 H20 V8 H13 Z M1,13 H8 V20 H1 Z M13,13 H20 V20 H13 Z",
                "Tiendas" => "M3,9 V23 H21 V9 M1,9 L4,1 H20 L23,9 Z M8,23 V14 H16 V23",
                "Ofertas" => "M2,3 H12 L22,13 L13,22 L2,11 Z M6,7 H6.1 M10,16 L16,10",
                "Descargas" => "M12,1 V15 M6,10 L12,16 L18,10 M3,19 H21 V23 H3 Z",
                "Capturas" => "M3,3 H21 V21 H3 Z M7,17 L11,12 L14,15 L17,10 L21,16 M8,8 H8.1",
                "Navegador" => "M12,1 A11,11 0 1 1 12,23 A11,11 0 1 1 12,1 Z M1,12 H23 M12,1 C6,7 6,17 12,23 M12,1 C18,7 18,17 12,23 M3,6 H21 M3,18 H21",
                "Conexiones" => "M5,3 A3,3 0 1 1 5,9 A3,3 0 1 1 5,3 Z M19,3 A3,3 0 1 1 19,9 A3,3 0 1 1 19,3 Z M12,15 A3,3 0 1 1 12,21 A3,3 0 1 1 12,15 Z M8,8 L10,15 M16,8 L14,15 M8,6 H16",
                "Logros" => "M7,2 H17 V9 C17,16 7,16 7,9 Z M7,4 H2 V7 C2,11 5,12 8,12 M17,4 H22 V7 C22,11 19,12 16,12 M12,14 V20 M7,22 H17 M9,20 H15",
                "Accesibilidad" => "M12,2 A2,2 0 1 1 12,6 A2,2 0 1 1 12,2 Z M3,9 H21 M12,7 V14 M8,22 L12,14 L16,22",
                "Palette" => "M12,2 C6,2 2,6 2,12 C2,18 6,22 12,22 C15,22 16,20 15,18 C14,16 15,14 17,14 H19 C21,14 22,13 22,11 C22,6 17,2 12,2 Z M7,8 H7.1 M12,6 H12.1 M17,8 H17.1 M6,13 H6.1",
                "Panels" => "M2,3 H22 V21 H2 Z M2,7 H22 M9,7 V21 M12,11 H19 M12,15 H19",
                "Film" => "M2,3 H22 V21 H2 Z M7,3 V21 M17,3 V21 M2,9 H7 M2,15 H7 M17,9 H22 M17,15 H22 M10,9 L15,12 L10,15 Z",
                "Music" => "M9,18 V5 L21,2 V15 M9,9 L21,6 M9,18 C9,21 3,23 3,19 C3,17 7,16 9,18 Z M21,15 C21,18 15,20 15,16 C15,14 19,13 21,15 Z",
                "Bell" => "M9,20 C9,23 15,23 15,20 M3,17 H21 C18,15 18,12 18,9 A6,6 0 0 0 6,9 C6,12 6,15 3,17 Z M12,2 V3",
                "Streaming" => "M3,17 A5,5 0 0 1 8,22 M3,11 A11,11 0 0 1 14,22 M3,5 A17,17 0 0 1 20,22 M3,22 H3.1",
                "Speedtest" => "M4,18 A10,10 0 1 1 20,18 M12,14 L17,9 M12,14 A1.5,1.5 0 1 1 12,17 A1.5,1.5 0 1 1 12,14",
                "Pause" => "M7,4 H10 V20 H7 Z M14,4 H17 V20 H14 Z",
                "Drive" => "M2,13 L5,5 H19 L22,13 V20 H2 Z M2,13 H22 M6,16 H6.1 M10,16 H10.1",
                "Folder" => "M2,5 H9 L11,8 H22 V20 H2 Z",
                "FolderPlus" => "M2,5 H9 L11,8 H22 V20 H2 Z M12,11 V17 M9,14 H15",
                "Checklist" => "M8,4 H4 V22 H20 V4 H16 M8,2 H16 V6 H8 Z M7,13 L10,16 L16,10",
                "Transfer" => "M7,21 V3 M3,7 L7,3 L11,7 M17,3 V21 M13,17 L17,21 L21,17",
                "Headphones" => "M3,14 V11 A9,9 0 0 1 21,11 V14 M3,13 H7 V21 H5 A2,2 0 0 1 3,19 Z M21,13 H17 V21 H19 A2,2 0 0 0 21,19 Z",
                "Playlist" => "M2,5 H19 M2,10 H16 M2,15 H12 M2,20 H12 M16,13 L22,17 L16,21 Z",
                "Equalizer" => "M3,9 V15 M7,5 V19 M12,2 V22 M17,6 V18 M21,9 V15",
                "TextSize" => "M2,18 L6,8 L10,18 M3.5,14 H8.5 M11,18 L16.5,4 L22,18 M13,13 H20",
                "Bold" => "M6,3 H13 A4,4 0 0 1 13,11 H6 M6,3 V21 H14 A5,5 0 0 0 14,11 H6",
                "Contrast" => "M12,2 A10,10 0 1 1 12,22 A10,10 0 1 1 12,2 Z M12,2 V22 M13,7 L17,3 M13,12 L20,5 M13,17 L22,8 M15,21 L22,14",
                "Focus" => "M8,3 H3 V8 M16,3 H21 V8 M21,16 V21 H16 M8,21 H3 V16 M12,8 A4,4 0 1 1 12,16 A4,4 0 1 1 12,8 Z",
                "ColorFocus" => "M8,3 H3 V8 M16,3 H21 V8 M21,16 V21 H16 M8,21 H3 V16 M12,7 C10,10 8,12 8,14 A4,4 0 0 0 16,14 C16,12 14,10 12,7 Z",
                "ZoomIn" => "M9,2 A7,7 0 1 1 9,16 A7,7 0 1 1 9,2 Z M14,14 L22,22 M9,5 V13 M5,9 H13",
                "Save" => "M3,3 H18 L21,6 V21 H3 Z M7,3 V9 H16 V3 M7,21 V14 H17 V21",
                "Waves" => "M2,6 C6,2 8,10 12,6 S18,2 22,6 M2,12 C6,8 8,16 12,12 S18,8 22,12 M2,18 C6,14 8,22 12,18 S18,14 22,18",
                "Brightness" => "M12,7 A5,5 0 1 1 12,17 A5,5 0 1 1 12,7 Z M12,1 V4 M12,20 V23 M1,12 H4 M20,12 H23 M4,4 L6,6 M18,18 L20,20 M4,20 L6,18 M18,6 L20,4",
                "Sparkles" => "M10,2 L12,8 L18,10 L12,12 L10,18 L8,12 L2,10 L8,8 Z M19,14 V22 M15,18 H23",
                "Link" => "M10,8 L13,5 A4,4 0 0 1 19,11 L16,14 M8,10 L5,13 A4,4 0 0 0 11,19 L14,16 M9,15 L15,9",
                "Layers" => "M2,8 L12,3 L22,8 L12,13 Z M2,12 L12,17 L22,12 M2,16 L12,21 L22,16",
                "Droplet" => "M12,2 C9,7 5,11 5,15 A7,7 0 0 0 19,15 C19,11 15,7 12,2 Z M8,15 C8,17 9,18 11,19",
                "Shapes" => "M2,3 H9 V10 H2 Z M17,3 A4,4 0 1 1 17,11 A4,4 0 1 1 17,3 Z M7,13 L12,22 H2 Z M15,18 H22",
                "Motion" => "M2,6 H13 M2,12 H9 M2,18 H13 M14,6 L22,12 L14,18 Z",
                "Enter" => "M14,3 H21 V21 H14 M3,12 H16 M11,7 L16,12 L11,17",
                "Sort" => "M3,21 V3 M1,5 L3,3 L5,5 M8,5 H22 M8,12 H18 M8,19 H14",
                "Repeat" => "M3,10 V8 A3,3 0 0 1 6,5 H20 M17,2 L20,5 L17,8 M21,14 V16 A3,3 0 0 1 18,19 H4 M7,16 L4,19 L7,22",
                "Warning" => "M12,3 L22,21 H2 Z M12,9 V14 M12,17 H12.1",
                "Pantalla" => "M2,3 H22 V17 H2 Z M8,21 H16 M12,17 V21",
                "Desktop" => "M2,3 H22 V17 H2 Z M8,21 H16 M12,17 V21",
                "Power" => "M12,2 V12 M6,5 A9,9 0 1 0 18,5",
                "Sound" => "M3,9 H7 L12,5 V19 L7,15 H3 Z M16,9 C18,10 18,14 16,15 M18,6 C22,9 22,15 18,18",
                "Switch Profile" => "M3,7 H21 M17,3 L21,7 L17,11 M21,17 H3 M7,13 L3,17 L7,21",
                "Shutdown" => "M12,2 V12 M6,5 A9,9 0 1 0 18,5",
                "Sleep" => "M18,3 A9,9 0 1 0 21,18 A8,8 0 0 1 18,3 Z",
                "Restart" => "M22,6 V1 M22,6 H17 M21,6 A10,10 0 1 0 22,12",
                "Exit" => "M10,3 H3 V21 H10 M13,8 L18,12 L13,16 M8,12 H18",
                "Add profile" => "M12,2 V22 M2,12 H22",
                "Mando" => "M5,7 H19 C22,7 23,10 23,14 C23,19 20,20 17,16 H7 C4,20 1,19 1,14 C1,10 2,7 5,7 Z M7,10 V14 M5,12 H9 M16,11 H16.1 M19,14 H19.1",
                "Borrar" => "M8,4 H23 V20 H8 L1,12 Z M12,8 L19,16 M19,8 L12,16",
                "Espacio" => "M2,8 V16 H22 V8",
                "Aceptar" => "M22,3 V13 H3 M9,7 L3,13 L9,19",
                "Mayús" => "M12,2 L23,13 H17 V22 H7 V13 H1 Z",
                "Tabulación" => "M2,12 H20 M14,6 L20,12 L14,18 M23,4 V20",
                "Limpiar" => "M3,5 H21 M9,5 V2 H15 V5 M6,5 L7,22 H17 L18,5 M10,9 V18 M14,9 V18",
                "Volver" => "M5,5 L19,19 M19,5 L5,19",
                "Recientes" => "M12,2 A10,10 0 1 1 12,22 A10,10 0 1 1 12,2 Z M12,6 V12 L16,15",
                "Actividad" => "M3,3 H21 V21 H3 Z M7,16 L10,11 L13,14 L17,8",
                "Sorpresa" => "M2,6 H6 C11,6 12,18 17,18 H21 M18,15 L21,18 L18,21 M2,18 H6 C8,18 9,16 10,14 M14,10 C15,8 16,6 17,6 H21 M18,3 L21,6 L18,9",
                "Noticias" => "M3,4 H17 V20 H3 Z M17,8 H21 V19 C21,19.6 20.6,20 20,20 H17 M6,8 H14 M6,12 H14 M6,16 H11",
                "Amigos" => "M9,11 A4,4 0 1 1 9,3 A4,4 0 1 1 9,11 Z M1,21 C1,16 4.5,13.5 9,13.5 C13.5,13.5 17,16 17,21 M16,3.3 A4,4 0 0 1 16,10.7 M19,13.8 C21.5,14.8 23,17.3 23,21",
                "Perfil" => ProfilePath,
                "Ajustes" => GearPath(),
                "Buscar" => "M16,9 A7,7 0 1 1 2,9 A7,7 0 1 1 16,9 M14,14 L22,22",
                "Nueva pestaña" => "M12,1 V23 M1,12 H23",
                "Seguir" => "M12,4 V20 M4,12 H20",
                "Siguiendo" => "M4,13 L10,19 L20,6",
                "Deseados" or "En deseados" => "M12,2 L15.1,8.3 L22,9.3 L17,14.2 L18.2,21 L12,17.8 L5.8,21 L7,14.2 L2,9.3 L8.9,8.3 Z",
                "Navegador externo" => "M10,4 H4 V20 H20 V14 M14,4 H20 V10 M20,4 L11,13",
                "Cerrar pestaña" => "M4,4 L20,20 M20,4 L4,20",
                "Página anterior" => "M15,3 L6,12 L15,21 M6,12 H23",
                "Página siguiente" => "M9,3 L18,12 L9,21 M1,12 H18",
                "Filtros" => "M1,4 H23 M1,12 H23 M1,20 H23 M7,1 V7 M17,9 V15 M9,17 V23",
                "Actualizar" => "M22,8 A10,10 0 1 0 21,18 M17,8 H23 V2",
                "Menú" => "M2,5 H22 M2,12 H22 M2,19 H22",
                "Jugar" => "M3,1 L21,12 L3,23 Z",
                "Editar" => "M3,17.5 L3,21 H6.5 L20,7.5 L16.5,4 Z M14.8,5.7 L18.3,9.2",
                "Ocultar" => "M2,12 C4,8 8,5 12,5 C16,5 20,8 22,12 C20,16 16,19 12,19 C8,19 4,16 2,12 Z M12,9 A3,3 0 1 1 12,15 A3,3 0 1 1 12,9 M3,3 L21,21",
                "Mostrar" => "M2,12 C4,8 8,5 12,5 C16,5 20,8 22,12 C20,16 16,19 12,19 C8,19 4,16 2,12 Z M12,9 A3,3 0 1 1 12,15 A3,3 0 1 1 12,9",
                "Favorito" or "Quitar favorito" => FavoritePath,
                "Muted" => "M3,9 H7 L12,5 V19 L7,15 H3 Z M16,9 L21,15 M21,9 L16,15",
                "Unmuted" => "M3,9 H7 L12,5 V19 L7,15 H3 Z M16,9 C18,10 18,14 16,15 M18,6 C22,9 22,15 18,18",
                "Informacion" => "M12,2 A10,10 0 1 1 12,22 A10,10 0 1 1 12,2 Z M12,11 V17 M12,7 H12.1",
                "Temporizador" => "M9,2 H15 M12,2 V5 M12,5 A8,8 0 1 1 12,21 A8,8 0 1 1 12,5 Z M12,9 V13 L15,15",
                "SteamChat" => "M4,4 H20 A2,2 0 0 1 22,6 V15 A2,2 0 0 1 20,17 H10 L5,21 V17 H4 A2,2 0 0 1 2,15 V6 A2,2 0 0 1 4,4 Z M7,9 H17 M7,13 H13",
                "MinimizarVentanas" => "M12,5 V19 M6,13 L12,19 L18,13",
                "RestaurarVentanas" => "M12,19 V5 M6,11 L12,5 L18,11",
                _ => "M1,1 H23 V23 H1 Z"
            })
        };
    }

    private static string GearPath()
    {
        var points = Enumerable.Range(0, 32).Select(index =>
        {
            var angle = index * Math.PI / 16;
            var radius = index % 4 is 1 or 2 ? 11d : 8.5d;
            return FormattableString.Invariant($"{12 + Math.Cos(angle) * radius:0.###},{12 + Math.Sin(angle) * radius:0.###}");
        });
        return "M" + string.Join(" L", points) + " Z M16,12 A4,4 0 1 1 8,12 A4,4 0 1 1 16,12";
    }
}
