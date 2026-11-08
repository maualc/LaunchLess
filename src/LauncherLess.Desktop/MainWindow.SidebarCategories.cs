using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Controls.Primitives;

namespace LauncherLess.Desktop;

public partial class MainWindow
{
    private const string SidebarCategoryDragFormat = "LauncherLess.SidebarCategory";
    private Point _categoryDragStart;
    private Border? _categoryDragSource;

    private void SidebarCategory_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SidebarCategory category } target) return;
        var menu = BuildSidebarCategoryContextMenu(category);
        if (menu is null) return;
        e.Handled = true;
        target.ContextMenu = menu;
        menu.PlacementTarget = target;
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    private ContextMenu? BuildSidebarCategoryContextMenu(SidebarCategory category)
    {
        if (category.Key is "favorites" or "all")
            return BuildBuiltInSidebarCategoryContextMenu(category);
        if (!category.Key.StartsWith("collection:", StringComparison.Ordinal)
            || !long.TryParse(category.Key["collection:".Length..], out var id) || id <= 0) return null;
        var menu = new ContextMenu { Padding = new Thickness(1) };
        var rename = new MenuItem { Header = LocalizationService.Translate("Rename category"), Icon = CreateLibraryContextMenuIcon("Editar") };
        rename.Click += async (_, _) =>
        {
            try
            {
                var current = (await _store.GetSidebarCollectionsAsync(_exitCancellation.Token)).FirstOrDefault(item => item.Id == id);
                if (current is null) return;
                var dialog = new CreateCategoryWindow(_store, current) { Owner = this };
                if (dialog.ShowDialog() == true)
                    await _viewModel.RefreshAsync(_exitCancellation.Token, preserveGallery: true);
            }
            catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Translate(error.Message)); }
        };
        var delete = new MenuItem { Header = LocalizationService.Translate("Delete category"), Icon = CreateLibraryContextMenuIcon("Limpiar") };
        delete.Click += async (_, _) =>
        {
            try
            {
                var current = (await _store.GetSidebarCollectionsAsync(_exitCancellation.Token)).FirstOrDefault(item => item.Id == id);
                if (current is null) return;
                if (MessageBox.Show(this, LocalizationService.Format("Delete category “{0}”? Games will remain in your library.", current.Name),
                    LocalizationService.Translate("Delete category"), MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
                await using var lease = await _libraryOperationGate.EnterAsync(_exitCancellation.Token);
                await _store.DeleteCollectionAsync(id, _exitCancellation.Token);
                await _viewModel.RefreshAsync(_exitCancellation.Token, preserveGallery: true);
            }
            catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Translate(error.Message)); }
        };
        menu.Items.Add(rename);
        menu.Items.Add(delete);
        ApplyCompactSidebarMenuItemStyle(menu);
        return menu;
    }

    private ContextMenu BuildBuiltInSidebarCategoryContextMenu(SidebarCategory category)
    {
        var menu = new ContextMenu { Padding = new Thickness(1) };
        var rename = new MenuItem { Header = LocalizationService.Translate("Rename category"), Icon = CreateLibraryContextMenuIcon("Editar") };
        rename.Click += (_, _) =>
        {
            try
            {
                var dialog = new CreateCategoryWindow(category.Name, name => _viewModel.RenameSidebarGroupAsync(category.Key, name)) { Owner = this };
                dialog.ShowDialog();
            }
            catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Translate(error.Message)); }
        };
        var delete = new MenuItem { Header = LocalizationService.Translate("Delete category"), Icon = CreateLibraryContextMenuIcon("Limpiar") };
        delete.Click += async (_, _) =>
        {
            try
            {
                if (MessageBox.Show(this, LocalizationService.Format("Delete category “{0}”? Games will remain in your library.", category.Name),
                    LocalizationService.Translate("Delete category"), MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
                await _viewModel.HideSidebarGroupAsync(category.Key);
            }
            catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Translate(error.Message)); }
        };
        menu.Items.Add(rename);
        menu.Items.Add(delete);
        ApplyCompactSidebarMenuItemStyle(menu);
        return menu;
    }

    private void SidebarCategory_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _categoryDragSource = sender as Border;
        _categoryDragStart = e.GetPosition(this);
    }

    private void SidebarCategory_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _categoryDragSource is not Border header
            || sender is not FrameworkElement container || container.DataContext != header.DataContext
            || header.DataContext is not SidebarCategory category) return;
        var delta = e.GetPosition(this) - _categoryDragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _categoryDragSource = null;
        e.Handled = true;
        Mouse.Capture(null);
        try { DragDrop.DoDragDrop(header, new DataObject(SidebarCategoryDragFormat, category.Key), DragDropEffects.Move); }
        finally { header.ClearValue(Border.BorderBrushProperty); header.BorderThickness = new Thickness(0, 1, 0, 1); }
    }

    private void SidebarCategory_DragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (sender is not Border header || header.DataContext is not SidebarCategory category
            || e.Data.GetData(SidebarCategoryDragFormat) is not string key || key == category.Key) return;
        e.Effects = DragDropEffects.Move;
        var after = e.GetPosition(header).Y >= header.ActualHeight / 2;
        header.BorderThickness = new Thickness(0, after ? 0 : 2, 0, after ? 2 : 0);
        header.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
    }

    private void SidebarCategory_DragLeave(object sender, DragEventArgs e)
    {
        if (sender is Border header)
        {
            header.ClearValue(Border.BorderBrushProperty);
            header.BorderThickness = new Thickness(0, 1, 0, 1);
        }
    }

    private async void SidebarCategory_Drop(object sender, DragEventArgs e)
    {
        if (sender is not Border header || header.DataContext is not SidebarCategory target) return;
        var after = e.GetPosition(header).Y >= header.ActualHeight / 2;
        SidebarCategory_DragLeave(sender, e);
        e.Handled = true;
        if (e.Data.GetData(SidebarCategoryDragFormat) is not string source) return;
        try { await _viewModel.MoveSidebarCategoryAsync(source, target.Key, after); }
        catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Translate(error.Message)); }
    }
}
