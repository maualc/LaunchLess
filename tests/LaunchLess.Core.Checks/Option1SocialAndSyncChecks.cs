using System.Net;
using System.Net.Http;
using System.Text;
using LaunchLess.Core.Platform;
using LaunchLess.Core.Services.Achievements;
using LaunchLess.Core.Services.Friends;
using LaunchLess.Core.Services.Steam;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Models.Friends;

internal static class Option1SocialAndSyncChecks
{
    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "launchless-opt1-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await CheckXboxAchievementProviderAsync();
            await CheckEaAchievementProviderAsync();
            await CheckUbisoftAchievementProviderAsync();

            await CheckXboxFriendSourceAsync(Path.Combine(root, "xbox-friends"));
            await CheckEaFriendSourceAsync();
            await CheckUbisoftFriendSourceAsync();
            await CheckRockstarFriendSourceAsync(Path.Combine(root, "rockstar-friends"));
            await CheckPlayStationFriendSourceAsync(Path.Combine(root, "psn-friends"));

            await CheckSteamFriendSourceAsync(Path.Combine(root, "steam-friends"));
            await CheckSteamLibraryComparisonAndFriendHistoryAsync(Path.Combine(root, "steam-compare"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static async Task CheckXboxAchievementProviderAsync()
    {
        var copy = new GameCopy(
            Id: 1,
            GameId: 1,
            Store: "Xbox",
            ExternalId: "xbox:123456",
            LaunchTarget: "",
            Arguments: "",
            WorkingDirectory: "",
            PlaytimeSeconds: 0,
            LastPlayedAtUtc: null,
            ProviderNamespace: "123456");

        // Missing session -> Authentication failure
        using (var http = CreateHttp(_ => new HttpResponseMessage(HttpStatusCode.OK)))
        using (var provider = new CoreXboxAchievementProvider(_ => Task.FromResult<CoreXboxSession?>(null), http))
        {
            Assert(provider.CanHandle(copy), "CoreXboxAchievementProvider should handle Xbox copies.");
            var authFailed = false;
            try { await provider.ReadAsync(copy); }
            catch (CoreAchievementProviderException ex) when (ex.Kind == AchievementSyncFailureKind.Authentication) { authFailed = true; }
            Assert(authFailed, "CoreXboxAchievementProvider should throw Authentication when session is missing.");
        }

        // Mocked HTTP success
        var session = new CoreXboxSession("2533274799999999", "TestSpartan", "uhs123", "xsts-token", DateTimeOffset.UtcNow.AddHours(2));
        using (var http = CreateHttp(req =>
        {
            Assert(req.RequestUri!.AbsoluteUri.Contains("achievements.xboxlive.com/users/xuid(2533274799999999)/achievements?titleId=123456", StringComparison.Ordinal),
                "Xbox achievements request URL mismatch.");
            return JsonResponse("""
                {
                  "achievements": [
                    {
                      "id": "1",
                      "name": "First Victory",
                      "description": "Win your first match.",
                      "lockedDescription": "Win a match.",
                      "isSecret": false,
                      "progressState": "Achieved",
                      "progression": { "timeUnlocked": "2025-05-01T12:00:00Z" },
                      "mediaAssets": [ { "type": "Icon", "url": "https://images.xboxlive.com/icon1.png" } ],
                      "rewards": [ { "type": "Gamerscore", "value": "25" } ],
                      "rarity": { "currentPercentage": 42.5 }
                    },
                    {
                      "id": "2",
                      "name": "Secret Ending",
                      "description": "Discover the secret.",
                      "lockedDescription": "Hidden",
                      "isSecret": true,
                      "progressState": "NotStarted"
                    }
                  ]
                }
                """);
        }))
        using (var provider = new CoreXboxAchievementProvider(_ => Task.FromResult<CoreXboxSession?>(session), http))
        {
            var snapshot = await provider.ReadAsync(copy);
            Assert(snapshot.Catalog.Definitions.Count == 2, "Xbox provider should parse 2 achievement definitions.");
            var first = snapshot.Catalog.Definitions.Single(d => d.ExternalId == "1");
            Assert(first.ScoreValue == 25 && first.ScoreUnit == "G", "Xbox provider should parse Gamerscore.");
            Assert(first.RarityPercent is > 42.4 and < 42.6, "Xbox provider should parse rarity percentage.");
            var firstState = snapshot.Progress.States.Single(s => s.ExternalId == "1");
            Assert(firstState.State == AchievementState.Unlocked && firstState.UnlockedAtUtc is not null, "Xbox unlocked state mismatch.");
            var secondState = snapshot.Progress.States.Single(s => s.ExternalId == "2");
            Assert(secondState.State == AchievementState.Locked, "Xbox locked state mismatch.");
        }
    }

    private static async Task CheckEaAchievementProviderAsync()
    {
        var copy = new GameCopy(
            Id: 2,
            GameId: 2,
            Store: "EA",
            ExternalId: "ea-game:mass-effect",
            LaunchTarget: "origin2://game/launch?offerIds=Origin.OFR.50.0001234&autoDownload=1",
            Arguments: "",
            WorkingDirectory: "",
            PlaytimeSeconds: 0,
            LastPlayedAtUtc: null);

        // Missing access -> Authentication failure
        using (var http = CreateHttp(_ => new HttpResponseMessage(HttpStatusCode.OK)))
        using (var provider = new CoreEaAchievementProvider(_ => Task.FromResult<CoreEaWebAccess?>(null), http))
        {
            Assert(provider.CanHandle(copy), "CoreEaAchievementProvider should handle EA copies.");
            var authFailed = false;
            try { await provider.ReadAsync(copy); }
            catch (CoreAchievementProviderException ex) when (ex.Kind == AchievementSyncFailureKind.Authentication) { authFailed = true; }
            Assert(authFailed, "CoreEaAchievementProvider should throw Authentication when access is missing.");
        }

        // Mocked HTTP success (identity + achievements)
        var access = new CoreEaWebAccess("100012345", "ea-token", DateTimeOffset.UtcNow.AddHours(1));
        using (var http = CreateHttp(req =>
        {
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            if (body.Contains("GetUserPlayer", StringComparison.Ordinal))
            {
                return JsonResponse("""{ "data": { "me": { "pd": "100012345", "player": { "pd": "100012345", "psd": "psd-999", "displayName": "Commander" } } } }""");
            }
            if (body.Contains("GetAchievements", StringComparison.Ordinal))
            {
                return JsonResponse("""
                    {
                      "data": {
                        "achievements": [
                          {
                            "id": "set-1",
                            "achievements": [
                              { "id": "ach-1", "name": "Spectre", "description": "Become a Spectre", "awardCount": 1, "date": "2024-08-10T18:30:00Z" },
                              { "id": "ach-2", "name": "Insanity", "description": "Finish on Insanity", "awardCount": 0 }
                            ]
                          }
                        ]
                      }
                    }
                    """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        using (var provider = new CoreEaAchievementProvider(_ => Task.FromResult<CoreEaWebAccess?>(access), http))
        {
            var snapshot = await provider.ReadAsync(copy);
            Assert(snapshot.Catalog.Definitions.Count == 2, "EA provider should parse 2 achievements.");
            Assert(snapshot.Progress.States.Count(s => s.State == AchievementState.Unlocked) == 1, "EA provider should have 1 unlocked achievement.");
        }
    }

    private static async Task CheckUbisoftAchievementProviderAsync()
    {
        var copy = new GameCopy(
            Id: 3,
            GameId: 3,
            Store: "Ubisoft",
            ExternalId: "uplay-space:space-ac-valhalla",
            LaunchTarget: "",
            Arguments: "",
            WorkingDirectory: "",
            PlaytimeSeconds: 0,
            LastPlayedAtUtc: null);

        // Missing session -> Authentication failure
        using (var http = CreateHttp(_ => new HttpResponseMessage(HttpStatusCode.OK)))
        using (var provider = new CoreUbisoftAchievementProvider(_ => Task.FromResult<CoreUbisoftWebSession?>(null), http))
        {
            Assert(provider.CanHandle(copy), "CoreUbisoftAchievementProvider should handle Ubisoft copies.");
            var authFailed = false;
            try { await provider.ReadAsync(copy); }
            catch (CoreAchievementProviderException ex) when (ex.Kind == AchievementSyncFailureKind.Authentication) { authFailed = true; }
            Assert(authFailed, "CoreUbisoftAchievementProvider should throw Authentication when session is missing.");
        }

        // Mocked HTTP success
        var session = new CoreUbisoftWebSession("ubi-user-1", "Eivor", "web-ticket", "web-sid", ExpiresAtUtc: DateTimeOffset.UtcNow.AddHours(2));
        using (var http = CreateHttp(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("/v3/profiles/sessions", StringComparison.Ordinal))
            {
                return JsonResponse("""{ "ticket": "desktop-ticket", "sessionId": "desktop-sid", "userId": "ubi-user-1", "nameOnPlatform": "Eivor" }""");
            }
            if (url.Contains("/entitlements", StringComparison.Ordinal))
            {
                return JsonResponse("""{ "entitlements": [ { "type": "game", "spaceId": "space-ac-valhalla", "productId": 5266, "accessLevel": "owned", "availability": "available" } ] }""");
            }
            if (url.Contains("/uplay/graphql", StringComparison.Ordinal))
            {
                return JsonResponse("""
                    {
                      "data": {
                        "game": {
                          "id": "game-1",
                          "name": "Assassin's Creed Valhalla",
                          "viewer": {
                            "meta": {
                              "id": "meta-1",
                              "achievements": {
                                "totalCount": 2,
                                "completedCount": 1,
                                "nodes": [
                                  {
                                    "id": "n1",
                                    "achievementId": "101",
                                    "title": "To England!",
                                    "description": "Leave Norway.",
                                    "icon": "https://static.ubisoft.com/ach1.png",
                                    "viewer": { "meta": { "id": "m1", "isCompleted": true, "completionDate": "2024-11-02T10:00:00Z" } }
                                  },
                                  {
                                    "id": "n2",
                                    "achievementId": "102",
                                    "title": "Builder",
                                    "description": "Reach settlement level 6.",
                                    "viewer": { "meta": { "id": "m2", "isCompleted": false } }
                                  }
                                ]
                              }
                            }
                          }
                        }
                      }
                    }
                    """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        using (var provider = new CoreUbisoftAchievementProvider(_ => Task.FromResult<CoreUbisoftWebSession?>(session), http))
        {
            var snapshot = await provider.ReadAsync(copy);
            Assert(snapshot.Catalog.Definitions.Count == 2, "Ubisoft provider should parse 2 achievements.");
            Assert(snapshot.Progress.States.Count(s => s.State == AchievementState.Unlocked) == 1, "Ubisoft provider should have 1 unlocked achievement.");
        }
    }

    private static async Task CheckXboxFriendSourceAsync(string root)
    {
        Directory.CreateDirectory(root);
        var store = new LibraryStore(Path.Combine(root, "library.db"));
        await store.InitializeAsync();
        var creds = new CoreFriendCredentialStore(store, new PlaintextTestSecretProtector());

        // NotConnected when no credentials
        using (var http = CreateHttp(_ => new HttpResponseMessage(HttpStatusCode.OK)))
        {
            var source = new CoreXboxFriendSource(creds, http);
            var result = await source.ReadAsync(FriendReadMode.Full, []);
            Assert(result.State == FriendListState.NotConnected, "Xbox friend source should return NotConnected when missing credentials.");
        }

        // NeedsReconnect on 401
        var session = new CoreXboxSession("2533274799999999", "Owner", "uhs1", "xsts1", DateTimeOffset.UtcNow.AddHours(1));
        using (var http = CreateHttp(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)))
        {
            var source = new CoreXboxFriendSource(_ => Task.FromResult<CoreXboxSession?>(session), http);
            var result = await source.ReadAsync(FriendReadMode.Full, []);
            Assert(result.State == FriendListState.NeedsReconnect, "Xbox friend source should return NeedsReconnect on 401.");
        }

        // Complete with Playing presence
        using (var http = CreateHttp(_ => JsonResponse("""
            {
              "people": [
                {
                  "xuid": "2533274700000001",
                  "modernGamertag": "Chief117",
                  "displayPicRaw": "https://images-eds-ssl.xboxlive.com/avatar.png",
                  "presenceState": "Online",
                  "presenceDetails": [
                    { "IsGame": true, "PresenceText": "Halo Infinite", "TitleId": "2043073184", "RichPresenceText": "Multiplayer", "Device": "WindowsOneCore" }
                  ]
                },
                {
                  "xuid": "2533274700000002",
                  "gamertag": "Arbiter",
                  "presenceState": "Offline",
                  "lastSeenDateTimeUtc": "2025-01-15T10:00:00Z"
                }
              ]
            }
            """)))
        {
            var source = new CoreXboxFriendSource(_ => Task.FromResult<CoreXboxSession?>(session), http);
            var result = await source.ReadAsync(FriendReadMode.Full, []);
            Assert(result.State == FriendListState.Complete && result.Friends.Count == 2, "Xbox friend source should return 2 friends.");
            var chief = result.Presence.Single(p => p.ExternalId == "2533274700000001");
            Assert(chief.Availability == FriendAvailability.Playing && chief.GameTitle == "Halo Infinite" && chief.Platform == "PC",
                "Xbox playing presence mismatch.");
        }
    }

    private static async Task CheckEaFriendSourceAsync()
    {
        // NotConnected
        using (var http = CreateHttp(_ => new HttpResponseMessage(HttpStatusCode.OK)))
        {
            var source = new CoreEaFriendSource(_ => Task.FromResult<CoreEaWebAccess?>(null), http);
            var result = await source.ReadAsync(FriendReadMode.Full, []);
            Assert(result.State == FriendListState.NotConnected, "EA friend source should return NotConnected.");
        }

        // NeedsReconnect on 401
        var access = new CoreEaWebAccess("100012345", "ea-token", DateTimeOffset.UtcNow.AddHours(1));
        using (var http = CreateHttp(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)))
        {
            var source = new CoreEaFriendSource(_ => Task.FromResult<CoreEaWebAccess?>(access), http);
            var result = await source.ReadAsync(FriendReadMode.Full, []);
            Assert(result.State == FriendListState.NeedsReconnect, "EA friend source should return NeedsReconnect on 401.");
        }

        // Complete
        using (var http = CreateHttp(_ => JsonResponse("""
            {
              "data": {
                "me": {
                  "pd": "100012345",
                  "friends": {
                    "items": [
                      {
                        "player": {
                          "pd": "200055555",
                          "displayName": "Garrus",
                          "avatar": { "medium": { "path": "https://avatars.ea.com/garrus.png" } }
                        },
                        "presence": { "availability": "INGAME", "gameTitle": "Apex Legends", "gameSlug": "apex-legends" }
                      }
                    ]
                  }
                }
              }
            }
            """)))
        {
            var source = new CoreEaFriendSource(_ => Task.FromResult<CoreEaWebAccess?>(access), http);
            var result = await source.ReadAsync(FriendReadMode.Full, []);
            Assert(result.State == FriendListState.Complete && result.Friends.Count == 1, "EA friend source should return 1 friend.");
            Assert(result.Presence[0].Availability == FriendAvailability.Playing && result.Presence[0].GameTitle == "Apex Legends",
                "EA playing presence mismatch.");
        }
    }

    private static async Task CheckUbisoftFriendSourceAsync()
    {
        // NotConnected
        using (var http = CreateHttp(_ => new HttpResponseMessage(HttpStatusCode.OK)))
        {
            var source = new CoreUbisoftFriendSource(_ => Task.FromResult<CoreUbisoftWebSession?>(null), http);
            var result = await source.ReadAsync(FriendReadMode.Full, []);
            Assert(result.State == FriendListState.NotConnected, "Ubisoft friend source should return NotConnected.");
        }

        // Complete with online status
        var session = new CoreUbisoftWebSession("ubi-owner-1", "Owner", "ticket-1", "sid-1", ExpiresAtUtc: DateTimeOffset.UtcNow.AddHours(2));
        using (var http = CreateHttp(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("/profiles/me/friends", StringComparison.Ordinal))
            {
                return JsonResponse("""
                    {
                      "friends": [
                        { "pid": "ubi-friend-1", "nameOnPlatform": "Ezio", "state": "Friends" }
                      ]
                    }
                    """);
            }
            if (url.Contains("/users/onlineStatuses", StringComparison.Ordinal))
            {
                return JsonResponse("""
                    {
                      "onlineStatuses": [
                        {
                          "userId": "ubi-friend-1",
                          "onlineStatus": "online",
                          "connections": [
                            { "applicationName": "Rainbow Six Siege", "spaceId": "r6-space", "platformType": "uplay" }
                          ]
                        }
                      ]
                    }
                    """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        {
            var source = new CoreUbisoftFriendSource(_ => Task.FromResult<CoreUbisoftWebSession?>(session), http);
            var result = await source.ReadAsync(FriendReadMode.Full, []);
            Assert(result.State == FriendListState.Complete && result.Friends.Count == 1, "Ubisoft friend source should return 1 friend.");
            Assert(result.Presence[0].Availability == FriendAvailability.Playing && result.Presence[0].GameTitle == "Rainbow Six Siege",
                "Ubisoft playing presence mismatch.");
        }
    }

    private static async Task CheckRockstarFriendSourceAsync(string root)
    {
        Directory.CreateDirectory(root);
        var store = new LibraryStore(Path.Combine(root, "library.db"));
        await store.InitializeAsync();
        var creds = new CoreFriendCredentialStore(store, new PlaintextTestSecretProtector());

        // NotConnected
        using (var http = CreateHttp(_ => new HttpResponseMessage(HttpStatusCode.OK)))
        {
            var source = new CoreRockstarFriendSource(creds, http);
            var result = await source.ReadAsync(FriendReadMode.Full, []);
            Assert(result.State == FriendListState.NotConnected, "Rockstar friend source should return NotConnected.");
        }

        // Complete via connections bearer token delegate
        var bearerToken = "eyJhbGciOiJIUzI1NiJ9.eyJyb2Nrc3RhcklkIjoiOTk5ODg4Iiwibmlja25hbWUiOiJBcnRodXIifQ.sig12345678901234567890";
        using (var http = CreateHttp(_ => JsonResponse("""
            {
              "status": true,
              "rockstarAccountList": {
                "totalFriends": 1,
                "rockstarAccounts": [
                  { "rockstarId": 12345678, "name": "Dutch", "isOnline": true, "currentGame": "Red Dead Redemption 2" }
                ]
              }
            }
            """)))
        {
            var source = new CoreRockstarFriendSource(creds, http, (_, _) => Task.FromResult<string?>(bearerToken));
            var result = await source.ReadAsync(FriendReadMode.Full, []);
            Assert(result.State == FriendListState.Complete && result.Friends.Count == 1, "Rockstar friend source should return 1 friend.");
            Assert(result.Presence[0].Availability == FriendAvailability.Playing && result.Presence[0].GameTitle == "Red Dead Redemption 2",
                "Rockstar playing presence mismatch.");
        }
    }

    private static async Task CheckPlayStationFriendSourceAsync(string root)
    {
        Directory.CreateDirectory(root);
        var store = new LibraryStore(Path.Combine(root, "library.db"));
        await store.InitializeAsync();
        var creds = new CoreFriendCredentialStore(store, new PlaintextTestSecretProtector());

        // NotConnected
        using (var http = CreateHttp(_ => new HttpResponseMessage(HttpStatusCode.OK)))
        {
            var source = new CorePlayStationFriendSource(creds, http);
            var result = await source.ReadAsync(FriendReadMode.Full, []);
            Assert(result.State == FriendListState.NotConnected, "PlayStation friend source should return NotConnected.");
        }

        // Expired refresh token -> NeedsReconnect
        await creds.SaveAsync(CoreFriendProviders.PlayStation, new CoreFriendCredential
        {
            AccountId = "1234567890",
            DisplayName = "Kratos",
            RefreshToken = "expired-refresh",
            RefreshExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(-1)
        });
        using (var http = CreateHttp(_ => new HttpResponseMessage(HttpStatusCode.OK)))
        {
            var source = new CorePlayStationFriendSource(creds, http);
            var result = await source.ReadAsync(FriendReadMode.Full, []);
            Assert(result.State == FriendListState.NeedsReconnect, "PlayStation friend source should return NeedsReconnect for expired refresh token.");
        }

        // Valid refresh token + mocked PSN endpoints -> Complete
        await creds.SaveAsync(CoreFriendProviders.PlayStation, new CoreFriendCredential
        {
            AccountId = "1234567890",
            DisplayName = "Kratos",
            RefreshToken = "valid-refresh",
            RefreshExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(30)
        });
        using (var http = CreateHttp(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("/oauth/token", StringComparison.Ordinal))
            {
                return JsonResponse("""{ "access_token": "psn-access", "refresh_token": "valid-refresh-2", "expires_in": 3600, "refresh_token_expires_in": 5184000 }""");
            }
            if (url.Contains("/me/friends", StringComparison.Ordinal))
            {
                return JsonResponse("""{ "friends": ["9876543210"] }""");
            }
            if (url.Contains("/profiles?accountIds=", StringComparison.Ordinal))
            {
                return JsonResponse("""{ "profiles": [ { "accountId": "9876543210", "onlineId": "Atreus", "avatars": [ { "size": "xl", "url": "https://psn.example/atreus.png" } ] } ] }""");
            }
            if (url.Contains("/basicPresences", StringComparison.Ordinal))
            {
                return JsonResponse("""
                    {
                      "basicPresences": [
                        {
                          "accountId": "9876543210",
                          "primaryPlatformInfo": { "onlineStatus": "online", "platform": "PS5" },
                          "gameTitleInfoList": [ { "titleName": "God of War Ragnarök", "npTitleId": "PPSA08329_00", "format": "PS5" } ]
                        }
                      ]
                    }
                    """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        {
            var source = new CorePlayStationFriendSource(creds, http);
            var result = await source.ReadAsync(FriendReadMode.Full, []);
            Assert(result.State == FriendListState.Complete && result.Friends.Count == 1, "PlayStation friend source should return 1 friend.");
            Assert(result.Friends[0].DisplayName == "Atreus", "PlayStation friend OnlineId mismatch.");
            Assert(result.Presence[0].Availability == FriendAvailability.Playing
                && result.Presence[0].GameTitle == "God of War Ragnarök"
                && result.Presence[0].Platform == "PS5",
                "PlayStation playing presence mismatch.");
        }
    }

    private static async Task CheckSteamLibraryComparisonAndFriendHistoryAsync(string root)
    {
        Directory.CreateDirectory(root);
        var store = new LibraryStore(Path.Combine(root, "library.db"));
        await store.InitializeAsync();
        var protector = new PlaintextTestSecretProtector();
        var creds = new CoreSteamCredentialStore(store, protector);

        const string ownerId = "76561198000000001";
        const string friendA = "76561198000000101";
        const string friendB = "76561198000000102";

        // Seed local Steam games: Hollow Knight (367520, 12.5h = 45000s) and Hades (1145360, 5.0h = 18000s)
        await store.UpsertSteamGamesAsync(
            [
                new SteamOwnedGame(367520, "Hollow Knight", 45_000, null),
                new SteamOwnedGame(1145360, "Hades", 18_000, null)
            ],
            ownerId);

        // Seed stored Steam friends
        await store.ApplyFriendListAsync(
            CoreFriendProviders.Steam,
            ownerId,
            [
                new FriendIdentity(CoreFriendProviders.Steam, friendA, "Alice"),
                new FriendIdentity(CoreFriendProviders.Steam, friendB, "Bob")
            ]);

        // 1. Without credentials -> CompareWithFriendAsync throws CoreSteamConnectionRequiredException
        using (var http = CreateHttp(_ => new HttpResponseMessage(HttpStatusCode.OK)))
        using (var api = new CoreSteamWebApiClient(http))
        {
            var service = new CoreSteamLibraryComparisonService(store, api, creds);
            var threw = false;
            try { await service.CompareWithFriendAsync(friendA); }
            catch (CoreSteamConnectionRequiredException) { threw = true; }
            Assert(threw, "CompareWithFriendAsync should require Steam credentials.");
        }

        // Save API credentials
        await creds.SaveAsync("0123456789ABCDEF0123456789ABCDEF", ownerId);

        // 2. CompareWithFriendAsync with shared (367520), only-you (1145360), only-friend (413150 Stardew Valley)
        using (var http = CreateHttp(req =>
        {
            var url = Uri.UnescapeDataString(req.RequestUri!.AbsoluteUri);
            if (url.Contains("GetOwnedGames", StringComparison.Ordinal) && url.Contains(friendA, StringComparison.Ordinal))
            {
                if (url.Contains("appids_filter", StringComparison.Ordinal))
                {
                    return JsonResponse("""
                        {
                          "response": {
                            "game_count": 2,
                            "games": [
                              { "appid": 367520, "playtime_forever": 1500 },
                              { "appid": 413150, "playtime_forever": 600 }
                            ]
                          }
                        }
                        """);
                }
                return JsonResponse("""
                    {
                      "response": {
                        "game_count": 2,
                        "games": [
                          { "appid": 367520, "name": "Hollow Knight" },
                          { "appid": 413150, "name": "Stardew Valley" }
                        ]
                      }
                    }
                    """);
            }
            if (url.Contains("GetOwnedGames", StringComparison.Ordinal) && url.Contains(friendB, StringComparison.Ordinal))
            {
                if (url.Contains("appids_filter", StringComparison.Ordinal))
                {
                    return JsonResponse("""
                        {
                          "response": {
                            "game_count": 1,
                            "games": [
                              { "appid": 367520, "playtime_forever": 300 }
                            ]
                          }
                        }
                        """);
                }
                // Private library for Bob
                return JsonResponse("""{ "response": {} }""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        using (var api = new CoreSteamWebApiClient(http))
        {
            var service = new CoreSteamLibraryComparisonService(store, api, creds);

            var comparison = await service.CompareWithFriendAsync(friendA);
            Assert(!comparison.IsFriendLibraryPrivate, "Friend A library should be public.");
            Assert(comparison.FriendName == "Alice", "Friend A name should resolve from store.");
            Assert(comparison.SharedGames.Count == 1 && comparison.SharedGames[0].AppId == 367520, "Should find 1 shared game (Hollow Knight).");
            Assert(comparison.SharedGames[0].YourHours == 12.5 && comparison.SharedGames[0].FriendHours == 25.0,
                $"Shared hours math mismatch: yours={comparison.SharedGames[0].YourHours}, friend={comparison.SharedGames[0].FriendHours}.");
            Assert(comparison.OnlyYou.Count == 1 && comparison.OnlyYou[0].AppId == 1145360 && comparison.OnlyYou[0].YourHours == 5.0,
                "OnlyYou should contain Hades with 5.0 hours.");
            Assert(comparison.OnlyFriend.Count == 1 && comparison.OnlyFriend[0].AppId == 413150 && comparison.OnlyFriend[0].FriendHours == 10.0,
                "OnlyFriend should contain Stardew Valley with 10.0 hours.");

            // Private library check
            var privateComparison = await service.CompareWithFriendAsync(friendB);
            Assert(privateComparison.IsFriendLibraryPrivate && privateComparison.SharedGames.Count == 0 && privateComparison.OnlyYou.Count == 2,
                "Private friend library should report IsFriendLibraryPrivate=true and preserve OnlyYou.");

            // Per-game friend playtime history
            var localGames = await store.GetGamesAsync(string.Empty, "all", LibraryStore.AllCollectionsId);
            var hollowKnight = localGames.Single(g => g.Title == "Hollow Knight");
            var history = await service.GetFriendHistoryForGameAsync(hollowKnight);
            Assert(history.AppId == 367520 && history.CheckedCount == 2 && !history.HasMore, "Friend history metadata mismatch.");
            Assert(history.Entries.Count == 2, "Both Alice and Bob should appear in Hollow Knight history.");
            Assert(history.Entries[0].FriendName == "Alice" && history.Entries[0].MinutesPlayed == 1500 && history.Entries[0].HoursPlayed == 25.0,
                "Friend history should sort descending by playtime (Alice first).");
            Assert(history.Entries[1].FriendName == "Bob" && history.Entries[1].MinutesPlayed == 300 && history.Entries[1].HoursPlayed == 5.0,
                "Friend history second entry should be Bob with 5.0 hours.");
        }
    }

    private static async Task CheckSteamFriendSourceAsync(string path)
    {
        const string owner = "76561198000001001";
        const string friend = "76561198000001002";
        var store = new LibraryStore(path);
        await store.InitializeAsync();
        var credentials = new CoreSteamCredentialStore(store, new PlaintextTestSecretProtector());
        await credentials.SaveWebSessionAsync(new CoreSteamWebSession(owner, "Owner", "synthetic-web-session"));

        var hasApiList = false;
        using var http = CreateHttp(request => request.RequestUri!.AbsolutePath switch
        {
            "/ISteamUser/GetFriendList/v1/" when hasApiList =>
                JsonResponse($$$"""{"friendslist":{"friends":[{"steamid":"{{{friend}}}","relationship":"friend"}]}}"""),
            "/ISteamUser/GetFriendList/v1/" => JsonResponse("{}"),
            "/IFriendsListService/GetFriendsList/v1/" => JsonResponse("""{"response":{}}"""),
            "/IPlayerService/GetPlayerLinkDetails/v1/" => new HttpResponseMessage(HttpStatusCode.Forbidden),
            _ => throw new InvalidOperationException("Unexpected Steam API request.")
        });
        using var api = new CoreSteamWebApiClient(http);
        var declaredCount = 1;
        using var communityHttp = CreateHttp(request =>
        {
            Assert(request.RequestUri!.Host == "steamcommunity.com" && request.RequestUri.AbsolutePath == $"/profiles/{owner}/friends/",
                "The Community fallback should request the connected account's friend page.");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""
                    <script>var g_rgProfileData = {"steamid":"{{owner}}"};
                    var g_rgCounts = {"cFriends":{{declaredCount}},"success":1};</script>
                    <div id="friends_list">
                      <div class="selectable friend_block_v2 persona online" data-steamid="{{friend}}">
                        <div class="friend_block_content">Mario &amp; Luigi<br><span class="friend_small_text"></span></div>
                      </div>
                    </div>
                    """, Encoding.UTF8, "text/html")
            };
        });
        var source = new CoreSteamFriendSource(api, credentials)
        {
            Community = new CoreSteamCommunityFriendsClient(communityHttp)
        };
        var fallback = await source.ReadAsync(FriendReadMode.Full, []);
        Assert(fallback.State == FriendListState.Complete && fallback.Friends.Single().DisplayName == "Mario & Luigi",
            "An incomplete Steam Web API response should fall back to the full Community friend list.");

        declaredCount = 2;
        var incomplete = await source.ReadAsync(FriendReadMode.Full, []);
        Assert(incomplete.State != FriendListState.Complete, "A partial Community page must not replace the saved friend list.");

        hasApiList = true;
        var listWithoutProfiles = await source.ReadAsync(FriendReadMode.Full, []);
        Assert(listWithoutProfiles.State == FriendListState.Complete && listWithoutProfiles.Friends.Single().ExternalId == friend,
            "A Steam profile lookup error must not discard a confirmed friend list.");
    }

    private static HttpClient CreateHttp(Func<HttpRequestMessage, HttpResponseMessage> responder) =>
        new(new DelegateHttpMessageHandler(responder));

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException("Option1SocialAndSyncChecks failed: " + message);
    }

    private sealed class DelegateHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class PlaintextTestSecretProtector : ISecretProtector
    {
        public string BackendName => "TestPlaintext";
        public bool IsHardwareBacked => false;
        public Task<byte[]> ProtectAsync(ReadOnlyMemory<byte> plaintext, string scope, CancellationToken ct = default) => Task.FromResult(plaintext.ToArray());
        public Task<byte[]> UnprotectAsync(ReadOnlyMemory<byte> ciphertext, string scope, CancellationToken ct = default) => Task.FromResult(ciphertext.ToArray());
    }
}
