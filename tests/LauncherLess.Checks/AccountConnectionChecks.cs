using LauncherLess.Desktop;
using LauncherLess.Desktop.Infrastructure;
using Microsoft.Data.Sqlite;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Markup;

internal static partial class Program
{
    private static int RunAmazonValidation()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
        var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
        app.Resources = (ResourceDictionary)XamlReader.Parse("<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">" + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
        var exit = 2;
        app.Startup += async (_, _) =>
        {
            try
            {
                using var library = new TemporaryLibrary();
                await library.Store.InitializeAsync();
                var dialog = new AmazonAuthenticationWindow(library.Store);
                if (dialog.ShowDialog() != true || dialog.Snapshot is not { } snapshot || dialog.ProtectedProfile is not { } profile) return;
                try
                {
                    var report = await library.Store.ApplyAmazonAccountLibraryAsync(snapshot, profile);
                    var accountId = await library.Store.GetDownloadEngineProfileAccountIdAsync("Nile");
                    if (accountId != snapshot.AccountId) throw new InvalidOperationException("La identidad guardada no coincide.");
                    Console.WriteLine($"PASS: Amazon authentication and temporary library validated ({report.Total} games).");
                    exit = 0;
                }
                finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(profile); }
            }
            catch (Exception error) { Console.Error.WriteLine("Amazon validation failed: " + error.GetType().Name + "\n" + error.StackTrace); }
            finally { app.Shutdown(); }
        };
        app.Run();
        return exit;
    }

    private static int ConnectStore(string provider)
    {
        if (provider != "GOG") return 2;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
        var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
        app.Resources = (ResourceDictionary)XamlReader.Parse("<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\">" + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
        var exit = 2;
        var output = Path.GetFullPath("artifacts/account-connections"); Directory.CreateDirectory(output);
        var diagnostic = Path.Combine(output, provider.ToLowerInvariant() + "-status.json");
        var stages = new List<string>();
        void Stage(string stage)
        {
            if (stages.LastOrDefault() != stage) stages.Add(stage);
            if (stages.Count > 30) stages.RemoveAt(0);
            File.WriteAllText(diagnostic, JsonSerializer.Serialize(new { Provider = provider, Stage = stage, Stages = stages, CheckedAtUtc = DateTimeOffset.UtcNow }));
        }
        app.Startup += async (_, _) =>
        {
            try
            {
                var dialog = new StoreAccountWindow(provider);
                dialog.ProgressChanged += Stage;
                Stage("Opening");
                if (dialog.ShowDialog() != true || dialog.Result is not { } snapshot) { Stage("ClosedWithoutImport"); return; }
                Stage("BackingUp");
                var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess");
                Directory.CreateDirectory(data);
                var path = Path.Combine(data, "library.db");
                if (File.Exists(path))
                {
                    var backup = Path.Combine(data, "Backups", $"before-{provider.ToLowerInvariant()}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.db");
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    using var source = new SqliteConnection($"Data Source={path};Mode=ReadOnly");
                    using var destination = new SqliteConnection($"Data Source={backup}");
                    source.Open(); destination.Open(); source.BackupDatabase(destination);
                }
                var store = new LibraryStore(path); await store.InitializeAsync();
                Stage("SavingLibrary");
                var report = await store.ApplyAccountLibraryAsync(snapshot);
                await File.WriteAllTextAsync(Path.Combine(output, provider.ToLowerInvariant() + ".json"), JsonSerializer.Serialize(new { Provider = provider, report.Total, report.Added, report.Linked, report.Updated, KnownPlaytimes = snapshot.Games.Count(game => game.PlaytimeSeconds is not null), CheckedAtUtc = DateTimeOffset.UtcNow }));
                Stage("Imported");
                MessageBox.Show($"Se han importado {report.Total} juegos de {provider} a tu biblioteca de LauncherLess.", "Biblioteca importada", MessageBoxButton.OK, MessageBoxImage.Information);
                exit = 0;
            }
            catch (Exception error) { Stage("Failed:" + error.GetType().Name); MessageBox.Show("No se pudo terminar la importación. La biblioteca anterior se conserva.", "Importación pendiente"); }
            finally { app.Shutdown(); }
        };
        app.Run(); return exit;
    }
}
