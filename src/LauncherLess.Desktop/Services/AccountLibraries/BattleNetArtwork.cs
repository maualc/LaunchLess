namespace LauncherLess.Desktop.Services.AccountLibraries;

internal sealed record BattleNetGameArtwork(
    string Cover, string? Background, string? Logo, IReadOnlyList<string> Screenshots);

internal static class BattleNetArtwork
{
    private const int CoverWidth = 600;
    private const int LogoWidth = 480;

    // Images from the publishers' sites and storefronts. Keep editions keyed by product code:
    // the account title ID is shared by some games, including Modern Warfare II and III.
    private static readonly IReadOnlyDictionary<string, BattleNetGameArtwork> ByProduct =
        new Dictionary<string, BattleNetGameArtwork>(StringComparer.OrdinalIgnoreCase)
        {
            ["bnet:WoW"] = new(
                BlizzardAsset("blta8f9a8e092360c6c/blt5b9630b991abc743/6939c64f5a1d2c822390a263/WoW_GameCard.png", CoverWidth),
                BattleNetAsset("fe4/e09d3a01538f92686e2d7e30dc89ee1e-prod-mobile-bg.jpg"),
                BlizzardAsset("blta8f9a8e092360c6c/blt83481be830451a94/61a6a97b0df21d7804454dbe/wow-logo.png", LogoWidth),
                [
                    BlizzardNewsAsset("cms/content_entry_media/N61YI7O9YRMK1755622002190.png"),
                    BlizzardNewsAsset("cms/content_entry_media/DWEE2RKS77K91755622000338.png"),
                    BlizzardNewsAsset("cms/content_entry_media/ZXFPBF8VPQ7M1755622002031.png"),
                ]),
            ["bnet:D3"] = new(
                BlizzardAsset("blta8f9a8e092360c6c/blt1315e30958e75426/61a50f460df21d7804454d88/diablo3.jpg", CoverWidth),
                BattleNetAsset("fad/6a06a79f8b1134a80d794dc24c9cd2d1-prod-mobile-bg.jpg"),
                BlizzardAsset("blta8f9a8e092360c6c/blta812d3f5cffc4d45/61a50f493d781a1034046a41/diablo3-logo.png", LogoWidth),
                [
                    BlizzardAsset("blt9c12f249ac15c7ec/bltf52e1676dfe58586/69635f20b1b0ff3567e3921b/media_gallery_1.jpeg"),
                    BlizzardAsset("blt9c12f249ac15c7ec/blt4346fb5f06d221dc/69635f625a1d2c2a9390a451/media_gallery_2.webp"),
                    BlizzardAsset("blt9c12f249ac15c7ec/blted965b89e4c5628b/69635f775491867bc950dd81/media_gallery_3.webp"),
                ]),
            ["bnet:S2"] = new(
                TwitchAsset("StarCraft%20II-285x380.jpg"),
                BattleNetAsset("fcd/ab0419d498190f5f2ccf69414265b70b-prod-mobile-bg.jpg"),
                null,
                [
                    BlizzardAsset("blt9c12f249ac15c7ec/blt0c06ce479ab7a95b/6964695cf4fa3f2f9e01a331/media_gallery_1.webp"),
                    BlizzardAsset("blt9c12f249ac15c7ec/blt85754d0ca72dc3cd/69646e210f2be21888ffc7bd/media_gallery_2.webp"),
                    BlizzardAsset("blt9c12f249ac15c7ec/blt2460407816f7caae/69646e86f4fa3f24ae01a335/media_gallery_3.webp"),
                ]),
            ["bnet:S1"] = new(
                TwitchAsset("StarCraft-285x380.jpg"),
                BattleNetAsset("fb2/eb1b3feb5cc03da2d05f3e9e88aaec2a-prod-mobile-bg.jpg"),
                null, []),
            ["bnet:WTCG"] = new(
                BlizzardAsset("blta8f9a8e092360c6c/blt56c77a9b628a7069/6aa5ae20dee88453efcbaccd/blizz_hs_nologo.png", CoverWidth),
                BattleNetAsset("fac/895ca992a21d9c960bd30f9738d7bfb8-prod-mobile-bg.jpg"),
                BlizzardAsset("blta8f9a8e092360c6c/blt603b9cf848efccaa/6227958ba6bb9250d3e44f9f/hearthstone-logo.png", LogoWidth),
                [
                    BlizzardAsset("bltc965041283bac56c/bltc00cd230921b60fe/651c749473d1919d4ab7f93a/basicheropowers.PNG"),
                    BlizzardAsset("bltc965041283bac56c/bltac63871526480863/651c7752b456564684fc3477/playpickhero.PNG"),
                ]),
            ["bnet:Hero"] = new(
                BlizzardAsset("blta8f9a8e092360c6c/blt2bde13d3d83cc207/6aa45af09b942e3f91f74572/blizz_hots_nologo.png", CoverWidth),
                BattleNetAsset("f88/9eaac80f3496502843198b092eb35b84-prod-mobile-bg.jpg"),
                BlizzardAsset("blta8f9a8e092360c6c/bltf838841f67259808/61a50fcb3d781a1034046a43/heroes-logo.png", LogoWidth),
                [
                    BlizzardAsset("blt9c12f249ac15c7ec/bltf7076d12de2b9ec1/69654b5954918637c050ddc5/media_gallery_1.webp"),
                    BlizzardAsset("blt9c12f249ac15c7ec/blt4995437e795a1b55/69654bb2549186838b50ddc9/media_gallery_2.webp"),
                    BlizzardAsset("blt9c12f249ac15c7ec/bltead633dba0048fba/69654c32826cf11e75cedf6f/media_gallery_3.webp"),
                ]),
            ["bnet:Pro"] = new(
                BlizzardAsset("blta8f9a8e092360c6c/bltdf9dd58b1d2893d5/6ac5243232e6024d7dc0e46c/blizz_ow_nologo.png", CoverWidth),
                SteamAsset("2357570/library_hero.jpg"),
                BlizzardAsset("blta8f9a8e092360c6c/blt356e8885177e1b70/69839b1b9fc491040b9a15f9/logo_ow_enUS.png", LogoWidth),
                [
                    SteamAsset("2357570/c48aa3d3379473f92df5f2665e1a28144900b1f8/ss_c48aa3d3379473f92df5f2665e1a28144900b1f8.1920x1080.jpg"),
                    SteamAsset("2357570/6cea8a8817ae0a8dd5198052ffeba742b1a90b8e/ss_6cea8a8817ae0a8dd5198052ffeba742b1a90b8e.1920x1080.jpg"),
                    SteamAsset("2357570/2830b5babd473e7e76fa522d4c1858386d3acfb1/ss_2830b5babd473e7e76fa522d4c1858386d3acfb1.1920x1080.jpg"),
                ]),
            ["bnet:VIPR"] = new(
                TwitchAsset("Call%20of%20Duty%3A%20Black%20Ops%204-285x380.jpg"),
                BattleNetAsset("5d/411c53766cdf6155fcc952f79f304b4a-prod-mobile-bg.jpg"),
                null, []),
            ["bnet:ODIN"] = new(
                BattleNetAsset("5e/294eb830c6db1959b3db3b4cbbcfe7fc-_Kronos-Bnet_Game-Card_Product_Vert-700x850.jpg"),
                BattleNetAsset("59/326ed260bc958ddd26713761683a4489-_Kronos-Bnet_Game-Shop_Background_Desktop-2280x910.jpg"),
                null,
                [
                    SteamAsset("2000950/ss_9cd9585e9eed5acb963d3462c594cfce341e6b64.1920x1080.jpg"),
                    SteamAsset("2000950/ss_aa043742143d678b18c27c6035c23ea8a1c26544.1920x1080.jpg"),
                    SteamAsset("2000950/ss_8cfeab83b903aeb2939481f4ed932aa01d879434.1920x1080.jpg"),
                ]),
            ["bnet:LAZR"] = new(
                BattleNetAsset("f/7e875975619de0671dc538c8d85ba550-Lazarus-Bnet_Placeholder-Card_Product_Vert-700x850-For_2020406-Corrected.jpg"),
                BattleNetAsset("f90/ca5641d89e0495fcd468350d298097d5-Lazarus-Bnet_Placeholder-Shop_Background_Desktop-2280x910-For_20200331.jpg"),
                null, []),
            ["bnet:ZEUS"] = new(
                TwitchAsset("Call%20of%20Duty%3A%20Black%20Ops%20Cold%20War-285x380.jpg"),
                SteamAsset("1985810/ss_0c583d1dabc814361085c1a796aee2baeb4ca425.1920x1080.jpg"),
                null,
                [
                    SteamAsset("1985810/ss_0c583d1dabc814361085c1a796aee2baeb4ca425.1920x1080.jpg"),
                    SteamAsset("1985810/ss_bba1a7eb49bac760ae4a9b2d9d111df49d5c8f59.1920x1080.jpg"),
                    SteamAsset("1985810/ss_200b4f2519eab2df8ced3cddce6b0fbf74a2b262.1920x1080.jpg"),
                ]),
            ["bnet:FORE"] = new(
                BattleNetAsset("6a/238445d222b2b650eec86a37e4c2ba67-CODVG_Reveal_Ultimate_Keyart_Textless-Bnet-Shop_Card_Product_Vert-700x850_02a.jpg"),
                BattleNetAsset("f94/d9d4f33efd0ed10acacf1d032479cd01-CODVG_Reveal_Standard_Keyart_Textless-Bnet-Shop_Background_Desktop-1600x680.jpg"),
                null,
                [
                    SteamAsset("1985820/ss_df7edcbe0c07342bc8b8e01114fdecd0a7266ed6.1920x1080.jpg"),
                    SteamAsset("1985820/ss_69dfc54a5f46d9ad06b7e41426a06db2a5ae7019.1920x1080.jpg"),
                    SteamAsset("1985820/ss_294f2f5928fb7eed2f739850129c09cb7500b8d4.1920x1080.jpg"),
                ]),
            ["bnet:AUKS"] = new(
                SteamAsset("3595230/03a32ef57a71955100af89dc40add1c4535fd813/capsule_616x353.jpg"),
                SteamAsset("3595230/library_hero.jpg"),
                null,
                [
                    SteamAsset("3595230/1c3624c55a8b7d6f49f9ffe7f8e4a2ac71aab0c6/ss_1c3624c55a8b7d6f49f9ffe7f8e4a2ac71aab0c6.1920x1080.jpg"),
                    SteamAsset("3595230/c06cc6508d956e43f97e08a6126f069364e14775/ss_c06cc6508d956e43f97e08a6126f069364e14775.1920x1080.jpg"),
                    SteamAsset("3595230/dd05935dce85d5d334b86609f9488113fc8aad30/ss_dd05935dce85d5d334b86609f9488113fc8aad30.1920x1080.jpg"),
                ]),
            ["bnet:PNTA"] = new(
                SteamAsset("3595270/862980706af9711b9c79ba4be6cb551d72f343a5/capsule_616x353.jpg"),
                SteamAsset("3595270/library_hero.jpg"),
                null,
                [
                    SteamAsset("3595270/8694e5cb8262343c867d8f8edb70526b19b49cf8/ss_8694e5cb8262343c867d8f8edb70526b19b49cf8.1920x1080.jpg"),
                    SteamAsset("3595270/757e49ee3ff2b6ebf60e479731d983cec47faa41/ss_757e49ee3ff2b6ebf60e479731d983cec47faa41.1920x1080.jpg"),
                    SteamAsset("3595270/f713211188a2a872d638089b2d959a337639e91a/ss_f713211188a2a872d638089b2d959a337639e91a.1920x1080.jpg"),
                ]),
            ["bnet:W3"] = new(
                BattleNetAsset("5f/3d885e4077747a04a646186a17607769-WC3R_2020_Orc_Art_Shop_Product_Page_Assets_prod-card-vert_TS03.jpg"),
                BattleNetAsset("faf/44004fe111706bac3ad1c9a5c7264d1f-WC3R_2020_Orc_Art_Shop_Product_Page_Assets_prod-full-bg_TS03.jpg"),
                BlizzardAsset("blta8f9a8e092360c6c/blt2b89eb70e1c846e1/6aa45bfa55641d1750f3574e/logo_w3r_enUS.png", LogoWidth),
                [
                    BlizzardAsset("blt9c12f249ac15c7ec/bltcca621d85f6612e3/6a976d7c4b66aa1c3291d0aa/media_1.png"),
                    BlizzardAsset("blt9c12f249ac15c7ec/blt258abfa733e4ac7f/6a978cb12c058027ef273c51/media_2.png"),
                    BlizzardAsset("blt9c12f249ac15c7ec/bltfdcc550b19fadf47/6a978d016cec0d5eb9b141a0/media_3.png"),
                ]),
            ["bnet:W1"] = new(
                TwitchAsset("Warcraft%3A%20Orcs%20%26%20Humans-285x380.jpg"),
                null,
                null, []),
            ["bnet:W2"] = new(
                TwitchAsset("Warcraft%20II%3A%20Tides%20of%20Darkness-285x380.jpg"),
                null,
                null, []),
            ["bnet:W1R"] = new(
                BlizzardAsset("blta8f9a8e092360c6c/bltef23deacbfc70dd3/671fd0f27c61fd5321468778/blizzard_game_card_background_wr.jpg", CoverWidth),
                null,
                BlizzardAsset("blta8f9a8e092360c6c/blt3fa8aaa0ba66f978/671fcc4bd3be08e5eb8e0ea9/blizzard_game_card_logo_wr.png", LogoWidth), []),
            ["bnet:W2R"] = new(
                BlizzardAsset("blta8f9a8e092360c6c/blt8d825cfe40ef2d21/671fd10ad32591ddef9e7606/blizzard_game_card_background_w2r.jpg", CoverWidth),
                null,
                BlizzardAsset("blta8f9a8e092360c6c/blt0a3e78d9d89e082e/671fcff95b3e2d7d64e5fa5b/blizzard_game_card_logo_w2r.png", LogoWidth), []),
            ["bnet:GRY"] = new(
                BlizzardAsset("blta8f9a8e092360c6c/blt6115d43ad158a9f8/625744845e831c436d424d79/gryphon-square.jpg", CoverWidth),
                null,
                BlizzardAsset("blta8f9a8e092360c6c/bltae01b9e2c8e9a168/64c96b0442011f61be393a24/Rumble_Logo_enus.png", LogoWidth),
                [
                    BlizzardAsset("blt7dfe5c83c8dfe10f/blt171f85b7b1b7bfce/626abda588d84e24b5018e0d/media_1_full.jpg"),
                    BlizzardAsset("blt7dfe5c83c8dfe10f/blt72a80d65d09dab94/626abda55e831c436d425025/media_2_full.jpg"),
                    BlizzardAsset("blt7dfe5c83c8dfe10f/bltbae102a511d37060/626abda50f303644adfe61d8/media_3_full.jpg"),
                ]),
            ["bnet:WLBY"] = new(
                SteamAsset("1378990/library_600x900.jpg"),
                SteamAsset("1378990/library_hero.jpg"),
                null,
                [
                    SteamAsset("1378990/ss_ca4b4d3b1dfc069e8742388d27cad924a19dc496.1920x1080.jpg"),
                    SteamAsset("1378990/ss_3fc14acc13ad8c417678215a63845a1974666a43.1920x1080.jpg"),
                    SteamAsset("1378990/ss_bc0142ce683958a73f7bcaac6563759e086aa543.1920x1080.jpg"),
                ]),
            ["bnet:OSI"] = new(
                BlizzardAsset("blta8f9a8e092360c6c/blt1298059569c9a31a/698cfb78a6d2354acbbbabd0/blizzard_game_card_background_garden.webp", CoverWidth),
                null,
                BlizzardAsset("blta8f9a8e092360c6c/blt4fdf5335bd7b436c/698cfb0f018a2885bc1fb7fa/blizzard_game_card_logo_garden_enus.webp", LogoWidth),
                [
                    BlizzardAsset("blt9c12f249ac15c7ec/blt8b24dfc6e7cf3533/6962c80db39c9b77a5dbf697/media_gallery_1.webp"),
                    BlizzardAsset("blt9c12f249ac15c7ec/blt13b33ff17c0adaba/6962c82d54918683a250dd73/media_gallery_2.webp"),
                    BlizzardAsset("blt9c12f249ac15c7ec/bltae2d2570531b908c/6962c8fe2575e106a84164f1/media_gallery_3.webp"),
                ]),
            ["bnet:D1"] = new(
                TwitchAsset("Diablo-285x380.jpg"),
                GogAsset("334a689a896068732499d7ed61564b07fadc6e369a581a53f810916ee425b7c0_bg_crop_1920x655.jpg"),
                GogAsset("86419818d059039da76927bb2a882028b0867c50cb38e6f9e83671212e0fee54_product_card_v2_logo_480x285.png"),
                [
                    GogAsset("2a351ec2315d2b082c120a1499434480758e56603d2cf21a93e544300c0f3829_product_card_v2_mobile_slider_639.jpg"),
                    GogAsset("22add21493ba1e2e0285b5abfe63da7aa8bb6a033def95fe859960b3c6562c60_product_card_v2_mobile_slider_639.jpg"),
                    GogAsset("5a0266b7ce9fb9b756141f1b6f2534a0c8c6f6907272134e376a60e02712bbb1_product_card_v2_mobile_slider_639.jpg"),
                ]),
            ["bnet:Fen"] = new(
                BlizzardAsset("blta8f9a8e092360c6c/blt188b25fde1f3b862/646e956fd2eeef10c769e6dc/diablo4.jpg", CoverWidth),
                SteamAsset("2344520/library_hero.jpg"),
                BlizzardAsset("blta8f9a8e092360c6c/bltdcabbc90bb16cf43/646e9589e089ea11086af575/diablo4-logo.png", LogoWidth),
                [
                    SteamAsset("2344520/8512b560be0ddef49cb0da366b7d2ddf5df18cab/ss_8512b560be0ddef49cb0da366b7d2ddf5df18cab.1920x1080.jpg"),
                    SteamAsset("2344520/24952fc1c8779c9a7a555c01489c76f9814f70a7/ss_24952fc1c8779c9a7a555c01489c76f9814f70a7.1920x1080.jpg"),
                    SteamAsset("2344520/7eda1d661ffde2750d56517e1a46406f340675e5/ss_7eda1d661ffde2750d56517e1a46406f340675e5.1920x1080.jpg"),
                ]),
            ["bnet:ANBS"] = new(
                BlizzardAsset("blta8f9a8e092360c6c/blt14732d868dcaaebd/6287cff46eb6de7d054a58c8/diablo-immortal.jpg", CoverWidth),
                BlizzardAsset("blt77f4425de611b362/bltb5cac524dcb261ae/611583c8c8163c2197c3c1f6/di_masthead_desktop-2600.jpg"),
                BlizzardAsset("blta8f9a8e092360c6c/blt337ca2914b0db3a6/6287d00854eada112e74b40b/diablo-immortal-logo.png", LogoWidth),
                [
                    BlizzardNewsAsset("cms/page_media/ZFEKB5LEFOXI1723848597836.png"),
                ]),
            ["bnet:RTRO"] = new(
                BlizzardNewsAsset("cms/blog_header/6k/6KTTLS9D8F971611938683175.jpg"),
                null,
                BlizzardAsset("blt72f16e066f85e164/bltcf5d14052511bbf7/6324d18c5f39a30d9cedbcfd/blizzard-arcade-logo.png", LogoWidth), []),
            ["bnet:ARIS"] = new(
                SteamAsset("3017860/library_600x900.jpg"),
                SteamAsset("3017860/library_hero.jpg"),
                null,
                [
                    SteamAsset("3017860/ss_ba66d42e3d1ea78e5b085682484210b390eb9ccc.1920x1080.jpg"),
                    SteamAsset("3017860/ss_bbb5ead71b9321c6ba9bfc8941917136f9961fdb.1920x1080.jpg"),
                    SteamAsset("3017860/ss_3c894cfd44c1c12a539d2dbcb93cbecfbdbbb383.1920x1080.jpg"),
                ]),
            ["bnet:SCOR"] = new(
                SteamAsset("1172620/library_600x900.jpg"),
                SteamAsset("1172620/library_hero.jpg"),
                null,
                [
                    SteamAsset("1172620/ss_ec623c77d75dfa098c622b547b1ab21ad4cae0a8.1920x1080.jpg"),
                    SteamAsset("1172620/275d2128c1f2c285341b2915c8d2b6d1a9a2ee4c/ss_275d2128c1f2c285341b2915c8d2b6d1a9a2ee4c.1920x1080.jpg"),
                    SteamAsset("1172620/ef387b7eec7008a3706e8bb254a025680cbfb54d/ss_ef387b7eec7008a3706e8bb254a025680cbfb54d.1920x1080.jpg"),
                ]),
            ["bnet:ARK"] = new(
                SteamAsset("1449110/library_600x900.jpg"),
                SteamAsset("1449110/library_hero.jpg"),
                null,
                [
                    SteamAsset("1449110/aed9141f12c197a06fb1d6a68b06ac9251f80370/ss_aed9141f12c197a06fb1d6a68b06ac9251f80370.1920x1080.jpg"),
                    SteamAsset("1449110/28c22a02a2c6341d94372826b24e163e59d4154c/ss_28c22a02a2c6341d94372826b24e163e59d4154c.1920x1080.jpg"),
                    SteamAsset("1449110/ab26c9f54d15037f18b4dd39f9c12b790d5bfb2f/ss_ab26c9f54d15037f18b4dd39f9c12b790d5bfb2f.1920x1080.jpg"),
                ]),
            ["bnet:LBRA"] = new(
                SteamAsset("2545710/library_600x900.jpg"),
                SteamAsset("2545710/library_hero.jpg"),
                null,
                [
                    SteamAsset("2545710/8b6b1072bd6d96bd37949e4bfb8c3a229f3ef337/ss_8b6b1072bd6d96bd37949e4bfb8c3a229f3ef337.1920x1080.jpg"),
                    SteamAsset("2545710/d7d6c23bdbf444e24daa5f97d6450e4e85c3767b/ss_d7d6c23bdbf444e24daa5f97d6450e4e85c3767b.1920x1080.jpg"),
                    SteamAsset("2545710/deb96580fda494262647160b3b00759567ced3b6/ss_deb96580fda494262647160b3b00759567ced3b6.1920x1080.jpg"),
                ]),
            ["bnet:AQUA"] = new(
                SteamAsset("2457220/library_600x900.jpg"),
                SteamAsset("2457220/library_hero.jpg"),
                null,
                [
                    SteamAsset("2457220/4ce0337503b8aa740fd84c0ec19a850a5efb8569/ss_4ce0337503b8aa740fd84c0ec19a850a5efb8569.1920x1080.jpg"),
                    SteamAsset("2457220/6cbf7b81f6b1604bbe02886c666eafa0bd2d5f6e/ss_6cbf7b81f6b1604bbe02886c666eafa0bd2d5f6e.1920x1080.jpg"),
                    SteamAsset("2457220/082ba9d5d0ed6718de9a138bce5da847fcd05a61/ss_082ba9d5d0ed6718de9a138bce5da847fcd05a61.1920x1080.jpg"),
                ]),
            ["bnet:D2"] = new(
                TwitchAsset("Diablo%20II-285x380.jpg"),
                BattleNetAsset("70/23fd57c691805861a899eabaa12f39f5-prod-mobile-bg.jpg"),
                null, []),
            ["bnet:D2X"] = new(
                TwitchAsset("Diablo%20II%3A%20Lord%20of%20Destruction-285x380.jpg"),
                BattleNetAsset("f9a/3935e198b09577d63a394ee195ddec2e-prod-mobile-bg.jpg"),
                null, []),
            ["bnet:W3C"] = new(
                TwitchAsset("Warcraft%20III%3A%20Reign%20of%20Chaos-285x380.jpg"),
                null,
                null, []),
            ["bnet:W3CX"] = new(
                TwitchAsset("Warcraft%20III%3A%20The%20Frozen%20Throne-285x380.jpg"),
                null,
                null, []),
        };

    internal static BattleNetGameArtwork? Find(string externalId) => ByProduct.GetValueOrDefault(externalId);

    private static string BlizzardAsset(string asset, int width = 1600)
    {
        var format = width == LogoWidth ? "png" : "pjpg";
        return $"https://blz-contentstack-images.akamaized.net/v3/assets/{asset}?format={format}&width={width}";
    }

    private static string BlizzardNewsAsset(string asset) => "https://bnetcmsus-a.akamaihd.net/" + asset;
    private static string BattleNetAsset(string asset) => "https://bnetproduct-a.akamaihd.net/" + asset;
    private static string SteamAsset(string asset) => "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/" + asset;
    private static string TwitchAsset(string asset) => "https://static-cdn.jtvnw.net/ttv-boxart/" + asset;
    private static string GogAsset(string asset) => "https://images.gog-statics.com/" + asset;
}
