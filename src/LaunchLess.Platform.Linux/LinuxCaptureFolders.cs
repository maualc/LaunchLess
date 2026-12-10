namespace LaunchLess.Platform.Linux;

public static class LinuxCaptureFolders
{
    public static IEnumerable<string> Discover(LinuxSteamInstallation steam)
    {
        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (pictures.Length > 0) yield return Path.Combine(pictures, "Screenshots");
        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (videos.Length > 0)
        {
            yield return Path.Combine(videos, "Captures");
            var obs = Path.Combine(videos, "OBS");
            if (Directory.Exists(obs)) yield return obs;
            var gsr = Path.Combine(videos, "GPU Screen Recorder");
            if (Directory.Exists(gsr)) yield return gsr;
        }

        foreach (var client in steam.FindClients())
        {
            var userData = Path.Combine(client.Root, "userdata");
            string[] users;
            try { users = Directory.GetDirectories(userData); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            foreach (var user in users)
            {
                var screenshots = Path.Combine(user, "760", "remote");
                if (Directory.Exists(screenshots)) yield return screenshots;
                var recordings = Path.Combine(user, "gamerecordings");
                if (Directory.Exists(recordings)) yield return recordings;
            }
        }
    }
}
