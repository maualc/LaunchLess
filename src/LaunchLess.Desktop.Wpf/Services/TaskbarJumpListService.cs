using System.Windows;
using System.Windows.Shell;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Drawing = System.Drawing;
using DrawingImaging = System.Drawing.Imaging;

namespace LaunchLess.Desktop.Services;

internal sealed class TaskbarJumpListService
{
    private readonly JumpList? _jumpList;
    private readonly string? _applicationPath;

    public TaskbarJumpListService()
    {
        if (Infrastructure.AppDataPaths.IsPortable) return;
        _applicationPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(_applicationPath)) return;

        try
        {
            var jumpList = new JumpList
            {
                ShowRecentCategory = false,
                ShowFrequentCategory = false
            };
            _jumpList = jumpList;
            JumpList.SetJumpList(Application.Current, jumpList);
        }
        catch (Exception error)
        {
            _jumpList = null;
            StartupDiagnostics.ReportFailure(error);
        }
    }

    public void Refresh(IEnumerable<Game> recentGames)
    {
        var jumpList = _jumpList;
        if (jumpList is null || string.IsNullOrWhiteSpace(_applicationPath)) return;

        try
        {
            jumpList.JumpItems.Clear();
            var games = recentGames.Take(5).ToArray();
            if (games.Length > 0)
            {
                foreach (var game in games)
                    AddTask(game.Title, $"--jump=game:{game.Id}", FindGameIcon(game), translateTitle: false);
                jumpList.JumpItems.Add(new JumpTask());
            }
            AddTask("Tiendas", "--jump=stores");
            AddTask("Biblioteca", "--jump=library");
            AddTask("Descargas", "--jump=downloads");
            AddTask("Sincronizar ahora", "--jump=sync");
            AddTask("Salir", "--jump=exit");

            jumpList.Apply();
        }
        catch (Exception error)
        {
            StartupDiagnostics.ReportFailure(error);
        }

        void AddTask(string title, string command, string? iconPath = null, bool translateTitle = true)
        {
            var displayTitle = translateTitle ? LocalizationService.Translate(title) : title;
            var task = new JumpTask
            {
                Title = displayTitle,
                Description = displayTitle,
                ApplicationPath = _applicationPath,
                Arguments = command,
                WorkingDirectory = Path.GetDirectoryName(_applicationPath)
            };
            if (!string.IsNullOrWhiteSpace(iconPath))
            {
                task.IconResourcePath = iconPath;
                task.IconResourceIndex = 0;
            }
            jumpList.JumpItems.Add(task);
        }
    }

    public static bool TryParseCommandArgument(string? argument, out string action, out long gameId)
    {
        action = string.Empty;
        gameId = 0;
        if (argument is null || !argument.StartsWith("--jump=", StringComparison.OrdinalIgnoreCase)) return false;

        var value = argument[7..];
        if (value is "exit" or "sync" or "downloads" or "library" or "stores")
        {
            action = value;
            return true;
        }

        const string gamePrefix = "game:";
        if (!value.StartsWith(gamePrefix, StringComparison.Ordinal) ||
            !long.TryParse(value.AsSpan(gamePrefix.Length), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out gameId) || gameId <= 0)
            return false;

        action = "game";
        return true;
    }

    public static string? FindCommandArgument(IEnumerable<string> arguments) =>
        arguments.FirstOrDefault(argument => TryParseCommandArgument(argument, out _, out _));

    private static string? FindGameIcon(Game game)
    {
        var artworkIcon = CreateArtworkIcon(game);
        if (artworkIcon is not null) return artworkIcon;

        var candidates = game.Copies.Where(copy => copy.IsInstalled).Select(copy => copy.LaunchTarget)
            .Append(game.ExecutablePath);
        foreach (var path in candidates)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path)) continue;
            var extension = Path.GetExtension(path);
            if (extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".ico", StringComparison.OrdinalIgnoreCase)) return path;
        }
        return null;
    }

    internal static Drawing.Bitmap? CreateGameThumbnail(Game game, int size)
    {
        var artworkPath = FindGameArtworkPath(game);
        if (artworkPath is null) return null;
        try { return CreateSquareArtworkBitmap(artworkPath, size); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                      or ExternalException or NotSupportedException or OutOfMemoryException
                                      or System.Security.SecurityException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? CreateArtworkIcon(Game game)
    {
        var artworkPath = FindGameArtworkPath(game);
        if (artworkPath is null) return null;

        string? iconPath = null;
        try
        {
            var file = new FileInfo(artworkPath);
            var identity = $"{Path.GetFullPath(artworkPath)}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
            var suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..12];
            var iconDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LaunchLess", "taskbar-icons");
            iconPath = Path.Combine(iconDirectory, $"game-{game.Id}-{suffix}.ico");
            if (File.Exists(iconPath)) return iconPath;

            Directory.CreateDirectory(iconDirectory);
            using var bitmap = CreateSquareArtworkBitmap(artworkPath, 32);
            var iconHandle = bitmap.GetHicon();
            try
            {
                using var icon = Drawing.Icon.FromHandle(iconHandle);
                using var stream = File.Create(iconPath);
                icon.Save(stream);
            }
            finally { DestroyIcon(iconHandle); }
            return iconPath;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                      or ExternalException or NotSupportedException or OutOfMemoryException
                                      or System.Security.SecurityException or InvalidOperationException)
        {
            if (iconPath is not null)
            {
                try { File.Delete(iconPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return null;
        }
    }

    private static string? FindGameArtworkPath(Game game) =>
        new[] { game.CoverPath, game.MetadataCoverPath, game.MetadataIconPath, game.ArtworkSource, game.IconSource }
            .Concat(game.Copies.SelectMany(copy => new[] { copy.CoverCachePath, copy.IconUrl }))
            .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path));

    private static Drawing.Bitmap CreateSquareArtworkBitmap(string artworkPath, int size)
    {
        using var source = new Drawing.Bitmap(artworkPath);
        var cropSize = Math.Min(source.Width, source.Height);
        var sourceBounds = new Drawing.Rectangle(
            (source.Width - cropSize) / 2,
            (source.Height - cropSize) / 2,
            cropSize,
            cropSize);
        var bitmap = new Drawing.Bitmap(size, size, DrawingImaging.PixelFormat.Format32bppArgb);
        try
        {
            using var graphics = Drawing.Graphics.FromImage(bitmap);
            graphics.Clear(Drawing.Color.Transparent);
            graphics.InterpolationMode = Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            graphics.DrawImage(source, new Drawing.Rectangle(0, 0, size, size), sourceBounds, Drawing.GraphicsUnit.Pixel);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr iconHandle);
}
