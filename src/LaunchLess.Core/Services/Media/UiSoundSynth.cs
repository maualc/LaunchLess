namespace LaunchLess.Desktop.Services.Media;

/// <summary>The moments of Console that have their own sound.</summary>
public enum UiSound
{
    Navigate,
    Confirm,
    Back,
    OpenPanel,
    Key,
    Success,
    Alert,
    SignIn,
    Launch,
    Ready,
    Section
}

/// <summary>Timing and loudness of each interface sound relative to the interface volume.</summary>
public static class UiSoundTiming
{
    /// <summary>The same cue asked for again within this time plays once (moving fast through a list, a press seen twice).</summary>
    public static TimeSpan MinimumGap(UiSound sound) => sound switch
    {
        UiSound.Navigate => TimeSpan.FromMilliseconds(45),
        UiSound.Key => TimeSpan.FromMilliseconds(30),
        _ => TimeSpan.FromMilliseconds(90)
    };

    public static double Gain(UiSound sound) => sound switch
    {
        UiSound.Navigate => 0.7,
        UiSound.Launch => 0.75,
        UiSound.Section => 0.8,
        UiSound.SignIn or UiSound.Ready => 0.9,
        _ => 0.85
    };
}

/// <summary>
/// Console's interface sounds, synthesized from sine tones (no recorded samples): one family of soft glass chimes built on two
/// tones a fourth apart (2040 and 2775 Hz). Every sound is rendered once as 16-bit mono PCM.
/// </summary>
public static class UiSoundSynth
{
    public const int SampleRate = 44100;
    private const double LowTone = 2040;
    private const double HighTone = 2775;

    public static float[] Render(UiSound sound) => sound switch
    {
        UiSound.Navigate => Navigate(),
        UiSound.Confirm => Confirm(),
        UiSound.Back => Back(),
        UiSound.OpenPanel => OpenPanel(),
        UiSound.Key => Key(),
        UiSound.Success => Success(),
        UiSound.Alert => Alert(),
        UiSound.SignIn => SignIn(),
        UiSound.Launch => Launch(),
        UiSound.Ready => Ready(),
        UiSound.Section => Section(),
        _ => []
    };

