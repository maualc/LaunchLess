using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;

internal static partial class Program
{
    private static void RunConsoleCustomizationChecks()
    {
        var original = new ControllerAppearancePreferences(
            false, "charcoal", "neutral", "white", "game", "ambient", "black-stars",
            "normal", "normal", "normal", "", "1", "0", "0", true, false, true,
            "frame", "accent", "[\"Inicio\",\"Biblioteca\"]");
        var draft = new ControllerAppearanceDraft(original);
        draft.Update(value => value with
        {
            LocalBackgroundPath = "C:\\art\\background.png",
            BackgroundMode = "local",
            BackgroundShading = "strong",
            ReducedMotion = true,
            NavigationOrder = "[\"Biblioteca\",\"Inicio\"]"
        });
        Check(draft.IsDirty && draft.Current.BackgroundMode == "local"
            && draft.Current.LocalBackgroundPath.EndsWith("background.png", StringComparison.Ordinal),
            "El borrador conserva una vista previa de todos los campos modificados");
        var saved = draft.Current.ToPreferences();
        Check(saved["controller.background.localImage"].EndsWith("background.png", StringComparison.Ordinal)
            && saved["controller.background.shading"] == "strong"
            && saved["controller.reducedMotion"] == "true"
            && saved[ControllerAppearancePreferences.NavigationOrderPreference] == "[\"Biblioteca\",\"Inicio\"]",
            "La persistencia incluye fondo, sombreado, movimiento y orden de navegación");
        draft.Cancel();
        Check(!draft.IsDirty && draft.Current == original,
            "Cancelar restaura el conjunto completo de valores del borrador");

        const string firstId = "00000000000000000000000000000001";
        const string secondId = "00000000000000000000000000000002";
        const string thirdId = "00000000000000000000000000000003";
        var recentGames = new[]
        {
            CreateGame(1, "Primero", firstId),
            CreateGame(2, "Segundo", secondId),
            CreateGame(3, "Tercero", thirdId)
        };
        var reordered = ControllerHomeLayoutService.OrderForHome(recentGames, ControllerHomeLayoutService.SerializePinnedGameIds([thirdId, firstId]), 2);
        Check(reordered.Select(game => game.Id).SequenceEqual([3L, 1L]),
            "Inicio antepone los juegos fijados respetando el orden del perfil");
        var parsed = ControllerHomeLayoutService.ReadPinnedGameIds($"[\"{firstId}\",\"bad\",\"{firstId}\",\"{secondId}\"]");
        Check(parsed.SequenceEqual([firstId, secondId]), "La lista fijada descarta IDs corruptos y duplicados");
        var toggled = ControllerHomeLayoutService.TogglePinned(parsed, firstId);
        Check(toggled.SequenceEqual([secondId]), "Alternar un juego fijado lo retira de la lista");
        var moved = ControllerHomeLayoutService.MovePinned([firstId, secondId, thirdId], thirdId, -1);
        Check(moved.SequenceEqual([firstId, thirdId, secondId]), "Los juegos fijados se pueden reordenar sin perder elementos");

        var available = new[] { "Inicio", "Biblioteca", "Ajustes" };
        var normalized = ControllerNavigationOrder.Normalize("[\"Biblioteca\",\"Desconocido\",\"Biblioteca\"]", available);
        Check(normalized.SequenceEqual(["Biblioteca", "Inicio", "Ajustes"]),
            "El orden de navegación elimina pantallas no disponibles y completa las omitidas");
        Check(ControllerNavigationOrder.Move(normalized, "Ajustes", -1).SequenceEqual(["Biblioteca", "Ajustes", "Inicio"]),
            "Las pantallas de navegación se pueden mover en ambas direcciones");

        Check(ProfilePreferencePolicy.IsProfilePreference(ControllerHomeLayoutService.PinnedGamesPreference)
            && ProfilePreferencePolicy.IsProfilePreference(ControllerAppearancePreferences.NavigationOrderPreference),
            "Los juegos fijados y el orden de pantallas pertenecen al perfil local");
    }

    private static Game CreateGame(long id, string title, string stableId) =>
        new(id, title, "Windows", "", "", "", null, "", false, false, 0, null, "") { StableId = stableId };
}
