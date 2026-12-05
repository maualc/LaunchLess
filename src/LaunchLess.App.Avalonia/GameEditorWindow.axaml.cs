using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed partial class GameEditorWindow : Window
{
    private sealed record Completion(string Value)
    {
        public override string ToString() => GameCompletionStatus.TranslateLabel(Value);
    }

    private readonly Game _game;
    private readonly GameNote _originalNote;
    private readonly GameCopy? _localCopy;
    private readonly IReadOnlyList<long> _collectionIds;
    private readonly TextBox _notes;

    public GameEditorWindow(Game game, GameNote note, GameCopy? localCopy, IReadOnlyList<long> collectionIds)
    {
        (_game, _originalNote, _localCopy, _collectionIds) = (game, note, localCopy, collectionIds);
        AvaloniaXamlLoader.Load(this);
        Find<TextBox>("TitleBox").Text = game.Title;
        Find<TextBox>("TagsBox").Text = game.Tags;
        Find<CheckBox>("HiddenBox").IsChecked = game.IsHidden;
        var choices = GameCompletionStatus.AllIds.Select(id => new Completion(id)).ToArray();
        var completion = Find<ComboBox>("CompletionBox");
        completion.ItemsSource = choices;
        completion.SelectedItem = choices.First(id => id.Value == GameCompletionStatus.Normalize(game.CompletionStatus));
        Find<StackPanel>("LocalCopyFields").IsVisible = localCopy is not null;
        Find<TextBox>("ExecutableBox").Text = localCopy?.LaunchTarget;
        Find<TextBox>("ArgumentsBox").Text = localCopy?.Arguments;
        Find<TextBox>("DirectoryBox").Text = localCopy?.WorkingDirectory;
        _notes = Find<TextBox>("NotesBox");
        _notes.MaxLength = GameNote.MaximumLength;
        _notes.Text = note.Content;
        Opened += (_, _) => Find<TextBox>("TitleBox").Focus();
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        var save = Find<Button>("SaveButton");
        var close = Find<Button>("CloseButton");
        var status = Find<ComboBox>("CompletionBox");
        switch (action)
        {
            case GamepadNavigationAction.Back: Close(); break;
            case GamepadNavigationAction.Up: status.Focus(); break;
            case GamepadNavigationAction.Down: save.Focus(); break;
            case GamepadNavigationAction.Left or GamepadNavigationAction.Right when status.IsKeyboardFocusWithin:
                status.SelectedIndex = Math.Clamp(status.SelectedIndex + (action == GamepadNavigationAction.Left ? -1 : 1), 0, status.ItemCount - 1);
                break;
            case GamepadNavigationAction.Left: save.Focus(); break;
            case GamepadNavigationAction.Right: close.Focus(); break;
            case GamepadNavigationAction.Play when save.IsFocused: SaveClicked(null, new()); break;
            case GamepadNavigationAction.Play when close.IsFocused: Close(); break;
        }
    }

    private void SaveClicked(object? sender, RoutedEventArgs e)
    {
        var title = Find<TextBox>("TitleBox").Text?.Trim();
        if (string.IsNullOrEmpty(title))
        {
            Find<TextBlock>("StatusText").Text = "Enter a game title.";
            Find<TextBox>("TitleBox").Focus();
            return;
        }
        LocalCopyUpdate[]? edits = null;
        if (_localCopy is { } copy)
        {
            var executable = Find<TextBox>("ExecutableBox").Text?.Trim() ?? "";
            var args = Find<TextBox>("ArgumentsBox").Text ?? "";
            var directory = Find<TextBox>("DirectoryBox").Text?.Trim() ?? "";
            if (executable != copy.LaunchTarget || args != copy.Arguments || directory != copy.WorkingDirectory)
            {
                if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable)
                    || (directory.Length != 0 && (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))))
                {
                    Find<TextBlock>("StatusText").Text = "Enter an existing executable and working directory.";
                    return;
                }
                edits = [new(copy.Id, executable, args, directory, "")];
            }
        }
        var note = _notes.Text ?? "";
        var completion = (Find<ComboBox>("CompletionBox").SelectedItem as Completion)?.Value;
        Close(new GameDetailsUpdate(_game.Id, title, _game.Platform, Find<TextBox>("TagsBox").Text ?? "", _game.IsFavorite,
            Find<CheckBox>("HiddenBox").IsChecked == true, _collectionIds, [], edits, completion,
            note == _originalNote.Content ? null : note));
    }

    private void AddChecklistClicked(object? sender, RoutedEventArgs e)
    {
        var text = _notes.Text ?? "";
        var item = text.Length == 0 || text.EndsWith('\n') ? "- [ ] " : Environment.NewLine + "- [ ] ";
        if (text.Length + item.Length > _notes.MaxLength) return;
        _notes.Text = text + item;
        _notes.CaretIndex = _notes.Text.Length;
        _notes.Focus();
    }

    private void ToggleChecklistClicked(object? sender, RoutedEventArgs e)
    {
        var text = _notes.Text ?? "";
        var caret = Math.Clamp(_notes.CaretIndex, 0, text.Length);
        var start = caret == 0 ? 0 : text.LastIndexOf('\n', caret - 1) + 1;
        var line = text.AsSpan(start);
        if (line.StartsWith("- [ ]", StringComparison.Ordinal)) _notes.Text = text[..(start + 3)] + "x" + text[(start + 4)..];
        else if (line.StartsWith("- [x]", StringComparison.Ordinal)) _notes.Text = text[..(start + 3)] + " " + text[(start + 4)..];
        else return;
        _notes.CaretIndex = start + 5;
        _notes.Focus();
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;
}