    public static byte[] ToWave(float[] samples)
    {
        var dataSize = samples.Length * 2;
        var wave = new byte[44 + dataSize];
        using var stream = new MemoryStream(wave);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8); writer.Write(36 + dataSize); writer.Write("WAVE"u8);
        writer.Write("fmt "u8); writer.Write(16); writer.Write((short)1); writer.Write((short)1);
        writer.Write(SampleRate); writer.Write(SampleRate * 2); writer.Write((short)2); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(dataSize);
        foreach (var sample in samples) writer.Write((short)Math.Round(Math.Clamp(sample, -1f, 1f) * short.MaxValue));
        return wave;
    }

    // A very short glassy tick: a high tone sliding up a little, a softer one an octave below and a hint of a tap.
    // Approved by ear: keep it unchanged (a check pins its exact output).
    private static float[] Navigate()
    {
        const double total = 0.1;
        var sound = Add(
            Tone(10400, 11150, 0.014, 0.008, 0.005, 0.004, 0.0028, 1.0, total),
            Tone(5250, 6250, 0.014, 0.008, 0.005, 0.003, 0.0025, 0.42, total),
            Tone(7800, 7800, 0, 0.009, 0.004, 0.002, 0.0025, 0.09, total),
            Tap(0.011, 0.0015, 0.35, total));
        return Normalize(sound, 0.6);
    }

    // Select: the approved back sound turned around, the two tones rising, a touch brighter, with the move tick's glint on top.
    private static float[] Confirm()
    {
        const double total = 0.42;
        var sound = Add(
            Tone(LowTone, LowTone, 0, 0.0, 0.004, 0.008, 0.05, 0.7, total),
            Tone(HighTone, HighTone, 0, 0.05, 0.004, 0.01, 0.08, 0.9, total),
            Tone(10400, 11150, 0.014, 0.05, 0.005, 0.004, 0.0028, 0.12, total));
        return Normalize(FadeTail(Room(Smooth(sound, 0.6), 0.12, 0.22), 0.1), 0.45);
    }

    // The confirm chime turned around: the two tones falling, softer and duller.
    // Approved by ear: keep it unchanged (a check pins its exact output).
    private static float[] Back()
    {
        const double total = 0.42;
        var sound = Add(
            Tone(HighTone, HighTone, 0, 0.0, 0.004, 0.008, 0.05, 0.7, total),
            Tone(LowTone, LowTone, 0, 0.05, 0.004, 0.01, 0.08, 0.9, total));
        return Normalize(FadeTail(Room(Smooth(sound, 0.5), 0.12, 0.22), 0.1), 0.42);
    }

    // A menu opening: the family chord struck softly and short, a small version of the profile chime.
    private static float[] OpenPanel()
    {
        const double total = 0.6;
        var sound = Chime(total, 0.93, 0.14);
        sound = Add(Echo(sound, (0.12, 0.14)), Tone(10950, 10950, 0, 0.0, 0.02, 0.03, 0.08, 0.04, total));
        return Normalize(FadeTail(Room(sound, 0.12, 0.25), 0.15), 0.36);
    }

    // A key of the on-screen keyboard: the move tick's lower glint alone, shorter and softer.
    private static float[] Key()
    {
        const double total = 0.08;
        var sound = Add(
            Tone(5250, 6250, 0.014, 0.004, 0.005, 0.003, 0.0025, 1.0, total),
            Tone(2775 * 2, 2775 * 2, 0, 0.004, 0.003, 0.0, 0.006, 0.25, total),
            Tap(0.006, 0.0015, 0.3, total));
        return Normalize(FadeTail(sound, 0.02), 0.42);
    }

    // Done: the family chord, then the same chord a fifth higher answering it.
    private static float[] Success()
    {
        const double total = 1.3;
        var sound = Add(
            Scale(Chime(total, 0.9, 0.3), 0.7),
            Delay(Scale(Chime(total - 0.12, 0.88, 0.35, 1.5), 0.8), 0.12));
        sound = Echo(sound, (0.12, 0.15), (0.25, 0.08));
        return Normalize(FadeTail(Trim(Room(sound, 0.16, 0.4), total), 0.3), 0.48);
    }

    // Something went wrong: the back sound's fall, an octave lower and struck twice, muted.
    private static float[] Alert()
    {
        const double total = 0.7;
        var fall = Add(
            Tone(HighTone / 2, HighTone / 2, 0, 0.0, 0.004, 0.01, 0.06, 0.7, total),
            Tone(LowTone / 2, LowTone / 2, 0, 0.07, 0.004, 0.012, 0.09, 0.9, total));
        var sound = Add(fall, Delay(Scale(fall, 0.45), 0.2));
        return Normalize(FadeTail(Trim(Room(Smooth(sound, 0.45), 0.12, 0.25), total), 0.12), 0.45);
    }

    // Picking a profile: the family chord left to ring, its two tones echoing into each other, with a short tail.
    // Approved by ear: keep it unchanged (a check pins its exact output).
    private static float[] SignIn() => Normalize(FadeTail(SignInCore(), 0.3), 0.5);

    // Shared by the approved profile sound: changing it changes that sound too.
    private static float[] SignInCore()
    {
        const double total = 1.2;
        var sound = Chime(total, 0.88, 0.3);
        sound = Add(Echo(sound, (0.12, 0.18), (0.25, 0.1)), Tone(10950, 10950, 0, 0.0, 0.02, 0.06, 0.12, 0.05, total));
        return Room(sound, 0.18, 0.4);
    }

    // Play pressed: the family chord an octave down, swelling under the chord at its usual pitch, ringing on.
    private static float[] Launch()
    {
        const double total = 1.8;
        var sound = Add(
            Scale(Chime(total, 0.6, 0.8, 0.5), 0.9),
            Delay(Scale(Chime(total - 0.15, 0.85, 0.5), 0.55), 0.15));
        sound = Echo(sound, (0.12, 0.15), (0.25, 0.1));
        return Normalize(FadeTail(Trim(Room(Smooth(sound, 0.7), 0.2, 0.6), total), 0.4), 0.5);
    }

    // The game is up: the profile chime once, quietly, a fifth higher, short so it never talks over the game.
    private static float[] Ready()
    {
        const double total = 0.9;
        var sound = Echo(Chime(total, 0.9, 0.22, 1.5), (0.12, 0.14));
        return Normalize(FadeTail(Room(sound, 0.12, 0.3), 0.2), 0.38);
    }

    // Changing section: a soft airy swish like a page sliding past, then the family chord a fifth higher struck at once and short.
    private static float[] Section()
    {
        const double total = 0.36;
        var sound = Add(
            Swish(0.0, 0.12, 0.5, total),
            Tone(HighTone * 1.5, HighTone * 1.5, 0, 0.045, 0.004, 0.006, 0.055, 0.55, total),
            Tone(LowTone * 1.5, LowTone * 1.5, 0, 0.045, 0.004, 0.008, 0.07, 0.6, total),
            Tone(10400, 11150, 0.014, 0.045, 0.005, 0.004, 0.0028, 0.08, total));
        return Normalize(FadeTail(Room(Smooth(sound, 0.55), 0.1, 0.18), 0.08), 0.4);
    }

    // ---- building blocks ----

    /// <summary>Soft, darkened noise that swells and fades: air moving past.</summary>
    private static float[] Swish(double start, double length, double amp, double total)
    {
        var random = new Random(7);
        var output = new float[(int)(SampleRate * total)];
        var count = (int)(length * SampleRate);
        var offset = (int)(start * SampleRate);
        double low = 0, lower = 0;
        for (var k = 0; k < count && offset + k < output.Length; k++)
        {
            var progress = (double)k / count;
            // The filter opens while the swish passes, so it brightens slightly towards its middle.
            var cutoff = 0.08 + 0.12 * Math.Sin(Math.PI * progress);
            low += (random.NextDouble() * 2 - 1 - low) * cutoff;
            lower += (low - lower) * cutoff;
            output[offset + k] = (float)(amp * Math.Pow(Math.Sin(Math.PI * progress), 2) * (low - lower) * 4);
        }
        return output;
    }

    /// <summary>A sine sliding from f0 to f1 over <paramref name="glide"/> s, a raised-cosine attack, a hold, then an exponential decay.</summary>
    private static float[] Tone(double f0, double f1, double glide, double start, double attack, double hold, double decay, double amp, double length)
    {
        var output = new float[(int)(SampleRate * length)];
        var phase = 0.0;
        for (var index = (int)(start * SampleRate); index < output.Length; index++)
        {
            var t = (double)index / SampleRate - start;
            var frequency = glide > 0 ? f0 + (f1 - f0) * Math.Min(1, t / glide) : f0;
            phase += 2 * Math.PI * frequency / SampleRate;
            var envelope = t < attack ? 0.5 - 0.5 * Math.Cos(Math.PI * t / attack)
                : t < attack + hold ? 1 : Math.Exp(-(t - attack - hold) / decay);
            output[index] = (float)(amp * envelope * Math.Sin(phase));
        }
        return output;
    }

    /// <summary>The two family tones struck together, their balance swapping slowly while they fade.</summary>
    private static float[] Chime(double total, double fastShare, double slowDecay, double pitch = 1)
    {
        var output = new float[(int)(SampleRate * total)];
        double low = 0, high = 0;
        for (var index = 0; index < output.Length; index++)
        {
            var t = (double)index / SampleRate;
            var envelope = Math.Min(1, t / 0.03) * (fastShare * Math.Exp(-t / 0.065) + (1 - fastShare) * Math.Exp(-t / slowDecay));
            var tilt = 0.5 + 0.5 * Math.Sin(2 * Math.PI * t / 0.42);
            low += 2 * Math.PI * LowTone * pitch / SampleRate;
            high += 2 * Math.PI * HighTone * pitch / SampleRate;
            output[index] = (float)(envelope * ((0.55 + 0.45 * tilt) * Math.Sin(low) + (0.35 + 0.55 * (1 - tilt)) * Math.Sin(high)));
        }
        return output;
    }

    /// <summary>A tiny soft noise burst: the attack of a tap.</summary>
    private static float[] Tap(double start, double length, double amp, double total)
    {
        var random = new Random(3);
        var output = new float[(int)(SampleRate * total)];
        var count = (int)(length * SampleRate);
        var offset = (int)(start * SampleRate);
        for (var k = 0; k < count && offset + k < output.Length; k++)
            output[offset + k] = (float)(amp * (random.NextDouble() * 2 - 1) * (1 - (double)k / count));
        return Smooth(output, 0.5);
    }

    /// <summary>A small airy room: a few feedback delays mixed under the sound, with a tail added.</summary>
    private static float[] Room(float[] sound, double level, double tail)
    {
        var output = new float[sound.Length + (int)(SampleRate * tail)];
        Array.Copy(sound, output, sound.Length);
        foreach (var (delay, gain) in new[] { (0.031, 0.5), (0.047, 0.42), (0.071, 0.35), (0.113, 0.28) })
        {
            var d = (int)(delay * SampleRate);
            var wet = new float[output.Length];
            for (var i = d; i < output.Length; i++) wet[i] = (float)(output[i - d] * gain + wet[i - d] * gain * 0.6);
            for (var i = 0; i < output.Length; i++) output[i] += (float)(wet[i] * level);
        }
        return output;
    }

    private static float[] Echo(float[] sound, params (double Delay, double Gain)[] taps)
    {
        var output = (float[])sound.Clone();
        foreach (var (delay, gain) in taps)
        {
            var d = (int)(delay * SampleRate);
            for (var i = d; i < output.Length; i++) output[i] += (float)(sound[i - d] * gain);
        }
        return output;
    }

    private static float[] Smooth(float[] sound, double amount)
    {
        var output = new float[sound.Length];
        var last = 0.0;
        for (var i = 0; i < sound.Length; i++) output[i] = (float)(last += (sound[i] - last) * amount);
        return output;
    }

    private static float[] Add(params float[][] sounds)
    {
        var output = new float[sounds.Max(sound => sound.Length)];
        foreach (var sound in sounds)
            for (var i = 0; i < sound.Length; i++) output[i] += sound[i];
        return output;
    }

    private static float[] Delay(float[] sound, double seconds)
    {
        var offset = (int)(seconds * SampleRate);
        var output = new float[sound.Length + offset];
        Array.Copy(sound, 0, output, offset, sound.Length);
        return output;
    }

    private static float[] Scale(float[] sound, double gain) => sound.Select(value => (float)(value * gain)).ToArray();

    private static float[] Trim(float[] sound, double seconds) => sound.Length <= seconds * SampleRate ? sound : sound[..(int)(seconds * SampleRate)];

    private static float[] FadeTail(float[] sound, double seconds)
    {
        var count = Math.Min(sound.Length, (int)(SampleRate * seconds));
        for (var i = 0; i < count; i++) sound[sound.Length - 1 - i] *= (float)i / count;
        return sound;
    }

    private static float[] Normalize(float[] sound, double peak)
    {
        var top = sound.Length == 0 ? 0 : sound.Max(Math.Abs);
        if (top <= 0) return sound;
        var gain = peak / top;
        for (var i = 0; i < sound.Length; i++) sound[i] = (float)(sound[i] * gain);
        return sound;
    }
}
