using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private Button[] _achievementToolbarButtons = [];
    private int _achievementLastToolbarIndex;
    private readonly LinearGradientBrush _achievementEdgeFade = new()
    {
        StartPoint = new Point(0, 0), EndPoint = new Point(0, 1),
        GradientStops = new GradientStopCollection
        {
            new(Colors.Black, 0), new(Colors.Black, .05),
            new(Colors.Black, .95), new(Colors.Transparent, 1)
        }
    };

    private bool HandleAchievementDirectionalInput(ControllerAction action, FrameworkElement? focused)
    {
        if (!_achievementPage || _modal is not null
            || action is not (ControllerAction.Up or ControllerAction.Down or ControllerAction.Left or ControllerAction.Right)) return false;
        var toolbar = _achievementToolbarButtons.Where(button => button.IsVisible && button.IsEnabled).ToArray();
        var list = _achievementListScroll.Content as ListBox;
        bool FocusToolbar(int index)
        {
            if (toolbar.Length == 0) return false;
            index = Math.Clamp(index, 0, toolbar.Length - 1);
            _achievementLastToolbarIndex = index;
            return toolbar[index].Focus();
        }
        void FocusAchievement(int index)
        {
            if (list is null || list.Items.Count == 0) { FocusToolbar(0); return; }
            list.SelectedIndex = Math.Clamp(index, 0, list.Items.Count - 1);
            list.UpdateLayout();
            if (list.ItemContainerGenerator.ContainerFromIndex(list.SelectedIndex) is ListBoxItem item)
            {
                item.Focus();
                BringConsoleFocusIntoView(item);
            }
        }
        if (ReferenceEquals(focused, _achievementBackButton))
        {
            if (action is ControllerAction.Left or ControllerAction.Right) _quickMenuButton?.Focus();
            else if (action == ControllerAction.Down) FocusAchievement(0);
            return true;
        }
        if (ReferenceEquals(focused, _quickMenuButton))
        {
            if (action is ControllerAction.Left or ControllerAction.Right) _achievementBackButton?.Focus();
            else if (action == ControllerAction.Down) FocusToolbar(_achievementLastToolbarIndex);
            return true;
        }
        var toolbarIndex = Array.FindIndex(toolbar, button => ReferenceEquals(button, focused));
        if (toolbarIndex >= 0)
        {
            _achievementLastToolbarIndex = toolbarIndex;
            if (action == ControllerAction.Up) _quickMenuButton?.Focus();
            else if (action == ControllerAction.Down) FocusAchievement(Math.Max(0, list?.SelectedIndex ?? 0));
            else if (action == ControllerAction.Left && toolbarIndex == 0) _achievementBackButton?.Focus();
            else FocusToolbar(toolbarIndex + (action == ControllerAction.Left ? -1 : 1));
            return true;
        }
        if (list is not null && (ReferenceEquals(focused, list) || ReferenceEquals(ParentList(focused), list)))
        {
            var index = Math.Max(0, list.SelectedIndex);
            if (action == ControllerAction.Up)
            {
                if (index == 0) FocusToolbar(0); else FocusAchievement(index - 1);
            }
            else if (action == ControllerAction.Down) FocusAchievement(index + 1);
            else if (action == ControllerAction.Left && index == 0) _achievementBackButton?.Focus();
            return true;
        }
        return false;
    }

    private bool HandleTrophyLibraryPageInput(ControllerAction action, FrameworkElement? focused)
    {
        if (_screen != "Logros" || _detail is not null || _achievementPage || _modal is not null
            || action is not (ControllerAction.Left or ControllerAction.Right) || focused is not Button button) return false;
        var index = _trophyGameButtons.IndexOf(button);
        if (index < 0) return false;
        var columns = _page == 0 ? 2 : 3;
        var row = index / columns;
        var forward = action == ControllerAction.Right;
        var atEdge = forward ? index % columns == columns - 1 || index == _trophyGameButtons.Count - 1 : index % columns == 0;
        if (!atEdge) return false;
        var destination = _page + (forward ? 1 : -1);
        if (destination < 0 || destination >= Presentation.ConsoleTrophies.PageCount(_sortedTrophyGames.Length)) return false;
        var destinationColumns = destination == 0 ? 2 : 3;
        var offset = Presentation.ConsoleTrophies.PageOffset(destination);
        var count = Math.Min(Presentation.ConsoleTrophies.PageSize(destination), _sortedTrophyGames.Length - offset);
        var target = Math.Min(count - 1, row * destinationColumns + (forward ? 0 : destinationColumns - 1));
        _focusedTrophyGame = _sortedTrophyGames[offset + target].Id;
        _page = destination;
        _trophyPagingFocus = 0;
        _restoreTrophyFocus = true;
        Render();
        return true;
    }

    private void UpdateAchievementEdgeFade()
    {
        var height = _achievementListScroll.ViewportHeight;
        if (!_achievementPage || height <= 0 || _achievementListScroll.ScrollableHeight < .5
            || _accessibilitySettings.HighContrast || SystemParameters.HighContrast)
        {
            _achievementListScroll.OpacityMask = null;
            return;
        }
        var edge = Math.Min(18, height * .08) / height;
        var fadeHeight = edge * height;
        _achievementEdgeFade.GradientStops[0].Color = Color.FromArgb(
            (byte)Math.Round(255 * (1 - Math.Clamp(_achievementListScroll.VerticalOffset / fadeHeight, 0, 1))), 0, 0, 0);
        _achievementEdgeFade.GradientStops[1].Offset = edge;
        _achievementEdgeFade.GradientStops[2].Offset = 1 - edge;
        var remaining = _achievementListScroll.ScrollableHeight - _achievementListScroll.VerticalOffset;
        _achievementEdgeFade.GradientStops[3].Color = Color.FromArgb(
            (byte)Math.Round(255 * (1 - Math.Clamp(remaining / fadeHeight, 0, 1))), 0, 0, 0);
        if (!ReferenceEquals(_achievementListScroll.OpacityMask, _achievementEdgeFade))
            _achievementListScroll.OpacityMask = _achievementEdgeFade;
    }
}
