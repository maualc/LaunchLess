using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Models;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Shell;
using System.Windows.Media;
using System.Windows.Data;

namespace LauncherLess.Desktop;

internal sealed class CreateCategoryWindow : Window
{
    public CreateCategoryWindow(LibraryStore store) : this(store, null, null, null) { }

    public CreateCategoryWindow(LibraryStore store, SidebarCollection? category) : this(store, category, null, null) { }

    public CreateCategoryWindow(string categoryName, Func<string, Task> saveCategoryName)
        : this(null, null, categoryName, saveCategoryName) { }

    private CreateCategoryWindow(LibraryStore? store, SidebarCollection? category, string? initialName, Func<string, Task>? saveCategoryName)
    {
        var isRenaming = category is not null || saveCategoryName is not null;
        Title = LocalizationService.Translate(isRenaming ? "Rename category" : "Nueva categoría");
        Width = 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        WindowStyle = WindowStyle.None;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 40, ResizeBorderThickness = new Thickness(0),
            GlassFrameThickness = new Thickness(0), UseAeroCaptionButtons = false
        });
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");

        var panel = new StackPanel { Margin = new Thickness(20) };
        var label = new TextBlock { Text = LocalizationService.Translate("Category name"), Margin = new Thickness(0, 0, 0, 8) };
        var name = new System.Windows.Controls.TextBox { MaxLength = 80, MinWidth = 280, Text = category?.Name ?? initialName ?? "" };
        AutomationProperties.SetName(name, label.Text);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 10, 0, 0) };
        error.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Assertive);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var cancel = new System.Windows.Controls.Button { Content = LocalizationService.Translate("Cancelar"), IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        cancel.SetResourceReference(StyleProperty, "SecondaryButton");
        var create = new System.Windows.Controls.Button { Content = LocalizationService.Translate(isRenaming ? "Guardar cambios" : "Create category"),
            IsDefault = true, IsEnabled = !string.IsNullOrWhiteSpace(name.Text) };
        create.SetResourceReference(StyleProperty, "PrimaryButton");
        var saving = false;
        name.TextChanged += (_, _) => create.IsEnabled = !saving && !string.IsNullOrWhiteSpace(name.Text);
        create.Click += async (_, _) =>
        {
            if (saving) return;
            saving = true;
            create.IsEnabled = cancel.IsEnabled = name.IsEnabled = false;
            error.Visibility = Visibility.Collapsed;
            try
            {
                if (category is not null) await store!.RenameCollectionAsync(category.Id, name.Text);
                else if (saveCategoryName is not null) await saveCategoryName(name.Text);
                else await store!.CreateCollectionAsync(name.Text);
                DialogResult = true;
            }
            catch (Exception exception)
            {
                error.Text = LocalizationService.Translate(exception.Message);
                error.Visibility = Visibility.Visible;
            }
            finally
            {
                saving = false;
                name.IsEnabled = cancel.IsEnabled = true;
                create.IsEnabled = !string.IsNullOrWhiteSpace(name.Text);
                name.Focus();
            }
        };
        Closing += (_, e) => { if (saving && DialogResult != true) e.Cancel = true; };
        buttons.Children.Add(cancel);
        buttons.Children.Add(create);
        panel.Children.Add(label);
        panel.Children.Add(name);
        panel.Children.Add(error);
        panel.Children.Add(buttons);
        var root = new DockPanel();
        var caption = new DockPanel();
        var close = new System.Windows.Controls.Button { ToolTip = LocalizationService.Translate("Close window") };
        close.SetResourceReference(StyleProperty, "CloseWindowButton");
        AutomationProperties.SetName(close, (string)close.ToolTip);
        var icon = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M0,0 L10,10 M10,0 L0,10"), Width = 10, Height = 10, StrokeThickness = 1
        };
        icon.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, new Binding("Foreground") { Source = close });
        close.Content = icon;
        close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Right);
        caption.Children.Add(close);
        caption.Children.Add(new TextBlock { Text = Title, FontSize = 13, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(20, 0, 0, 0) });
        var titleBar = new Border { Height = 40, BorderThickness = new Thickness(0, 0, 0, 1), Child = caption };
        titleBar.SetResourceReference(Border.BackgroundProperty, "SidebarBrush");
        titleBar.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        DockPanel.SetDock(titleBar, Dock.Top);
        root.Children.Add(titleBar);
        root.Children.Add(panel);
        Content = root;
        Loaded += (_, _) => { name.Focus(); if (isRenaming) name.SelectAll(); };
    }
}
