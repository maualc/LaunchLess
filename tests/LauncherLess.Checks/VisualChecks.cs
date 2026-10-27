using LauncherLess.Desktop;
using LauncherLess.Desktop.ViewModels;
using System.IO;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

internal static partial class Program
{
    private static int RenderEpicUi()
    {
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        var xaml=File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
        var start=xaml.IndexOf("<Application.Resources>")+"<Application.Resources>".Length;
        app.Resources=(ResourceDictionary)XamlReader.Parse("<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\">"+xaml[start..xaml.IndexOf("</Application.Resources>")]+"</ResourceDictionary>");
        app.Startup+=async(_,_)=>
        {
            try
            {
                var window=new MainWindow(Path.GetFullPath("artifacts/epic-ui/library.db")){ShowActivated=false,ShowInTaskbar=false,Left=-10000,Top=-10000};
                var ready=new TaskCompletionSource();
                window.Loaded+=async(_,_)=>{await Task.Delay(800);ready.TrySetResult();};
                window.Show();await ready.Task;
                var vm=(MainViewModel)window.DataContext;
                if(vm.Games.Count<400 || !vm.IsEpicConnected)throw new Exception("La vista no cargó la copia Epic completa");
                async Task Capture(string name,int width,int height,bool revealEpic=false)
                {
                    window.Width=width;window.Height=height;
                    await window.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);window.UpdateLayout();
                    if(revealEpic){((FrameworkElement)window.FindName("EpicConnectionCard")).BringIntoView();await window.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);}
                    var root=(FrameworkElement)window.Content;
                    var image=new RenderTargetBitmap((int)root.ActualWidth,(int)root.ActualHeight,96,96,PixelFormats.Pbgra32);image.Render(root);
                    var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(image));using var output=File.Create("artifacts/epic-ui/"+name+".png");encoder.Save(output);
                }
                vm.SelectedPageIndex=3;
                await Capture("connections-wide",1440,900,true);
                await Capture("connections-compact",1080,700,true);
                vm.ThemePreference="Claro";
                await Capture("connections-light",1080,700,true);
                vm.ThemePreference="Oscuro";
                vm.ShowLibraryHomeCommand.Execute(null);
                await Capture("library-wide",1440,900);
                var game=vm.Games.First(g=>g.Copies.Any(c=>c.Store=="Epic" && !c.IsInstalled && c.PlaytimeState=="Unknown"));
                vm.SelectLibraryGameCommand.Execute(game);vm.SelectedGameCopy=game.Copies.First(c=>c.Store=="Epic");
                await Capture("uninstalled-wide",1440,900);
                await Capture("uninstalled-compact",1080,700);
                vm.SelectedGameCopy=vm.SelectedGameCopy with{InstallState="Installed",WorkingDirectory=Path.GetTempPath()};
                if(vm.IsEpicInstallAction)throw new Exception("La acción instalada no cambió a Jugar");
                await Capture("installed-compact",1080,700);
                var longTitle=vm.Games.Where(g=>g.Copies.Any(c=>c.Store=="Epic")).MaxBy(g=>g.Title.Length)!;
                vm.SelectLibraryGameCommand.Execute(longTitle);
                await Capture("long-title-compact",1080,700);
                var noImage=game with{CoverPath=null,AvailableCopies=[game.Copies.First(c=>c.Store=="Epic") with{CoverCachePath=null,BackgroundCachePath=null,CoverUrl=null,BackgroundUrl=null,IconUrl=null}]};
                vm.SelectLibraryGameCommand.Execute(noImage);
                await Capture("missing-image-compact",1080,700);
                Console.WriteLine("PASS: 9 renders WPF de Epic, biblioteca completa, cuenta, títulos, imágenes y acción por copia.");
                window.Close();
            }
            catch(Exception exception){Console.Error.WriteLine(exception);Environment.ExitCode=1;}
            finally{app.Shutdown();}
        };
        app.Run();return Environment.ExitCode;
    }
}
