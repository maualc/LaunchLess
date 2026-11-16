namespace LauncherLess.Desktop.Presentation;

/// <summary>Where one cover of the wheel sits, and how it looks, for a position measured in covers from the top of the arc.</summary>
internal readonly record struct SurpriseWheelPlacement(double X, double Y, double AngleDegrees, double Scale, double Opacity, double Dim, int ZIndex, bool Visible);

/// <summary>
/// The shape of the "Surprise me" wheel: a wide arc, open at the bottom, with its top in the middle of the view. A position of 0
/// is the cover at the top, +1 the next one to the right. The covers lean along the arc, shrink and fade towards the sides and
/// fade out completely before the end of the arc, so none appears or vanishes suddenly. All the numbers are in view pixels.
/// </summary>
internal sealed class SurpriseWheelGeometry
{
    public const double MaximumAngle = 42;           // degrees of the arc that are shown to each side
    public const double RadiusPerWidth = .83;        // the arc is part of a circle this wide
    public const double SpacingPerCoverWidth = .8;   // arc length between two neighbours, in cover widths
    public const double EdgeScale = .62, EdgeOpacity = .38, EdgeDim = .55;

    public double Width { get; }
    public double CoverWidth { get; }
    public double CoverHeight { get; }
    public double TopInset { get; }
    public double Radius { get; }
    public double StepDegrees { get; }

    /// <summary>The cover height that makes the whole wheel, with the text under the top cover, fit in <paramref name="availableHeight"/>.</summary>
    public static double CoverHeightFor(double width, double availableHeight)
    {
        var sag = RadiusPerWidth * (1 - Math.Cos(MaximumAngle * Math.PI / 180)) * Math.Max(320, width);
        // height = inset + 0.56 c (to the top cover's centre) + sag + EdgeScale/2 c + margin, or the text block under the top cover
        var forArc = (availableHeight - 24 - sag) / (.56 + EdgeScale / 2);
        var forText = (availableHeight - 12 - 18 - 200) / 1.12;
        return Math.Clamp(Math.Min(forArc, forText), 140, 420);
    }

    public SurpriseWheelGeometry(double width, double coverHeight, double topInset = 12)
    {
        Width = Math.Max(320, width);
        CoverHeight = Math.Max(60, coverHeight);
        CoverWidth = Math.Round(CoverHeight * .75);
        TopInset = topInset;
        Radius = Width * RadiusPerWidth;
        StepDegrees = CoverWidth * SpacingPerCoverWidth / Radius * 180 / Math.PI;
    }

    /// <summary>How many covers are drawn on each side of the top of the arc (the faded-out ones included).</summary>
    public int VisibleEachSide => (int)Math.Ceiling((MaximumAngle + StepDegrees / 2) / StepDegrees);

    /// <summary>The vertical position of the centre of the top cover.</summary>
    public double ApexY => TopInset + CoverHeight * 1.12 / 2;

    /// <summary>How far the ends of the arc hang below its top.</summary>
    public double Sag => Radius * (1 - Math.Cos(MaximumAngle * Math.PI / 180));

    /// <summary>Where the text under the top cover starts.</summary>
    public double TextTop => TopInset + CoverHeight * 1.12 + 18;

    /// <summary>The height the wheel needs: the top cover, and the covers at the sides hanging lower.</summary>
    public double Height => Math.Max(ApexY + Sag + CoverHeight * EdgeScale / 2 + 12, TextTop + 200);

    public SurpriseWheelPlacement Place(double position)
    {
        var degrees = position * StepDegrees;
        var radians = degrees * Math.PI / 180;
        var distance = Math.Abs(degrees);
        var cx = Width / 2 + Radius * Math.Sin(radians);
        var cy = ApexY + Radius * (1 - Math.Cos(radians));
        var t = Math.Min(distance / MaximumAngle, 1);
        var scale = 1 - (1 - EdgeScale) * t;
        // the last step of the arc fades the cover out
        var fade = Math.Clamp((MaximumAngle + StepDegrees / 2 - distance) / StepDegrees, 0, 1);
        var opacity = (1 - (1 - EdgeOpacity) * t) * fade;
        var visible = fade > 0;
        return new SurpriseWheelPlacement(cx, cy, degrees, scale, opacity, EdgeDim * t, 1000 - (int)Math.Round(Math.Abs(position) * 20), visible);
    }
}

/// <summary>
/// One spin of the wheel: a reel of covers that moves past the top of the arc, fast at first and slowing down until the winner (decided
/// beforehand by the page) rests exactly at the top. The reel is made so that the same game never sits next to itself and the
/// winner has covers on both sides when it stops.
/// </summary>
internal sealed class SurpriseWheelSpin<T> where T : class
{
    public const double SlowestShort = .6;   // seconds a skipped spin still takes to settle

