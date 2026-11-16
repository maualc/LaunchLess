using LauncherLess.Desktop.Services;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;

internal static partial class Program
{
    private const string AvatarHashA = "9c71792dfa0e5588078c0963a0b722f21510b195";
    private const string AvatarHashB = "d3ca470b90fe64e5203af68b5238e99665b05e2f";
    private const string StillHash = "5749414d3f4d3d386ae3fdcae84fbf90511e39ba";

    // The shape of a real QueryRewardItems answer, with the pictures and titles of the check.
    private static string RewardItemsJson(uint app, string cursor = "", int total = 2, bool active = true) => """
        {"response":{"definitions":[
          {"appid":@APP@,"defid":4118330,"type":1,"community_item_class":15,"active":@ACTIVE@,
           "community_item_data":{"item_name":"Shin","item_title":"Shin the Tutor","item_image_small":"@A@.gif","item_image_large":"@STILL@.jpg","animated":true}},
          {"appid":@APP@,"defid":"4118332","community_item_class":15,
           "community_item_data":{"item_title":"Vadar","item_image_small":"@B@.gif","animated":true}},
          {"appid":@APP@,"defid":1,"community_item_data":{"item_title":"Sin imagen"}},
          {"appid":@APP@,"defid":2,"community_item_data":{"item_title":"Ruta peligrosa","item_image_small":"../../x.gif"}}
        ],"total_count":@TOTAL@,"count":2@CURSOR@}}
        """.Replace("@APP@", app.ToString()).Replace("@ACTIVE@", active ? "true" : "false").Replace("@A@", AvatarHashA).Replace("@B@", AvatarHashB)
            .Replace("@STILL@", StillHash).Replace("@TOTAL@", total.ToString()).Replace("@CURSOR@", cursor.Length > 0 ? ",\"next_cursor\":\"" + cursor + "\"" : "");

