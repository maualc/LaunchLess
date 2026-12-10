using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// LaunchLess-themed modal dialog to create or rename a sidebar game category (collection),
/// matching Windows <c>CreateCategoryWindow</c>.
/// </summary>
public sealed class CreateCategoryWindow : Window
{
    private readonly TextBox _nameBox;
    private readonly TextBlock _errorText;
    private readonly Button _cancelButton;
    private readonly Button _saveButton;
    private bool _saving;
    private bool _saved;

    public CreateCategoryWindow(LibraryStore store, SidebarCollection? category = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        var isRenaming = category is not null;

        Title = isRenaming
            ? Loc.T("UiRenameCategory", "Rename category")
            : Loc.T("UiNewCategory", "New category");
        Width = 420;
        MinWidth = 360;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        var label = new TextBlock
        {
            Text = Loc.T("UiCategoryName", "Category name"),
            Margin = new Thickness(0, 0, 0, 8)
        };

        _nameBox = new TextBox
        {
            MaxLength = 80,
            MinWidth = 280,
            Text = category?.Name ?? ""
        };
        AutomationProperties.SetName(_nameBox, label.Text);

        _errorText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
            Margin = new Thickness(0, 10, 0, 0)
        };
        _errorText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("ErrorBrush").ToBinding();

        _cancelButton = new Button
        {
            Content = Loc.T("UiCancel", "Cancel"),
            IsCancel = true,
            MinWidth = 92
        };
        _cancelButton.Click += (_, _) => Close(false);

        _saveButton = new Button
        {
            Content = isRenaming
                ? Loc.T("UiSaveChanges", "Save changes")
                : Loc.T("UiCreateCategory", "Create category"),
            Classes = { "accent" },
            IsDefault = true,
            MinWidth = 120,
            IsEnabled = !string.IsNullOrWhiteSpace(_nameBox.Text)
        };

        _nameBox.TextChanged += (_, _) =>
            _saveButton.IsEnabled = !_saving && !string.IsNullOrWhiteSpace(_nameBox.Text);

        _nameBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && _saveButton.IsEnabled)
            {
                e.Handled = true;
                _ = SaveAsync(store, category);
            }
        };

        _saveButton.Click += async (_, _) => await SaveAsync(store, category);

        Closing += (_, e) =>
        {
            if (_saving && !_saved) e.Cancel = true;
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 18, 0, 0),
            Children = { _cancelButton, _saveButton }
        };

        Content = new StackPanel
        {
            Margin = new Thickness(20),
            Children = { label, _nameBox, _errorText, buttons }
        };

        Opened += (_, _) =>
        {
            _nameBox.Focus();
            if (isRenaming) _nameBox.SelectAll();
        };
    }

    private async Task SaveAsync(LibraryStore store, SidebarCollection? category)
    {
        if (_saving) return;
        var text = _nameBox.Text ?? "";
        if (string.IsNullOrWhiteSpace(text)) return;

        _saving = true;
        _saveButton.IsEnabled = _cancelButton.IsEnabled = _nameBox.IsEnabled = false;
        _errorText.IsVisible = false;
        try
        {
            if (category is not null)
                await store.RenameCollectionAsync(category.Id, text);
            else
                await store.CreateCollectionAsync(text);

            _saved = true;
            Close(true);
        }
        catch (Exception ex)
        {
            _errorText.Text = LocalizationService.Translate(ex.Message);
            _errorText.IsVisible = true;
        }
        finally
        {
            _saving = false;
            if (!_saved)
            {
                _nameBox.IsEnabled = _cancelButton.IsEnabled = true;
                _saveButton.IsEnabled = !string.IsNullOrWhiteSpace(_nameBox.Text);
                _nameBox.Focus();
            }
        }
    }
}