    private readonly double _startOffset;
    private readonly double _endOffset;
    private double _skipAt = -1, _skipFrom, _skipLength;

    private SurpriseWheelSpin(IReadOnlyList<T> reel, int winnerIndex, int visibleEachSide, double duration)
    {
        Reel = reel;
        WinnerIndex = winnerIndex;
        VisibleEachSide = visibleEachSide;
        Duration = duration;
        _startOffset = visibleEachSide;
        _endOffset = winnerIndex;
    }

    public IReadOnlyList<T> Reel { get; }
    public int WinnerIndex { get; }
    public int VisibleEachSide { get; }
    /// <summary>Seconds the spin lasts, from the start to the moment the winner rests at the top.</summary>
    public double Duration { get; private set; }
    /// <summary>Reel index at the top when the spin starts.</summary>
    public double StartOffset => _startOffset;
    public bool IsSkipped => _skipAt >= 0;

    /// <summary>A spin from the first cover of the reel to the winner, over <paramref name="travel"/> covers and <paramref name="seconds"/>.</summary>
    public static SurpriseWheelSpin<T> Create(IReadOnlyList<T> candidates, T winner, Random random, int visibleEachSide, int travel = 34, double seconds = 3.6)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(candidates.Count);
        travel = Math.Max(visibleEachSide + 6, travel);
        var winnerIndex = visibleEachSide + travel;
        var recent = Math.Min(4, candidates.Count - 1);
        // the reel grows outwards from the winner in both directions, so the rule "none of the last few shown" holds on both sides of
        // it, whatever the number of games (a reel built from one end could trap itself next to the winner)
        List<T> Extend(int count, IEnumerable<T> history)
        {
            var line = history.ToList();
            var start = line.Count;
            for (var step = 0; step < count; step++)
            {
                var options = candidates.Where(candidate => !line.Skip(Math.Max(0, line.Count - recent)).Contains(candidate)).ToArray();
                line.Add(options.Length > 0 ? options[random.Next(options.Length)] : candidates[random.Next(candidates.Count)]);
            }
            return line.Skip(start).ToList();
        }
        var before = Extend(winnerIndex, [winner]);
        before.Reverse();
        // what follows the winner also avoids the games that come just before it
        var after = Extend(visibleEachSide, before.TakeLast(recent).Append(winner));
        var reel = new List<T>(before) { winner };
        reel.AddRange(after);
        return new SurpriseWheelSpin<T>(reel, winnerIndex, visibleEachSide, seconds);
    }

    /// <summary>A reel at rest with <paramref name="center"/> at the top and the other candidates around it.</summary>
    public static SurpriseWheelSpin<T> CreateResting(IReadOnlyList<T> candidates, T center, Random random, int visibleEachSide)
    {
        var spin = Create(candidates, center, random, visibleEachSide, travel: visibleEachSide + 6, seconds: 0);
        spin._skipAt = 0; spin._skipFrom = spin._endOffset; spin._skipLength = 0;
        spin.Duration = 0;
        return spin;
    }

    /// <summary>The position of the reel (in covers) under the top of the arc after <paramref name="seconds"/>.</summary>
    public double OffsetAt(double seconds)
    {
        if (seconds <= 0 && !IsSkipped) return _startOffset;
        if (IsSkipped && seconds >= _skipAt)
        {
            if (_skipLength <= 0 || seconds >= _skipAt + _skipLength) return _endOffset;
            var u = (seconds - _skipAt) / _skipLength;
            return _skipFrom + (_endOffset - _skipFrom) * (1 - Math.Pow(1 - u, 3));
        }
        if (seconds >= Duration) return _endOffset;
        var progress = seconds / Duration;
        // a short push to get going, then a long slowing down
        var slowing = 1 - Math.Pow(1 - progress, 3.5);
        var start = progress < .06 ? SmoothStep(progress / .06) : 1;
        return _startOffset + (_endOffset - _startOffset) * slowing * start;
    }

    public bool IsFinished(double seconds) => seconds >= Duration;

    /// <summary>Makes the spin settle on its winner in a fraction of a second from <paramref name="seconds"/>, without changing the winner.</summary>
    public void Skip(double seconds)
    {
        if (IsSkipped || seconds >= Duration) return;
        _skipFrom = OffsetAt(seconds);
        _skipAt = seconds;
        _skipLength = SlowestShort * Math.Clamp((_endOffset - _skipFrom) / 8, .35, 1);
        Duration = _skipAt + _skipLength;
    }

    /// <summary>How many covers went by the top of the arc between two offsets (for the clicks).</summary>
    public static int CrossedCovers(double from, double to) => (int)(Math.Floor(to + .5) - Math.Floor(from + .5));

    private static double SmoothStep(double value) => value * value * (3 - 2 * value);
}
