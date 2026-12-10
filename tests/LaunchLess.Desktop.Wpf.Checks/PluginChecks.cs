using LaunchLess.Desktop;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Desktop.Models.Plugins;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Emulation;
using LaunchLess.Desktop.Services.Metadata;
using LaunchLess.Desktop.Services.Plugins;
using LaunchLess.Desktop.Services.Plugins.Host;
using LaunchLess.Desktop.Services.Storefronts;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;

internal static partial class Program
{
    private static async Task RunPluginChecksAsync(string? hostExeOverride = null, string? samplePluginDllOverride = null)
    {
        CheckPluginDialogsConstruct();
        var tempRoot = Path.Combine(Path.GetTempPath(), "ll-p-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        try
        {
            await CheckPluginManifestValidationAsync();
            await CheckPluginPackageInstallerAndSecurityAsync(tempRoot);
            await CheckPluginDeclarativeAndMultiProfileAsync(tempRoot);
            await CheckPluginSecretsSafeModeAndQuarantineAsync(tempRoot);
            await CheckPluginNetworkPolicyAsync();
            await CheckPluginBackupAndPortableAsync(tempRoot);
            await CheckPluginHostEndToEndAsync(tempRoot, hostExeOverride, samplePluginDllOverride);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); }
            catch (Exception error) { AppDiagnosticsLog.Warning("PluginChecks", "Cleanup temp folder failed", error); }
        }
    }

    private static Task CheckPluginManifestValidationAsync()
    {
        var validJson = """
            {
              "schemaVersion": 1,
              "id": "com.example.sample-pack",
              "name": "Sample Pack",
              "version": "1.0.0",
              "apiVersion": "1.0",
              "kind": "declarative",
              "author": "Tester",
              "description": "Paquete declarativo de prueba.",
              "homepage": "https://example.com/sample",
              "capabilities": ["appearance.theme", "news.feeds", "game.actions", "library.provider"],
              "permissions": {
                "library": "none",
                "networkHosts": ["api.example.com"],
                "notifications": false
              },
              "contributions": {
                "gameActions": [
                  { "id": "search", "label": "Buscar ficha", "urlTemplate": "https://example.com/q={GameTitle}" }
                ],
                "settingsSchema": [
                  { "key": "apiEndpoint", "label": "Endpoint", "type": "text", "defaultValue": "default" }
                ]
              }
            }
            """;
        var ok = PluginManifestValidator.ParseAndValidate(validJson);
        Check(ok.IsValid && ok.IsApiCompatible && ok.Manifest?.Id == "com.example.sample-pack", "Manifiesto declarativo válido aceptado");

        var reserved = PluginManifestValidator.ParseAndValidate(validJson.Replace("com.example.sample-pack", "steam"));
        Check(!reserved.IsValid, "ID reservado 'steam' rechazado");

        var reservedPrefix = PluginManifestValidator.ParseAndValidate(validJson.Replace("com.example.sample-pack", "launchless.fake"));
        Check(!reservedPrefix.IsValid, "Prefijo reservado 'launchless.' rechazado");

        var incompatibleApi = PluginManifestValidator.ParseAndValidate(validJson.Replace("\"apiVersion\": \"1.0\"", "\"apiVersion\": \"2.0\""));
        Check(incompatibleApi.IsValid && !incompatibleApi.IsApiCompatible, "apiVersion major incompatible detectado");

        var wildcardHost = PluginManifestValidator.ParseAndValidate(validJson.Replace("api.example.com", "*.example.com"));
        Check(!wildcardHost.IsValid, "Comodín en networkHosts rechazado");

        var unsafeUrlAction = PluginManifestValidator.ParseAndValidate(validJson.Replace("https://example.com/q={GameTitle}", "http://example.com/q={GameTitle}"));
        Check(!unsafeUrlAction.IsValid, "Acción declarativa no-HTTPS rechazada");

        var fp1 = PluginManifestValidator.SerializePermissionsFingerprint(new PluginPermissions(Library: "none"), PluginKind.Declarative);
        var fp2 = PluginManifestValidator.SerializePermissionsFingerprint(new PluginPermissions(Library: "read"), PluginKind.Declarative);
        Check(fp1 != fp2, "La huella de permisos detecta escalado de permisos");

        return Task.CompletedTask;
    }

    private static async Task CheckPluginPackageInstallerAndSecurityAsync(string tempRoot)
    {
        var pluginsRoot = Path.Combine(tempRoot, "plugins-install");
        var installer = new PluginPackageInstaller(pluginsRoot);

        var evilZip = Path.Combine(tempRoot, "evil.llplugin");
        using (var archive = ZipFile.Open(evilZip, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("../escape.txt");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("bad");
        }
        var zipSlipRejected = false;
        try { await installer.InstallFromPackageAsync(evilZip); }
        catch (InvalidDataException) { zipSlipRejected = true; }
        Check(zipSlipRejected, "Zip-slip en .llplugin rechazado");

        var goodZip = Path.Combine(tempRoot, "good.llplugin");
        using (var archive = ZipFile.Open(goodZip, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("plugin.json");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write("""
                {
                  "schemaVersion": 1,
                  "id": "com.example.good-zip",
                  "name": "Good Zip Plugin",
                  "version": "1.0.0",
                  "apiVersion": "1.0",
                  "kind": "declarative",
                  "author": "Tester",
                  "description": "Plugin empaquetado válido."
                }
                """);
        }
        var outcome = await installer.InstallFromPackageAsync(goodZip);
        Check(outcome.Manifest.Id == "com.example.good-zip" && Directory.Exists(outcome.InstallDirectory) && outcome.PackageHashSha256.Length == 64,
            "Instalación de .llplugin válida con SHA-256");

        installer.Uninstall("com.example.good-zip");
        Check(!Directory.Exists(outcome.InstallDirectory), "Desinstalación elimina la carpeta del plugin");
    }

    private static async Task CheckPluginDeclarativeAndMultiProfileAsync(string tempRoot)
    {
        var pluginsRoot = Path.Combine(tempRoot, "shared-plugins");
        var sourceFolder = Path.Combine(tempRoot, "decl-src");
        Directory.CreateDirectory(Path.Combine(sourceFolder, "themes"));
        Directory.CreateDirectory(Path.Combine(sourceFolder, "i18n"));

        await File.WriteAllTextAsync(Path.Combine(sourceFolder, "plugin.json"), """
            {
              "schemaVersion": 1,
              "id": "com.example.decl-suite",
              "name": "Declarative Suite",
              "version": "1.0.0",
              "apiVersion": "1.0",
              "kind": "declarative",
              "author": "Tester",
              "description": "Aporta tema, feed, emulación, idioma y acción.",
              "capabilities": ["appearance.theme", "news.feeds", "emulation.systems", "localization.pack", "game.actions"],
              "contributions": {
                "themes": ["themes/custom.json"],
                "newsFeeds": ["feeds.json"],
                "emulationSystems": ["systems.json"],
                "localizations": { "fr-FR": "i18n/fr-FR.json" },
                "gameActions": [
                  { "id": "wiki", "label": "Abrir Wiki", "urlTemplate": "https://example.com/wiki/{GameTitle}?s={Store}" }
                ]
              }
            }
            """);
        await File.WriteAllTextAsync(Path.Combine(sourceFolder, "themes", "custom.json"), """
            [
              {
                "id": "ocean",
                "name": "Ocean Plugin",
                "surface": ["#0B1018","#0F1622","#152030","#203048","#3B506B","#F2F6FC","#B4C4D8","#273A54","#334A6B"],
                "accent": "#66B3FF"
              },
              {
                "id": "bad-contrast",
                "name": "Low Contrast",
                "surface": ["#101010","#101010","#101010","#101010","#101010","#151515","#151515","#101010","#101010"],
                "accent": "#202020"
              }
            ]
            """);
        await File.WriteAllTextAsync(Path.Combine(sourceFolder, "feeds.json"), """
            [
              { "name": "Example Gaming", "url": "https://example.com/rss.xml", "group": "Media", "language": "es" },
              { "name": "Local Bad", "url": "http://127.0.0.1/rss.xml", "group": "Media", "language": "es" }
            ]
            """);
        await File.WriteAllTextAsync(Path.Combine(sourceFolder, "systems.json"), """
            [
              { "key": "neogeo", "displayName": "Neo Geo", "shortName": "NG", "raConsoleId": 27, "extensions": [".neo", ".zip"] },
              { "key": "nes", "displayName": "Fake NES Override", "shortName": "NES", "raConsoleId": 7, "extensions": [".nes"] }
            ]
            """);
        await File.WriteAllTextAsync(Path.Combine(sourceFolder, "i18n", "fr-FR.json"), """
            { "PluginSampleGreeting": "Bonjour LaunchLess" }
            """);

        var profileARoot = Path.Combine(tempRoot, "profile-a");
        var profileBRoot = Path.Combine(tempRoot, "profile-b");
        var storeA = new LibraryStore(Path.Combine(profileARoot, "library.db"));
        var storeB = new LibraryStore(Path.Combine(profileBRoot, "library.db"));
        await storeA.InitializeAsync();
        await storeB.InitializeAsync();
        Check(DatabaseMigrations.CurrentVersion >= 38, "Esquema SQLite migrado con soporte de plugins (>= 38)");

        var managerA = new PluginManagerService(storeA, pluginsRoot, profileARoot, new DpapiPluginSecretProtector());
        await managerA.InitializeAsync();
        var installed = await managerA.InstallFolderAsync(sourceFolder);
        Check(!installed.IsEnabled, "Plugin recién instalado comienza desactivado");

        await managerA.ApproveAndEnableAsync(installed.Id);
        Check(managerA.FindPlugin(installed.Id)?.IsEnabled == true, "Plugin activado tras aprobación en Perfil A");

        Check(AppearanceThemeCatalog.All.Any(t => t.Id == "plugin.com.example.decl-suite.ocean"), "Tema de plugin con buen contraste cargado");
        Check(!AppearanceThemeCatalog.All.Any(t => t.Id.Contains("bad-contrast", StringComparison.OrdinalIgnoreCase)), "Tema con contraste WCAG insuficiente descartado");
        Check(NewsFeedCatalog.All.Any(f => f.Url == "https://example.com/rss.xml"), "Feed RSS válido de plugin cargado");
        Check(!NewsFeedCatalog.All.Any(f => f.Url.Contains("127.0.0.1")), "Feed local inseguro descartado");
        Check(EmulationSystemCatalog.FindByKey("neogeo") is not null, "Sistema de emulación 'neogeo' aportado por plugin");
        Check(EmulationSystemCatalog.FindByKey("nes")?.DisplayName == "NES", "Plugin no puede sobrescribir sistema integrado 'nes'");
        Check(LocalizationService.Languages.Any(l => l.Code.Equals("fr-FR", StringComparison.OrdinalIgnoreCase)), "Idioma fr-FR registrado por plugin");

        var prevLang = LocalizationService.CurrentCode;
        try
        {
            LocalizationService.SetLanguage("fr-FR");
            Check(LocalizationService.TranslateKey("PluginSampleGreeting") == "Bonjour LaunchLess", "Traducción de paquete de idioma aplicada");
        }
        finally { LocalizationService.SetLanguage(prevLang); }

        var sampleGame = new Game(1, "Hades II", "Windows", "", "", "", null, "", false, false, 0, null, "",
            [new GameCopy(1, 1, "Steam", "1145350", "", "", "", 0, null)]);
        var actions = managerA.GetDeclarativeGameActions(sampleGame);
        Check(actions.Count == 1 && actions[0].TargetUri.AbsoluteUri == "https://example.com/wiki/Hades%20II?s=Steam",
            "Acción declarativa de juego expande placeholders de forma segura");

        var managerB = new PluginManagerService(storeB, pluginsRoot, profileBRoot, new DpapiPluginSecretProtector());
        await managerB.InitializeAsync();
        Check(managerB.FindPlugin(installed.Id) is { IsEnabled: false }, "Perfil B ve el plugin compartido pero desactivado por defecto");

        await File.WriteAllTextAsync(Path.Combine(sourceFolder, "plugin.json"), """
            {
              "schemaVersion": 1,
              "id": "com.example.decl-suite",
              "name": "Declarative Suite",
              "version": "1.1.0",
              "apiVersion": "1.0",
              "kind": "declarative",
              "author": "Tester",
              "description": "Ahora pide lectura de biblioteca.",
              "permissions": { "library": "read" }
            }
            """);
        var upgraded = await managerA.InstallFolderAsync(sourceFolder);
        Check(!upgraded.IsEnabled && upgraded.EffectiveHealth == PluginHealthState.NeedsApproval,
            "Actualización con nuevos permisos exige re-aprobación");

        await managerA.UninstallAsync(installed.Id);
        Check(EmulationSystemCatalog.FindByKey("neogeo") is null, "Desinstalar plugin limpia sus contribuciones declarativas");
    }

    private static async Task CheckPluginSecretsSafeModeAndQuarantineAsync(string tempRoot)
    {
        var secrets = new PluginSecretStore(Path.Combine(tempRoot, "secrets"), new DpapiPluginSecretProtector());
        await secrets.SetSecretAsync("com.example.sec", "apiKey", "super-secret-value-123");
        Check(await secrets.GetSecretAsync("com.example.sec", "apiKey") == "super-secret-value-123", "Secreto de plugin cifrado y leído con DPAPI");
        await secrets.RemoveAllForPluginAsync("com.example.sec");
        Check(await secrets.GetSecretAsync("com.example.sec", "apiKey") is null, "Secretos de plugin eliminados correctamente");

        var sentinelRoot = Path.Combine(tempRoot, "sentinel");
        var sentinel1 = new PluginStartupSentinel(sentinelRoot);
        Check(!sentinel1.CheckPreviousCrashAndArm(["com.example.code"], forceNoPlugins: false), "Primer arranque arma sentinel sin modo seguro");
        var sentinel2 = new PluginStartupSentinel(sentinelRoot);
        Check(sentinel2.CheckPreviousCrashAndArm(["com.example.code"], forceNoPlugins: false) && sentinel2.SafeModeTriggered,
            "Arranque tras cierre inesperado activa modo seguro de plugins");

        var profileRoot = Path.Combine(tempRoot, "quarantine-profile");
        var store = new LibraryStore(Path.Combine(profileRoot, "library.db"));
        await store.InitializeAsync();
        var pluginsRoot = Path.Combine(tempRoot, "quarantine-plugins");
        var pkgDir = Path.Combine(pluginsRoot, "com.example.flaky");
        Directory.CreateDirectory(pkgDir);
        await File.WriteAllTextAsync(Path.Combine(pkgDir, "plugin.json"), """
            {
              "schemaVersion": 1,
              "id": "com.example.flaky",
              "name": "Flaky Plugin",
              "version": "1.0.0",
              "apiVersion": "1.0",
              "kind": "declarative",
              "author": "Tester",
              "description": "Plugin para probar cuarentena."
            }
            """);
        var manager = new PluginManagerService(store, pluginsRoot, profileRoot, new DpapiPluginSecretProtector());
        await manager.InitializeAsync();
        await manager.ApproveAndEnableAsync("com.example.flaky");
        await manager.RecordRuntimeFailureAsync("com.example.flaky", "Timeout 1");
        Check(manager.FindPlugin("com.example.flaky")?.EffectiveHealth == PluginHealthState.Faulted, "Primer fallo marca estado Faulted");
        await manager.RecordRuntimeFailureAsync("com.example.flaky", "Timeout 2");
        await manager.RecordRuntimeFailureAsync("com.example.flaky", "Timeout 3");
        var quarantined = manager.FindPlugin("com.example.flaky");
        Check(quarantined is { IsEnabled: false, EffectiveHealth: PluginHealthState.Quarantined }, "Tres fallos consecutivos envían el plugin a cuarentena");

        var report = AppDiagnosticsLog.ExportReport("0.16.0");
        Check(report.Contains("com.example.flaky", StringComparison.Ordinal) && report.Contains("Quarantined", StringComparison.Ordinal),
            "El informe de diagnóstico incluye el estado sanitizado de plugins");
    }

    private static async Task CheckPluginNetworkPolicyAsync()
    {
        using var client = new HttpClient(new PluginNetworkPolicyHandler(["api.allowed.test"]));
        var httpBlocked = false;
        try { await client.GetAsync("http://api.allowed.test/data"); }
        catch (InvalidOperationException) { httpBlocked = true; }
        Check(httpBlocked, "Política de red bloquea peticiones HTTP sin cifrar");

        var hostBlocked = false;
        try { await client.GetAsync("https://evil.example.com/data"); }
        catch (UnauthorizedAccessException) { hostBlocked = true; }
        Check(hostBlocked, "Política de red bloquea hosts fuera de permissions.networkHosts");
    }

    private static async Task CheckPluginBackupAndPortableAsync(string tempRoot)
    {
        // 1. Backup restore must disable PluginStates and scrub secret-like PluginSettings.
        var srcProfile = Path.Combine(tempRoot, "backup-src");
        var dstProfile = Path.Combine(tempRoot, "backup-dst");
        var srcStore = new LibraryStore(Path.Combine(srcProfile, "library.db"));
        var dstStore = new LibraryStore(Path.Combine(dstProfile, "library.db"));
        await srcStore.InitializeAsync();
        await dstStore.InitializeAsync();

        await srcStore.SavePluginStateAsync(new StoredPluginState(
            "com.example.backup-test", true, "1.0.0", "{\"kind\":\"DotNet\"}", PluginHealthState.Ready, 0, null, DateTimeOffset.UtcNow));
        await srcStore.SavePluginSettingsAsync("com.example.backup-test", new Dictionary<string, string>
        {
            ["theme"] = "dark",
            ["userApiKey"] = "must-be-scrubbed"
        });

        var backupPath = Path.Combine(tempRoot, "library.llbackup");
        await new LibraryBackupService(srcStore).ExportAsync(backupPath);
        await new LibraryBackupService(dstStore).RestoreReplaceAsync(backupPath);

        var restoredState = await dstStore.GetPluginStateAsync("com.example.backup-test");
        Check(restoredState is { IsEnabled: false, HealthState: PluginHealthState.Disabled },
            "Restaurar .llbackup desactiva los plugins automáticamente");
        var restoredSettings = await dstStore.GetPluginSettingsAsync("com.example.backup-test");
        Check(restoredSettings.GetValueOrDefault("theme") == "dark" && !restoredSettings.ContainsKey("userApiKey"),
            "Restaurar .llbackup conserva ajustes planos y purga claves tipo secreto");

        // 2. Portable copy includes installed Plugins folder without copying secrets.
        var fakeProgram = Path.Combine(tempRoot, "fake-program");
        Directory.CreateDirectory(Path.Combine(fakeProgram, "engines"));
        await File.WriteAllTextAsync(Path.Combine(fakeProgram, "LaunchLess.exe"), "stub");
        await File.WriteAllTextAsync(Path.Combine(fakeProgram, "SDL3.dll"), "stub");
        await File.WriteAllTextAsync(Path.Combine(fakeProgram, "engines", "legendary.exe"), "stub");
        await File.WriteAllTextAsync(Path.Combine(fakeProgram, "engines", "gogdl.exe"), "stub");
        await File.WriteAllTextAsync(Path.Combine(fakeProgram, "engines", "nile.exe"), "stub");

        var appRoot = Path.Combine(tempRoot, "portable-src-app");
        var profiles = new ProfileDirectory(appRoot, pooling: false);
        await profiles.InitializeAsync();
        var pluginFolder = Path.Combine(appRoot, "Plugins", "com.example.portable");
        Directory.CreateDirectory(pluginFolder);
        await File.WriteAllTextAsync(Path.Combine(pluginFolder, "plugin.json"), """{"id":"com.example.portable"}""");

        var portableOutParent = Path.Combine(tempRoot, "portable-out");
        Directory.CreateDirectory(portableOutParent);
        var created = await PortableLibraryCopy.CreateAsync(fakeProgram, portableOutParent, profiles, archive: false, CancellationToken.None);
        Check(File.Exists(Path.Combine(created, "Data", "Plugins", "com.example.portable", "plugin.json")),
            "La copia portátil incluye la carpeta Plugins");
        Check(!Directory.Exists(Path.Combine(created, "Data", "PluginSecrets")),
            "La copia portátil nunca incluye secretos DPAPI de plugins");
    }

    private static async Task CheckPluginHostEndToEndAsync(string tempRoot, string? hostExeOverride, string? samplePluginDllOverride)
    {
        var hostExe = !string.IsNullOrWhiteSpace(hostExeOverride)
            ? Path.GetFullPath(hostExeOverride)
            : ResolveDefaultHostExe();
        var sampleDll = !string.IsNullOrWhiteSpace(samplePluginDllOverride)
            ? Path.GetFullPath(samplePluginDllOverride)
            : ResolveDefaultSamplePluginDll();

        Check(File.Exists(hostExe), $"Ejecutable LaunchLess.exe localizado para host E2E ({hostExe})");
        Check(File.Exists(sampleDll), $"DLL de SamplePlugin compilada localizada ({sampleDll})");

        var profileRoot = Path.Combine(tempRoot, "e2e-profile");
        var pluginsRoot = Path.Combine(tempRoot, "e2e-plugins");
        var store = new LibraryStore(Path.Combine(profileRoot, "library.db"));
        await store.InitializeAsync();
        var dummyExe = Path.Combine(tempRoot, "hollow.exe");
        await File.WriteAllTextAsync(dummyExe, "stub");
        var existingGameId = await store.SaveGameAsync(new GameDraft("Hollow Knight", "Windows", dummyExe, "", tempRoot, null, "", ""));

        var notifications = new InAppNotificationCenter();
        var launcher = new GameLaunchService(store);
        await using var coordinator = new PluginRuntimeCoordinator(
            store, pluginsRoot, profileRoot, "0.16.0", launcher, notifications, hostExecutablePath: hostExe);
        await coordinator.InitializeAsync();
        Check(!coordinator.Host.IsRunning, "Sin plugins de código activos, el proceso auxiliar no se arranca (coste cero)");

        // Stage a real compiled .NET plugin folder and install it via PluginManagerService.
        var stagingSrc = Path.Combine(tempRoot, "sample-dotnet-src");
        Directory.CreateDirectory(stagingSrc);
        File.Copy(sampleDll, Path.Combine(stagingSrc, "LaunchLess.SamplePlugin.dll"));
        var depsPath = Path.ChangeExtension(sampleDll, ".deps.json");
        if (File.Exists(depsPath))
            File.Copy(depsPath, Path.Combine(stagingSrc, "LaunchLess.SamplePlugin.deps.json"));
        await File.WriteAllTextAsync(Path.Combine(stagingSrc, "plugin.json"), """
            {
              "schemaVersion": 1,
              "id": "com.example.sample-dotnet",
              "name": "Sample .NET Plugin",
              "version": "1.0.0",
              "apiVersion": "1.0",
              "kind": "dotnet",
              "author": "LaunchLess Tests",
              "description": "Plugin .NET E2E con todas las interfaces.",
              "entryAssembly": "LaunchLess.SamplePlugin.dll",
              "entryType": "LaunchLess.SamplePlugin.SamplePluginEntry",
              "capabilities": [
                "lifecycle.hooks", "game.actions", "metadata.provider",
                "offers.provider", "achievements.provider", "friends.source",
                "library.provider", "notifications.publish"
              ],
              "permissions": {
                "library": "writeCopies",
                "launch": ["observe", "preLaunch", "postSession"],
                "networkHosts": ["api.example.com"],
                "notifications": true,
                "secrets": true
              }
            }
            """);

        var installed = await coordinator.Manager.InstallFolderAsync(stagingSrc);
        await coordinator.Manager.SaveSettingsAsync(installed.Id, new Dictionary<string, string> { ["mode"] = "e2e" });
        await coordinator.Manager.ApproveAndEnableAsync(installed.Id);
        await coordinator.SyncRuntimeAsync();

        Check(coordinator.Host.IsRunning && await coordinator.Host.PingAsync(),
            "Proceso auxiliar --plugin-host arrancado y responde ping por Named Pipe");

        // Verify host callbacks executed during InitializeAsync.
        var initMarker = Path.Combine(AppDataPaths.PluginDataRootFor(profileRoot, installed.Id), "init.txt");
        var markerContent = File.Exists(initMarker) ? await File.ReadAllTextAsync(initMarker) : "<missing>";
        var pluginError = coordinator.Manager.FindPlugin(installed.Id)?.State?.LastError ?? "<none>";
        Check(File.Exists(initMarker) && markerContent.Contains("token=ok-from-worker;games=1;setting=e2e", StringComparison.Ordinal),
            $"Callbacks de secretos DPAPI, biblioteca y ajustes funcionan por Named Pipe (marker={markerContent}; err={pluginError})");
        Check(notifications.Pending >= 1, "Callback host.notify publica aviso en InAppNotificationCenter");

        // Verify Game Actions (code plugin).
        var targetGame = (await store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId))[0];
        var gameActions = await coordinator.GetGameActionsAsync(targetGame);
        Check(gameActions.Any(a => a.ActionId == "sample-ping" && !a.IsDeclarative), "IGameActionPlugin devuelve acciones dinámicas");
        var pingAction = gameActions.First(a => a.ActionId == "sample-ping");
        var actionRes = await coordinator.ExecuteGameActionAsync(pingAction, targetGame);
        Check(actionRes.Succeeded && actionRes.Message?.Contains("Hollow Knight", StringComparison.Ordinal) == true,
            "IGameActionPlugin ejecuta acción sobre el juego");

        // Verify Metadata provider adapter + GameMetadataService integration.
        var metaProviders = coordinator.GetMetadataProviders();
        Check(metaProviders.Count == 1 && metaProviders[0].Name == "Sample Store", "IPluginMetadataProvider registrado");
        var searchResults = await metaProviders[0].SearchAsync(new MetadataSearchQuery("Hollow Knight"));
        Check(searchResults.Count == 1 && searchResults[0].Provider == "plugin:com.example.sample-dotnet",
            "IPluginMetadataProvider busca candidatos vía IPC");
        var details = await metaProviders[0].GetDetailsAsync(searchResults[0].ExternalId);
        Check(details.Fields[GameMetadataField.Developers] == "Sample Studio", "IPluginMetadataProvider devuelve detalles");

        // Verify Offers provider adapter.
        var offerProviders = coordinator.GetOffersProviders();
        Check(offerProviders.Count == 1, "IPluginOffersProvider registrado");
        var offerBatch = await offerProviders[0].FetchAsync(new GameOffersRequest("ES", new HashSet<string>(), null));
        Check(offerBatch.State == OfferProviderState.Ready && offerBatch.Offers.Count == 1 && offerBatch.Offers[0].DiscountPercent == 50,
            "IPluginOffersProvider devuelve ofertas normalizadas vía IPC");

        // Verify Achievements provider adapter.
        var achProviders = coordinator.GetAchievementProviders();
        Check(achProviders.Count == 1, "IPluginAchievementProvider registrado");
        var achCtx = new AchievementSyncContext(
            new AchievementTarget(achProviders[0].Provider, "title-1", "scope-1", Title: "Hollow Knight"),
            new AchievementAccount(achProviders[0].Provider, "acc-1", "Jugador"),
            1, 1);
        var achCatalog = await achProviders[0].ReadCatalogAsync(achCtx, CancellationToken.None);
        var achProgress = await achProviders[0].ReadProgressAsync(achCtx, achCatalog, CancellationToken.None);
        Check(achCatalog.Definitions.Count == 2 && achProgress.States.Count(s => s.State == "Unlocked") == 1,
            "IPluginAchievementProvider devuelve catálogo y progreso vía IPC");

        // Verify Friends source adapter.
        var friendSources = coordinator.GetFriendSources();
        Check(friendSources.Count == 1, "IPluginFriendSource registrado");
        var friendRes = await friendSources[0].ReadAsync(FriendReadMode.Full, [], CancellationToken.None);
        Check(friendRes.State == FriendListState.Complete && friendRes.Friends.Count == 1 && friendRes.Presence[0].Availability == FriendAvailability.Playing,
            "IPluginFriendSource devuelve amigos en modo solo lectura vía IPC");

        // Verify Phase 5 Library provider import + registry + retention on uninstall!
        Check(coordinator.HasLibraryProvider(installed.Id), "IPluginLibraryProvider detectado con permiso writeCopies");
        Check(ConnectionProviderRegistry.Find("plugin:com.example.sample-dotnet")?.Name == "Sample Store",
            "ConnectionProviderRegistry expone el proveedor de biblioteca del plugin");
        Check(GameCopy.StoreLabel("plugin:com.example.sample-dotnet") == "Sample Store",
            "GameCopy.StoreLabel resuelve el nombre legible del proveedor de plugin");

        var importReport = await coordinator.SyncLibraryProviderAsync(installed.Id);
        Check(importReport.Added == 2 && importReport.Total == 2, "Sincronización de biblioteca de plugin importa 2 juegos");
        var secondReport = await coordinator.SyncLibraryProviderAsync(installed.Id);
        Check(secondReport.Added == 0 && secondReport.Updated == 2, "Sincronización repetida reconcilia copias sin duplicar");

        // Verify Restart Manager shutdown protocol on the live out-of-process plugin host.
        var hostPid = coordinator.Host.HostProcessId;
        Check(hostPid is > 0, "El proceso auxiliar expone su PID mientras está activo");
        var hostWindow = FindTopLevelWindowForProcess(hostPid!.Value);
        Check(hostWindow != IntPtr.Zero && !IsWindowVisibleNative(hostWindow),
            "El proceso auxiliar expone una ventana oculta de nivel superior para Windows Restart Manager");
        var queryResult = SendMessageNative(hostWindow, 0x0011 /* WM_QUERYENDSESSION */, IntPtr.Zero, new IntPtr(1));
        Check(queryResult == new IntPtr(1),
            "El proceso auxiliar acepta WM_QUERYENDSESSION (ENDSESSION_CLOSEAPP) del instalador");

        // Verify 3-strike error handling -> Quarantined without crashing host or parent.
        var crashAction = gameActions.First(a => a.ActionId == "sample-crash");
        for (var i = 0; i < 3; i++)
            _ = await coordinator.ExecuteGameActionAsync(crashAction, targetGame);
        await coordinator.SyncRuntimeAsync();
        Check(coordinator.Manager.FindPlugin(installed.Id) is { IsEnabled: false, EffectiveHealth: PluginHealthState.Quarantined },
            "3 errores de ejecución reales envían el plugin .NET a cuarentena sin tumbar LaunchLess");
        Check(!coordinator.Host.IsRunning, "El proceso auxiliar se detiene automáticamente al quedar 0 plugins .NET activos");

        // Re-enable briefly and verify real Windows Restart Manager graceful RmShutdown(flags: 0)
        // cleanly terminates the plugin host process with exit code 0 (exact Inno Setup flow).
        await coordinator.Manager.ApproveAndEnableAsync(installed.Id);
        await coordinator.SyncRuntimeAsync();
        var rmHostPid = coordinator.Host.HostProcessId;
        Check(rmHostPid is > 0, "El proceso auxiliar vuelve a arrancar al reactivar el plugin .NET");
        var rmHostWindow = FindTopLevelWindowForProcess(rmHostPid!.Value);
        Check(rmHostWindow != IntPtr.Zero, "Ventana de Restart Manager disponible tras reactivar el plugin");
        using (var rmProc = System.Diagnostics.Process.GetProcessById(rmHostPid.Value))
        {
            var procHandle = rmProc.Handle;
            var rmStatus = TryGracefulRestartManagerShutdown(rmProc);
            var exited = rmProc.WaitForExit(4000);
            var gotExitCode = exited && GetExitCodeProcessNative(procHandle, out var exitCode) && exitCode == 0;
            Check(rmStatus == 0 && exited && gotExitCode,
                $"Windows Restart Manager (RmShutdown sin forzar) cierra limpiamente el proceso auxiliar de plugins (rm={rmStatus}, exited={exited})");
        }

        // Verify uninstalling the library plugin preserves imported games and playtime!
        await coordinator.Manager.UninstallAsync(installed.Id);
        var gamesAfterUninstall = await store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
        Check(gamesAfterUninstall.Count == 3 && gamesAfterUninstall.Any(g => g.Title == "Sample Owned Game" && g.PlaytimeSeconds == 3600),
            "Desinstalar plugin de biblioteca conserva juegos importados y horas jugadas");
        Check(existingGameId > 0, "Juego previo intacto tras ciclo completo de plugins");
    }

    private static string? FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LaunchLess.slnx")))
                return dir.FullName;
        }
        return null;
    }

    private static string ResolveDefaultHostExe()
    {
        var resolved = PluginHostClient.ResolveDefaultHostExecutablePath();
        if (File.Exists(resolved)) return resolved;
        var repoRoot = FindRepoRoot() ?? AppContext.BaseDirectory;
        return Path.Combine(repoRoot, "src", "LaunchLess.PluginHost", "bin", "Release", "net10.0", "LaunchLess.PluginHost.exe");
    }

    private static string ResolveDefaultSamplePluginDll()
    {
        var repoRoot = FindRepoRoot() ?? AppContext.BaseDirectory;
        foreach (var cfg in new[] { "Release", "Debug" })
        {
            var candidate = Path.Combine(repoRoot, "tests", "LaunchLess.SamplePlugin", "bin", cfg, "net10.0", "LaunchLess.SamplePlugin.dll");
            if (File.Exists(candidate)) return candidate;
        }
        return Path.Combine(repoRoot, "tests", "LaunchLess.SamplePlugin", "bin", "Release", "net10.0", "LaunchLess.SamplePlugin.dll");
    }

    private static void CheckPluginDialogsConstruct()
    {
        var manifest = new PluginManifest(
            1, "com.example.ui", "UI Test Plugin", "1.0.0", "1.0", PluginKind.DotNet, "Tester", "Prueba de diálogos.",
            Permissions: new PluginPermissions(Library: "read", NetworkHosts: ["api.example.com"], Notifications: true, Secrets: true),
            Contributions: new PluginContributions(SettingsSchema:
            [
                new PluginSettingField("enabledFlag", "Activar modo", "bool", DefaultValue: "true"),
                new PluginSettingField("apiKey", "Clave API", "secret"),
                new PluginSettingField("mode", "Modo", "select", Options: [new("a", "Opción A"), new("b", "Opción B")])
            ]));

        var permDialog = new PluginPermissionDialog(null, manifest, inspectionOnly: false);
        Check(permDialog.Title.Contains("UI Test Plugin", StringComparison.Ordinal), "PluginPermissionDialog se construye con el tema de LaunchLess");

        var settingsDialog = new PluginSettingsDialog(null, manifest, new Dictionary<string, string> { ["enabledFlag"] = "true" }, new HashSet<string> { "apiKey" });
        Check(settingsDialog.Title.Contains("UI Test Plugin", StringComparison.Ordinal), "PluginSettingsDialog se construye dinámicamente desde settingsSchema");
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    private static IntPtr FindTopLevelWindowForProcess(int pid)
    {
        var found = IntPtr.Zero;
        EnumWindowsNative((hwnd, _) =>
        {
            GetWindowThreadProcessIdNative(hwnd, out var windowPid);
            if (windowPid == (uint)pid)
            {
                var title = new System.Text.StringBuilder(128);
                _ = GetWindowTextNative(hwnd, title, title.Capacity);
                if (string.Equals(title.ToString(), "LaunchLess Plugin Host", StringComparison.Ordinal))
                {
                    found = hwnd;
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static uint TryGracefulRestartManagerShutdown(System.Diagnostics.Process process)
    {
        var sessionKey = new System.Text.StringBuilder(64);
        var startErr = RmStartSession(out var sessionHandle, 0, sessionKey);
        if (startErr != 0) return startErr;
        try
        {
            var startFileTime = process.StartTime.ToFileTime();
            var uniqueProcess = new RmUniqueProcess
            {
                dwProcessId = process.Id,
                ProcessStartTime = new System.Runtime.InteropServices.ComTypes.FILETIME
                {
                    dwLowDateTime = (int)(startFileTime & 0xFFFFFFFF),
                    dwHighDateTime = (int)(startFileTime >> 32)
                }
            };
            var regErr = RmRegisterResources(sessionHandle, 0, null, 1, [uniqueProcess], 0, null);
            if (regErr != 0) return regErr;
            return RmShutdown(sessionHandle, 0 /* graceful, NOT RmForceShutdown */, IntPtr.Zero);
        }
        finally
        {
            _ = RmEndSession(sessionHandle);
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct RmUniqueProcess
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [System.Runtime.InteropServices.DllImport("rstrtmgr.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint RmStartSession(out uint pSessionHandle, int dwSessionFlags, System.Text.StringBuilder strSessionKey);

    [System.Runtime.InteropServices.DllImport("rstrtmgr.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint RmRegisterResources(
        uint pSessionHandle,
        uint nFiles,
        string[]? rgsFileNames,
        uint nApplications,
        [System.Runtime.InteropServices.In] RmUniqueProcess[]? rgApplications,
        uint nServices,
        string[]? rgsServiceNames);

    [System.Runtime.InteropServices.DllImport("rstrtmgr.dll")]
    private static extern uint RmShutdown(uint pSessionHandle, uint lActionFlags, IntPtr fnStatus);

    [System.Runtime.InteropServices.DllImport("rstrtmgr.dll")]
    private static extern uint RmEndSession(uint pSessionHandle);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "EnumWindows")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool EnumWindowsNative(EnumWindowsProc callback, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")]
    private static extern uint GetWindowThreadProcessIdNative(IntPtr hwnd, out uint processId);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetWindowTextNative(IntPtr hwnd, System.Text.StringBuilder lpString, int nMaxCount);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "IsWindowVisible")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool IsWindowVisibleNative(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "GetExitCodeProcess")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcessNative(IntPtr hProcess, out uint lpExitCode);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessageNative(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
}
