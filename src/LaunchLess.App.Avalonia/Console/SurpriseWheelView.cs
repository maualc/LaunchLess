using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LaunchLess.Desktop.Models;

namespace LaunchLess.App.Avalonia.ConsoleMode;

/// <summary>
/// Interactive animated game wheel for Console Home ("Surprise me").
/// </summary>
public sealed class SurpriseWheelView : Border
{
    private readonly TextBlock _prevText;
    private readonly TextBlock _selectedText;
    private readonly TextBlock _nextText;
    private readonly TextBlock _metaText;
    private readonly Button _spinButton;
    private readonly Button _playButton;
    private readonly DispatcherTimer _spinTimer = new();
    private IReadOnlyList<Game> _pool = [];
    private int _currentIndex;
    private int _remainingTicks;

    public event Action<Game>? PlayRequested;
    public event Action? TickSoundRequested;

    public Game? SelectedGame => _pool.Count > 0 ? _pool[_currentIndex % _pool.Count] : null;

    public SurpriseWheelView()
    {
        Classes.Add("card");
        Padding = new Thickness(24);
        _prevText = new TextBlock { FontSize = 18, Opacity = 0.45, TextAlignment = TextAlignment.Center };
        _selectedText = new TextBlock { FontSize = 30, FontWeight = FontWeight.Bold, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
        _nextText = new TextBlock { FontSize = 18, Opacity = 0.45, TextAlignment = TextAlignment.Center };
        _metaText = new TextBlock { FontSize = 14, Opacity = 0.8, TextAlignment = TextAlignment.Center };

        _spinButton = new Button { Content = "Spin wheel", Classes = { "accent" }, MinWidth = 140 };
        _spinButton.Click += (_, _) => StartSpin();
        _playButton = new Button { Content = "Play selected", MinWidth = 140, IsEnabled = false };
        _playButton.Click += (_, _) => { if (SelectedGame is { } g) PlayRequested?.Invoke(g); };

        Child = new StackPanel
        {
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children =
            {
                new TextBlock { Text = "Surprise Wheel", Classes = { "h2" }, HorizontalAlignment = HorizontalAlignment.Center },
                _prevText,
                new Border
                {
                    Classes = { "console-tile", "focused" },
                    MinWidth = 420,
                    Padding = new Thickness(24, 18),
                    Child = new StackPanel { Spacing = 6, Children = { _selectedText, _metaText } }
                },
                _nextText,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Spacing = 12,
                    Children = { _spinButton, _playButton }
                }
            }
        };

        _spinTimer.Tick += (_, _) => AdvanceSpin();
    }

    public void SetPool(IReadOnlyList<Game> games)
    {
        _pool = games;
        _currentIndex = 0;
        RenderSlot();
    }

    public void StartSpin()
    {
        if (_pool.Count == 0)
        {
            _selectedText.Text = "No eligible games in library.";
            return;
        }
        _remainingTicks = 18 + Random.Shared.Next(10);
        _spinTimer.Interval = TimeSpan.FromMilliseconds(55);
        _playButton.IsEnabled = false;
        _spinTimer.Start();
    }

    private void AdvanceSpin()
    {
        if (_pool.Count == 0) { _spinTimer.Stop(); return; }
        _currentIndex = (_currentIndex + 1) % _pool.Count;
        RenderSlot();
        TickSoundRequested?.Invoke();
        _remainingTicks--;
        if (_remainingTicks <= 6) _spinTimer.Interval = TimeSpan.FromMilliseconds(150);
        if (_remainingTicks <= 0)
        {
            _spinTimer.Stop();
            _playButton.IsEnabled = true;
        }
    }

    private void RenderSlot()
    {
        if (_pool.Count == 0)
        {
            _prevText.Text = "";
            _selectedText.Text = "Ready to spin";
            _nextText.Text = "";
            _metaText.Text = "";
            return;
        }
        var prev = _pool[(_currentIndex - 1 + _pool.Count) % _pool.Count];
        var curr = _pool[_currentIndex];
        var next = _pool[(_currentIndex + 1) % _pool.Count];
        _prevText.Text = prev.Title;
        _selectedText.Text = curr.Title;
        _nextText.Text = next.Title;
        _metaText.Text = $"{curr.PrimaryStoreLabel} · {(curr.PlaytimeSeconds / 3600d):0.1} h · {curr.CompletionStatus}";
        _playButton.IsEnabled = !_spinTimer.IsEnabled;
    }
}
