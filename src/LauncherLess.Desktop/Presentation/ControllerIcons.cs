using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;

namespace LauncherLess.Desktop.Presentation;

public static class ControllerIcons
{
    public static System.Windows.Shapes.Path Create(string name, double size = 24) => new()
    {
        Width = size, Height = size, Stretch = Stretch.Uniform,
        Stroke = Brushes.White, StrokeThickness = 1.7, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        Data = Geometry.Parse(name switch
        {
            "Inicio" => "M6,7 C3,7 2,10 1,17 C0,21 3,22 6,18 L8,16 H16 L18,18 C21,22 24,21 23,17 C22,10 21,7 18,7 Z M6,10 V16 M3,13 H9 M16,11 H16.1 M19,14 H19.1",
            "Biblioteca" => "M1,1 H8 V8 H1 Z M13,1 H20 V8 H13 Z M1,13 H8 V20 H1 Z M13,13 H20 V20 H13 Z",
            "Ofertas" => "M3,3 H21 V21 H3 Z M7,8 H17 M7,12 H17 M7,16 H13 M16,2 V6",
            "Perfil" => "M16,6 A5,5 0 1 1 6,6 A5,5 0 1 1 16,6 M1,23 C1,12 21,12 21,23",
            "Ajustes" => "M9,1 H15 L16,5 L20,7 L24,7 L26,12 L23,15 L23,19 L25,22 L21,26 L17,24 L13,25 L10,28 L5,26 L5,22 L2,19 L0,16 L2,11 L6,10 L8,6 Z M18,14 A5,5 0 1 1 8,14 A5,5 0 1 1 18,14",
            "Buscar" => "M16,9 A7,7 0 1 1 2,9 A7,7 0 1 1 16,9 M14,14 L22,22",
            "Filtros" => "M1,4 H23 M1,12 H23 M1,20 H23 M7,1 V7 M17,9 V15 M9,17 V23",
            "Actualizar" => "M22,8 A10,10 0 1 0 21,18 M17,8 H23 V2",
            "Menú" => "M3,11 A1,1 0 1 1 3,13 A1,1 0 1 1 3,11 M12,11 A1,1 0 1 1 12,13 A1,1 0 1 1 12,11 M21,11 A1,1 0 1 1 21,13 A1,1 0 1 1 21,11",
            "Jugar" => "M3,1 L21,12 L3,23 Z",
            _ => "M1,1 H23 V23 H1 Z"
        })
    };
}
