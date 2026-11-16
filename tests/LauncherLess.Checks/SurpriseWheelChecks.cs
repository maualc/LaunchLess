using LauncherLess.Desktop.Presentation;

internal static partial class Program
{
    private sealed record WheelGame(int Id);

    // The "Surprise me" wheel without any window: its geometry, and the reel and curve of a spin. The winner is decided before the spin,
    // so what matters is that every spin ends exactly on it.
    private static void RunSurpriseWheelChecks()
    {
        var geometry = new SurpriseWheelGeometry(1920, 330);
        Check(Math.Abs(geometry.Radius - 1920 * SurpriseWheelGeometry.RadiusPerWidth) < 1e-9 && geometry.StepDegrees is > 6.5 and < 7.8 && geometry.VisibleEachSide is 6 or 7,
            "A 1920 de ancho el arco mide unos 1.600 px de radio y las carátulas se separan unos 7 grados");
        var top = geometry.Place(0);
        Check(top is { X: > 959.99 and < 960.01, AngleDegrees: 0, Scale: 1, Opacity: 1, Dim: 0, Visible: true } && Math.Abs(top.Y - geometry.ApexY) < 1e-9,
            "La carátula de la cima está en el centro, derecha, a su tamaño y sin oscurecer");
        var right = geometry.Place(2.5);
        var left = geometry.Place(-2.5);
        Check(Math.Abs(right.X - 960 - (960 - left.X)) < 1e-9 && Math.Abs(right.Y - left.Y) < 1e-9 && right.AngleDegrees == -left.AngleDegrees && right.Scale == left.Scale
            && right.Y > top.Y && right.AngleDegrees > 0 && left.AngleDegrees < 0,
            "El arco es simétrico: las carátulas laterales están más abajo y se inclinan hacia fuera");
        var previous = geometry.Place(0);
        var monotonic = true;
        for (var position = .25; position <= geometry.VisibleEachSide; position += .25)
        {
            var place = geometry.Place(position);
            if (place.Scale > previous.Scale + 1e-9 || place.Opacity > previous.Opacity + 1e-9 || place.Dim < previous.Dim - 1e-9 || place.ZIndex > previous.ZIndex) monotonic = false;
            previous = place;
        }
        Check(monotonic, "Hacia los lados las carátulas se hacen más pequeñas, más tenues y más oscuras, y quedan detrás de las cercanas");
        var edge = geometry.Place((SurpriseWheelGeometry.MaximumAngle + geometry.StepDegrees / 2) / geometry.StepDegrees);
        Check(!edge.Visible && geometry.Place(geometry.VisibleEachSide + 3).Visible == false && geometry.Place(SurpriseWheelGeometry.MaximumAngle / geometry.StepDegrees - 1).Visible,
            "Una carátula deja de dibujarse al final del arco y las anteriores sí");
        var fadingIn = geometry.Place(SurpriseWheelGeometry.MaximumAngle / geometry.StepDegrees + .2);
        Check(fadingIn.Visible && fadingIn.Opacity < geometry.Place(SurpriseWheelGeometry.MaximumAngle / geometry.StepDegrees - 1).Opacity,
            "El final del arco desvanece las carátulas en vez de cortarlas de golpe");
        Check(geometry.Height > geometry.ApexY + geometry.Sag && geometry.Sag > 300, "La altura de la ruleta incluye cuánto cuelgan los extremos del arco");

        foreach (var (width, available) in new[] { (1280d, 520d), (1920d, 700d), (1920d, 900d), (3840d, 1500d), (1100d, 480d) })
        {
            var cover = SurpriseWheelGeometry.CoverHeightFor(width, available);
            var fitted = new SurpriseWheelGeometry(width, cover);
            Check(cover is >= 140 and <= 420 && (cover <= 140.001 || fitted.Height <= available + 1),
                $"La ruleta con carátulas de {cover:0} px cabe en {available:0} px de alto a {width:0} de ancho");
        }
        Check(SurpriseWheelGeometry.CoverHeightFor(1920, 5000) == 420 && SurpriseWheelGeometry.CoverHeightFor(1920, 100) == 140,
            "El tamaño de las carátulas tiene un mínimo y un máximo");

        foreach (var count in new[] { 2, 3, 5, 50, 500 })
        foreach (var seed in new[] { 1, 7, 99 })
        {
            var games = Enumerable.Range(1, count).Select(id => new WheelGame(id)).ToArray();
            var random = new Random(seed);
            var winner = games[random.Next(count)];
            var each = geometry.VisibleEachSide;
            var spin = SurpriseWheelSpin<WheelGame>.Create(games, winner, random, each);
            var label = $"{count} juegos, semilla {seed}";
            Check(ReferenceEquals(spin.Reel[spin.WinnerIndex], winner) && spin.OffsetAt(spin.Duration) == spin.WinnerIndex && spin.OffsetAt(spin.Duration + 10) == spin.WinnerIndex
                && spin.OffsetAt(0) == spin.StartOffset && spin.OffsetAt(-1) == spin.StartOffset,
                $"La ruleta termina exactamente en el ganador ({label})");
            Check(spin.WinnerIndex - spin.StartOffset >= each + 6 && spin.Reel.Count == spin.WinnerIndex + each + 1 && spin.WinnerIndex >= each,
                $"El ganador queda con carátulas a ambos lados al pararse ({label})");
            var recent = Math.Min(4, count - 1);
            var spaced = true;
            for (var index = 0; index < spin.Reel.Count; index++)
                for (var back = 1; back <= recent && index - back >= 0; back++)
                    if (ReferenceEquals(spin.Reel[index], spin.Reel[index - back])) spaced = false;
            Check(spaced, $"Ningún juego se repite junto a sí mismo en la cinta ({label})");
            Check(spin.Reel.Select((game, index) => (game, index)).Count(item => ReferenceEquals(item.game, winner) && Math.Abs(item.index - spin.WinnerIndex) <= recent) == 1,
                $"El ganador no aparece cerca de su propia posición final salvo en ella ({label})");

            var samples = 800;
            double last = spin.OffsetAt(0), total = 0, firstTenth = 0, lastTenth = 0;
            var increasing = true;
            for (var step = 1; step <= samples; step++)
            {
                var offset = spin.OffsetAt(spin.Duration * step / samples);
                if (offset < last - 1e-9) increasing = false;
                total += offset - last;
                if (step <= samples / 10) firstTenth += offset - last;
                if (step > samples * 9 / 10) lastTenth += offset - last;
                last = offset;
            }
            Check(increasing && Math.Abs(total - (spin.WinnerIndex - spin.StartOffset)) < 1e-6,
                $"La cinta avanza siempre hacia el ganador sin retroceder ({label})");
            Check(firstTenth > 3 * lastTenth, $"La ruleta frena: el primer décimo del giro recorre mucho más que el último ({label})");
        }

        var one = new[] { new WheelGame(1) };
        var single = SurpriseWheelSpin<WheelGame>.Create(one, one[0], new Random(3), 4);
        Check(single.Reel.All(game => ReferenceEquals(game, one[0])) && single.OffsetAt(single.Duration) == single.WinnerIndex,
            "Con un solo juego la cinta es de ese juego y el giro también termina en él");

        var pool = Enumerable.Range(1, 40).Select(id => new WheelGame(id)).ToArray();
        var skipped = SurpriseWheelSpin<WheelGame>.Create(pool, pool[5], new Random(11), geometry.VisibleEachSide);
        var skipAt = skipped.Duration * .3;
        var before = skipped.OffsetAt(skipAt);
        var original = skipped.Duration;
        skipped.Skip(skipAt);
        Check(Math.Abs(skipped.OffsetAt(skipAt) - before) < 1e-9 && skipped.IsSkipped && skipped.Duration <= skipAt + SurpriseWheelSpin<WheelGame>.SlowestShort + 1e-9 && skipped.Duration < original,
            "Saltar el giro no da un salto en la posición y lo acorta a una fracción de segundo");
        Check(skipped.OffsetAt(skipped.Duration) == skipped.WinnerIndex && ReferenceEquals(skipped.Reel[skipped.WinnerIndex], pool[5]),
            "Saltar el giro no cambia el ganador");
        double previousOffset = skipped.OffsetAt(skipAt);
        var smooth = true;
        for (var step = 1; step <= 60; step++)
        {
            var offset = skipped.OffsetAt(skipAt + (skipped.Duration - skipAt) * step / 60);
            if (offset < previousOffset - 1e-9) smooth = false;
            previousOffset = offset;
        }
        Check(smooth, "El final de un giro saltado sigue avanzando hasta el ganador sin retroceder");
        var late = SurpriseWheelSpin<WheelGame>.Create(pool, pool[5], new Random(11), geometry.VisibleEachSide);
        late.Skip(late.Duration + 1);
        Check(!late.IsSkipped, "Saltar un giro que ya terminó no hace nada");

        var resting = SurpriseWheelSpin<WheelGame>.CreateResting(pool, pool[9], new Random(5), geometry.VisibleEachSide);
        Check(ReferenceEquals(resting.Reel[resting.WinnerIndex], pool[9]) && resting.OffsetAt(0) == resting.WinnerIndex && resting.OffsetAt(5) == resting.WinnerIndex
            && resting.Reel.Count >= geometry.VisibleEachSide * 2 + 1 && resting.Duration == 0,
            "Una ruleta en reposo muestra el juego pedido arriba y con carátulas alrededor");

        Check(SurpriseWheelSpin<WheelGame>.CrossedCovers(3.2, 5.7) == 3 && SurpriseWheelSpin<WheelGame>.CrossedCovers(3.2, 3.4) == 0
            && SurpriseWheelSpin<WheelGame>.CrossedCovers(3.4, 3.6) == 1 && SurpriseWheelSpin<WheelGame>.CrossedCovers(5, 5) == 0,
            "Se cuentan las carátulas que pasan por la cima, también con desplazamientos fraccionarios");
        var clicks = 0;
        var offsetNow = spinOffsets(pool);
        double last2 = offsetNow[0];
        foreach (var next in offsetNow.Skip(1)) { clicks += SurpriseWheelSpin<WheelGame>.CrossedCovers(last2, next); last2 = next; }
        Check(clicks == (int)(Math.Floor(offsetNow[^1] + .5) - Math.Floor(offsetNow[0] + .5)), "La suma de cruces coincide con las carátulas recorridas, sin perder ni duplicar ninguna");

        static double[] spinOffsets(WheelGame[] games)
        {
            var spin = SurpriseWheelSpin<WheelGame>.Create(games, games[3], new Random(21), 7);
            return Enumerable.Range(0, 361).Select(step => spin.OffsetAt(spin.Duration * step / 360)).ToArray();
        }
    }
}
