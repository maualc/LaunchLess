using LaunchLess.Desktop.Models;
using System.Globalization;
using System.Net;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Metadata;

/// <summary>
/// Opt-in official ScreenScraper v2 metadata provider (uses the user's own account credentials,
/// supports exact ROM MD5/CRC32 matching and localized ES/EN retro metadata, 2D/3D boxart,
/// screenshots, and clear logos).
/// </summary>
public sealed class ScreenScraperMetadataProvider(HttpClient http, RetroScraperCredentialStore credentials) : IGameMetadataProvider
{
    private static readonly Uri ApiBase = new("https://api.screenscraper.fr/api2/");
    public string Name => "ScreenScraper";

    public async Task<IReadOnlyList<MetadataCandidate>> SearchAsync(MetadataSearchQuery query, CancellationToken cancellationToken = default)
    {
        var creds = await credentials.GetScreenScraperAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new MetadataProviderException(MetadataProviderFailure.MissingCredentials,
                "Configura tu cuenta de ScreenScraper en Metadatos / Emulación para usar este proveedor.");

        var parameters = BuildBaseParams(creds);
        parameters.Add(("recherche", query.Title.Trim()));
        if (MapPlatformToSystemId(query.Platform) is { } sysId)
            parameters.Add(("systemeid", sysId.ToString(CultureInfo.InvariantCulture)));

        using var doc = await SendAsync("jeuRecherche.php", parameters, cancellationToken).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("response", out var resp)
            || !resp.TryGetProperty("jeux", out var jeux)
            || jeux.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<MetadataCandidate>();
        foreach (var jeu in jeux.EnumerateArray())
        {
            if (ParseGameElement(jeu) is { } candidate)
                list.Add(candidate);
        }
        return list;
    }

    public async Task<MetadataCandidate?> LookupByRomHashAsync(
        string? systemKey,
        string? romFileName,
        string? md5 = null,
        string? crc32 = null,
        long? fileSizeBytes = null,
        CancellationToken cancellationToken = default,
        string? sha1 = null)
    {
        var creds = await credentials.GetScreenScraperAsync(cancellationToken).ConfigureAwait(false);
        if (creds is null) return null;

        var parameters = BuildBaseParams(creds);
        if (MapPlatformToSystemId(systemKey) is { } sysId)
            parameters.Add(("systemeid", sysId.ToString(CultureInfo.InvariantCulture)));
        if (!string.IsNullOrWhiteSpace(romFileName))
            parameters.Add(("romnom", romFileName.Trim()));
        if (!string.IsNullOrWhiteSpace(md5))
            parameters.Add(("md5", md5.Trim().ToLowerInvariant()));
        if (!string.IsNullOrWhiteSpace(crc32))
            parameters.Add(("crc", crc32.Trim().ToLowerInvariant()));
        if (!string.IsNullOrWhiteSpace(sha1))
            parameters.Add(("sha1", sha1.Trim().ToLowerInvariant()));
        if (fileSizeBytes is > 0)
            parameters.Add(("romtaille", fileSizeBytes.Value.ToString(CultureInfo.InvariantCulture)));

        using var doc = await SendAsync("jeuInfos.php", parameters, cancellationToken).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("response", out var resp)
            || !resp.TryGetProperty("jeu", out var jeu)
            || jeu.ValueKind != JsonValueKind.Object)
            return null;