    private static async Task RunSteamCommunityItemChecksAsync()
    {
        var page = SteamCommunityItemParser.ParseRewardItems(Encoding.UTF8.GetBytes(RewardItemsJson(1091500, "abc", 40)));
        Check(page is { Items.Count: 2, NextCursor: "abc", Total: 40 }, "La lista de la tienda de puntos se lee con su cursor y su total");
        Check(page!.Items[0] is { AppId: 1091500, DefinitionId: "4118330", Title: "Shin the Tutor", Animated: true }
            && page.Items[0].SmallImage == AvatarHashA + ".gif" && page.Items[0].LargeImage == StillHash + ".jpg"
            && page.Items[0].PreviewFile == StillHash + ".jpg" && page.Items[1].PreviewFile == AvatarHashB + ".gif",
            "Cada avatar trae su GIF y su imagen fija, y se enseña la fija cuando existe");
        Check(page.Items.All(item => SteamCommunityItemParser.IsValidFileName(item.SmallImage ?? item.LargeImage)),
            "Se descartan los elementos sin imagen o con un nombre de archivo que no es de Steam");
        Check(SteamCommunityItemParser.ParseRewardItems(Encoding.UTF8.GetBytes(RewardItemsJson(1, active: false)))!.Items.Count == 1,
            "Un elemento retirado de la tienda no se ofrece");
        Check(SteamCommunityItemParser.ParseRewardItems("no es json"u8) is null && SteamCommunityItemParser.ParseRewardItems("{\"otra\":1}"u8) is null
            && SteamCommunityItemParser.ParseRewardItems("{\"response\":{}}"u8) is { Items.Count: 0, NextCursor: null },
            "Una respuesta que no es de la tienda de puntos se rechaza y una vacía no da elementos");

        Check(SteamCommunityItemParser.ImageUri(1091500, AvatarHashA + ".gif")?.AbsoluteUri
                == $"https://shared.akamai.steamstatic.com/community_assets/images/items/1091500/{AvatarHashA}.gif"
            && SteamCommunityItemParser.ImageUri(0, AvatarHashA + ".gif") is null
            && SteamCommunityItemParser.ImageUri(1, "../x.gif") is null && SteamCommunityItemParser.ImageUri(1, AvatarHashA.ToUpperInvariant() + ".gif") is null
            && SteamCommunityItemParser.ImageUri(1, AvatarHashA + ".exe") is null,
            "Solo se forman direcciones para archivos con nombre de hash y extensión de imagen");
        Check(SteamCommunityItemParser.IsTrustedImageHost(new Uri("https://shared.akamai.steamstatic.com/a.gif"))
            && !SteamCommunityItemParser.IsTrustedImageHost(new Uri("http://shared.akamai.steamstatic.com/a.gif"))
            && !SteamCommunityItemParser.IsTrustedImageHost(new Uri("https://steamstatic.com.evil.example/a.gif"))
            && !SteamCommunityItemParser.IsTrustedImageHost(new Uri("https://user@shared.akamai.steamstatic.com/a.gif")),
            "Solo se aceptan los servidores de imágenes de Steam por HTTPS");

        var equipped = SteamCommunityItemParser.ParseEquipped(Encoding.UTF8.GetBytes("""
            {"response":{"profile_background":{},"animated_avatar":{"communityitemid":"98765","appid":1091500,"image_small":"@A@.gif","image_large":"@STILL@.jpg","item_title":"Shin"},
            "avatar_frame":{"appid":5309590,"image_small":"@B@.png"},"mini_profile_background":{}}}
            """.Replace("@A@", AvatarHashA).Replace("@B@", AvatarHashB).Replace("@STILL@", StillHash)));
        Check(equipped?.AnimatedAvatar is { AppId: 1091500, Title: "Shin" } && equipped.AvatarFrame is { AppId: 5309590 },
            "Se leen el avatar animado y el marco que lleva una cuenta");
        var bare = SteamCommunityItemParser.ParseEquipped("{\"response\":{\"animated_avatar\":{},\"avatar_frame\":{}}}"u8);
        Check(bare is { AnimatedAvatar: null, AvatarFrame: null }, "Una cuenta sin avatar animado ni marco no da nada");

        using var folder = new TemporaryLibrary();
        var requests = new List<string>();
        var failing = false;
        using var http = new HttpClient(new FakeHandler((request, _) =>
        {
            var address = request.RequestUri!.AbsoluteUri;
            requests.Add(address);
            if (failing) return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            if (address.Contains("QueryRewardItems", StringComparison.Ordinal))
            {
                var input = Uri.UnescapeDataString(request.RequestUri.Query);
                if (input.Contains("\"cursor\":\"next\"", StringComparison.Ordinal)) return Json(RewardItemsJson(2, total: 3).Replace("Shin the Tutor", "Segunda página"));
                if (input.Contains("[1091500", StringComparison.Ordinal)) return Json(RewardItemsJson(1091500));
                return Json(RewardItemsJson(2, "next", 3));
            }
            if (address.Contains($"{AvatarHashA}.gif", StringComparison.Ordinal))
                return address.Contains("shared.akamai", StringComparison.Ordinal)
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("GIF89a-contenido"u8.ToArray()) };
            if (address.Contains($"{StillHash}.jpg", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("esto no es una imagen"u8.ToArray()) };
            if (address.Contains($"{AvatarHashB}.gif", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[9 * 1024 * 1024]) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
        static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") };

        using var catalog = new SteamCommunityItemCatalog(folder.Root, http);
        var items = await catalog.GetItemsAsync([1091500, 730, 1091500], "spanish");
        Check(items.Count == 2 && items.All(item => item.AppId == 1091500) && requests.Count == 1,
            "Se piden a Steam los juegos sin repetir y se agrupan los avatares de cada uno");
        var again = await catalog.GetItemsAsync([1091500, 730], "spanish");
        Check(again.Count == 2 && requests.Count == 1, "Lo ya consultado, también un juego sin avatares, no se vuelve a pedir en una semana");
        failing = true;
        var other = await catalog.GetItemsAsync([4242], "spanish");
        Check(other.Count == 0 && (await catalog.GetItemsAsync([1091500], "spanish")).Count == 2,
            "Un fallo de Steam no vacía lo que ya se conocía");
        failing = false;
        requests.Clear();
        var paged = await catalog.GetItemsAsync([2], "english");
        Check(paged.Count == 4 && paged.Any(item => item.Title == "Segunda página") && requests.Count == 2,
            "Una lista larga se sigue con el cursor de la respuesta");

        var gif = await catalog.DownloadAsync(items[0], animated: true);
        Check(gif is not null && File.ReadAllBytes(gif).AsSpan().StartsWith("GIF89a"u8)
            && gif.Contains($"{Path.DirectorySeparatorChar}1091500{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            && requests.Any(address => address.Contains("shared.fastly", StringComparison.Ordinal)),
            "Si un servidor no tiene el GIF se prueba con el siguiente y se guarda en la carpeta de su juego");
        var downloads = requests.Count;
        Check(await catalog.DownloadAsync(items[0], animated: true) == gif && requests.Count == downloads, "Un GIF ya descargado no se pide otra vez");
        Check(await catalog.DownloadAsync(items[0], animated: false) is null, "Un archivo que no es la imagen que dice ser no se guarda");
        Check(await catalog.DownloadAsync(items[1], animated: true) is null, "Un archivo que supera el tamaño máximo no se guarda");
        Check(Directory.GetFiles(folder.Root, "*.tmp", SearchOption.AllDirectories).Length == 0, "Las descargas rechazadas no dejan archivos temporales");

        Check(SteamCommunityItemCatalog.LooksLike("a.gif", "GIF89a....."u8) && !SteamCommunityItemCatalog.LooksLike("a.gif", "<html>...."u8)
            && SteamCommunityItemCatalog.LooksLike("a.jpg", [0xFF, 0xD8, 0xFF, 0xE0])
            && SteamCommunityItemCatalog.LooksLike("a.png", [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0]),
            "Cada tipo de imagen se reconoce por sus primeros bytes");

        requests.Clear();
        Check(await catalog.GetEquippedAsync("12345", "english") is null && await catalog.GetEquippedAsync("7656119x", "english") is null && requests.Count == 0,
            "Un identificador de Steam que no lo es no se consulta");
    }
}