        return ParseGameElement(jeu);
    }

    public async Task<MetadataCandidate> GetDetailsAsync(string externalId, CancellationToken cancellationToken = default)
    {
        var creds = await credentials.GetScreenScraperAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new MetadataProviderException(MetadataProviderFailure.MissingCredentials,
                "Configura tu cuenta de ScreenScraper para consultar los detalles del juego.");

        var parameters = BuildBaseParams(creds);
        parameters.Add(("gameid", externalId.Trim()));
        using var doc = await SendAsync("jeuInfos.php", parameters, cancellationToken).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("response", out var resp)
            || !resp.TryGetProperty("jeu", out var jeu)
            || jeu.ValueKind != JsonValueKind.Object)
            throw new MetadataProviderException(MetadataProviderFailure.NotFound, "No se encontró el juego en ScreenScraper.");

        return ParseGameElement(jeu)
            ?? throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, "La respuesta de ScreenScraper no contenía un juego válido.");
    }

    private static List<(string Key, string Value)> BuildBaseParams(ScreenScraperCredentials creds)
    {
        var list = new List<(string, string)>
        {
            ("ssid", creds.UserName),
            ("sspassword", creds.Password),
            ("softname", "LaunchLess"),
            ("output", "json")
        };
        if (!string.IsNullOrWhiteSpace(creds.DevId)) list.Add(("devid", creds.DevId));
        if (!string.IsNullOrWhiteSpace(creds.DevPassword)) list.Add(("devpassword", creds.DevPassword));
        return list;
    }

    private async Task<JsonDocument> SendAsync(string endpoint, List<(string Key, string Value)> parameters, CancellationToken ct)
    {
        var query = string.Join("&", parameters.Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(ApiBase, endpoint + "?" + query));
        request.Headers.UserAgent.ParseAdd("LaunchLess/retro-metadata");

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new MetadataProviderException(MetadataProviderFailure.Authentication, "Credenciales de ScreenScraper rechazadas.");
        if (response.StatusCode == (HttpStatusCode)429 || (int)response.StatusCode == 430)
            throw new MetadataProviderException(MetadataProviderFailure.RateLimited, "ScreenScraper ha alcanzado el límite temporal de peticiones.");
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new MetadataProviderException(MetadataProviderFailure.NotFound, "No se encontró coincidencia en ScreenScraper.");
        if (!response.IsSuccessStatusCode)
            throw new MetadataProviderException(MetadataProviderFailure.ServiceUnavailable, $"ScreenScraper respondió HTTP {(int)response.StatusCode}.");

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        try { return await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false); }
        catch (JsonException ex)
        {
            throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, "ScreenScraper devolvió un JSON no válido.", ex);
        }
    }

    internal static MetadataCandidate? ParseGameElement(JsonElement jeu)
    {
        var id = ReadStringProp(jeu, "id");
        if (string.IsNullOrWhiteSpace(id)) return null;

        var title = ReadLocalizedArrayText(jeu, "noms", ["region", "text"], ["eu", "us", "wor", "ss", "jp"])
            ?? ReadStringProp(jeu, "nom")
            ?? $"Juego #{id}";
        var synopsis = ReadLocalizedArrayText(jeu, "synopsis", ["langue", "text"], ["es", "en"]);
        var platform = jeu.TryGetProperty("systeme", out var sys) ? ReadStringProp(sys, "text") : null;
        var developer = jeu.TryGetProperty("developpeur", out var dev) ? ReadStringProp(dev, "text") : null;
        var publisher = jeu.TryGetProperty("editeur", out var pub) ? ReadStringProp(pub, "text") : null;

        DateTimeOffset? releaseDate = null;
        var rawDate = ReadLocalizedArrayText(jeu, "dates", ["region", "text"], ["eu", "us", "wor", "jp"]);
        if (!string.IsNullOrWhiteSpace(rawDate) && DateTimeOffset.TryParse(rawDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedDate))
            releaseDate = parsedDate;

        var genres = new List<string>();
        if (jeu.TryGetProperty("genres", out var genresEl) && genresEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var g in genresEl.EnumerateArray())
            {
                var gName = ReadLocalizedArrayText(g, "noms", ["langue", "text"], ["es", "en"]);
                if (!string.IsNullOrWhiteSpace(gName)) genres.Add(gName);
            }
        }

        var fields = new Dictionary<GameMetadataField, string?>();
        if (!string.IsNullOrWhiteSpace(synopsis)) fields[GameMetadataField.Description] = synopsis;
        if (releaseDate is not null) fields[GameMetadataField.ReleaseDate] = releaseDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (genres.Count > 0) fields[GameMetadataField.Genres] = string.Join(", ", genres.Distinct(StringComparer.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(developer)) fields[GameMetadataField.Developers] = developer;
        if (!string.IsNullOrWhiteSpace(publisher)) fields[GameMetadataField.Publishers] = publisher;

        var images = new Dictionary<MetadataImageRole, string?>();
        var backgrounds = new List<string>();
        string? videoSnap = null;
        if (jeu.TryGetProperty("medias", out var medias) && medias.ValueKind == JsonValueKind.Array)
        {
            string? box2d = null, box3d = null, fanart = null, screenshot = null, wheel = null, videoNorm = null, videoRaw = null;
            foreach (var media in medias.EnumerateArray())
            {
                var type = ReadStringProp(media, "type") ?? "";
                var url = ReadStringProp(media, "url");
                if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) continue;
                if (type.Equals("box-2D", StringComparison.OrdinalIgnoreCase) && box2d is null) box2d = url;
                else if (type.Equals("box-3D", StringComparison.OrdinalIgnoreCase) && box3d is null) box3d = url;
                else if (type.Equals("fanart", StringComparison.OrdinalIgnoreCase)) { fanart ??= url; backgrounds.Add(url); }
                else if (type.Equals("ss", StringComparison.OrdinalIgnoreCase)) { screenshot ??= url; backgrounds.Add(url); }
                else if (type.StartsWith("wheel", StringComparison.OrdinalIgnoreCase) && wheel is null) wheel = url;
                else if (type.Equals("video-normalized", StringComparison.OrdinalIgnoreCase) && videoNorm is null) videoNorm = url;
                else if (type.Equals("video", StringComparison.OrdinalIgnoreCase) && videoRaw is null) videoRaw = url;
            }
            if ((box2d ?? box3d) is { } cover) images[MetadataImageRole.Cover] = cover;
            if ((fanart ?? screenshot) is { } bg) images[MetadataImageRole.Background] = bg;
            if (wheel is not null) images[MetadataImageRole.Logo] = wheel;
            videoSnap = videoNorm ?? videoRaw;
        }

        return new MetadataCandidate(
            "ScreenScraper",
            id,
            title,
            string.IsNullOrWhiteSpace(platform) ? [] : [platform],
            releaseDate,
            fields,
            images)
        {
            BackgroundImageCandidates = backgrounds,
            VideoSnapUrl = videoSnap
        };
    }

    private static string? ReadLocalizedArrayText(JsonElement parent, string arrayName, string[] keys, string[] preferredCodes)
    {
        if (!parent.TryGetProperty(arrayName, out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
        string? fallback = null;
        foreach (var pref in preferredCodes)
        {
            foreach (var item in arr.EnumerateArray())
            {
                var code = ReadStringProp(item, keys[0]);
                var text = ReadStringProp(item, keys[1]);
                if (string.IsNullOrWhiteSpace(text)) continue;
                fallback ??= text;
                if (string.Equals(code, pref, StringComparison.OrdinalIgnoreCase))
                    return text;
            }
        }
        return fallback;
    }

    private static string? ReadStringProp(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var prop)
        && prop.ValueKind != JsonValueKind.Null
            ? prop.ToString()
            : null;

    public static int? MapPlatformToSystemId(string? platform)
    {
        if (string.IsNullOrWhiteSpace(platform)) return null;
        var p = platform.Trim().ToLowerInvariant();
        return p switch
        {
            "nes" => 3,
            "snes" or "super nintendo" => 4,
            "n64" or "nintendo 64" => 14,
            "gb" or "game boy" => 9,
            "gbc" or "game boy color" => 10,
            "gba" or "game boy advance" => 12,
            "nds" or "nintendo ds" => 15,
            "n3ds" or "nintendo 3ds" => 17,
            "megadrive" or "mega drive / genesis" => 1,
            "mastersystem" or "master system" => 2,
            "gamegear" or "game gear" => 21,
            "ps1" or "playstation" => 57,
            "ps2" or "playstation 2" => 58,
            "ps3" or "playstation 3" => 59,
            "psp" or "playstation portable" => 61,
            "gamecube" => 13,
            "wii" => 16,
            "wiiu" or "wii u" => 18,
            "dreamcast" => 23,
            "saturn" or "sega saturn" => 22,
            "segacd" or "sega cd" => 20,
            "arcade" or "arcade (mame / fbneo)" => 75,
            "neogeo" or "neo geo" => 142,
            "psvita" or "playstation vita" => 62,
            "xbox" => 32,
            "xbox360" or "xbox 360" => 33,
            "pcengine" or "pc engine / turbografx-16" => 31,
            "pcenginecd" or "pc engine cd" => 114,
            "atari2600" or "atari 2600" => 26,
            "atari5200" or "atari 5200" => 40,
            "atari7800" or "atari 7800" => 41,
            "atarilynx" or "atari lynx" => 28,
            "atarijaguar" or "atari jaguar" => 27,
            "sega32x" or "sega 32x" => 19,
            "sg1000" or "sg-1000" => 109,
            "3do" => 29,
            "ngpc" or "neo geo pocket color" => 82,
            "wonderswan" => 45,
            "virtualboy" or "virtual boy" => 11,
            "colecovision" => 48,
            "intellivision" => 115,
            "vectrex" => 102,
            "msx" or "msx / msx2" => 113,
            "c64" or "commodore 64" => 66,
            "amiga" => 64,
            "zxspectrum" or "zx spectrum" => 76,
            "amstradcpc" or "amstrad cpc" => 65,
            "dos" or "ms-dos" => 135,
            "scummvm" => 123,
            "pico8" or "pico-8" => 234,
            "tic80" or "tic-80" => 222,
            _ => null
        };
    }
}
