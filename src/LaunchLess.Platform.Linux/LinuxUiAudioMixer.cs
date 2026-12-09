namespace LaunchLess.Platform.Linux;

/// <summary>
/// Lock-protected polyphonic PCM16 software mixer for short UI sound effects.
/// Prevents hard mid-waveform truncation clicks, audio stream resampler resets,
/// and serial server-side buffer pile-up during rapid console navigation.
/// </summary>
public sealed class PolyphonicPcm16Mixer
{
    public const int MaxVoices = 8;
    public const int DefaultFadeOutSamples = 176; // ~4 ms at 44.1 kHz
    public const int MaxSimultaneousPerCue = 2;

    private struct Voice
    {
        public short[]? Samples;
        public int Position;
        public float Gain;
        public int CueKey;
        public int FadeOutRemaining;
        public int FadeOutTotal;
        public long Sequence;
    }

    private readonly object _gate = new();
    private readonly Voice[] _voices = new Voice[MaxVoices];
    private long _nextSequence;

    public bool HasActiveVoices
    {
        get
        {
            lock (_gate)
            {
                for (var i = 0; i < _voices.Length; i++)
                {
                    if (_voices[i].Samples is not null)
                        return true;
                }
                return false;
            }
        }
    }

    public int ActiveVoiceCount
    {
        get
        {
            lock (_gate)
            {
                var count = 0;
                for (var i = 0; i < _voices.Length; i++)
                {
                    if (_voices[i].Samples is not null)
                        count++;
                }
                return count;
            }
        }
    }

    public void Enqueue(short[] samples, float gain, int cueKey = -1, int fadeOutSamples = DefaultFadeOutSamples)
    {
        if (samples is null || samples.Length == 0 || gain <= 0.0001f)
            return;

        fadeOutSamples = Math.Max(16, fadeOutSamples);

        lock (_gate)
        {
            // Keep overlapping rapid repetitions of the same cue clean by gently fading out the oldest one
            // once MaxSimultaneousPerCue are already ringing.
            if (cueKey >= 0)
            {
                var sameCueActive = 0;
                var oldestSameCueIndex = -1;
                var oldestSameCueSeq = long.MaxValue;
                for (var i = 0; i < _voices.Length; i++)
                {
                    ref var v = ref _voices[i];
                    if (v.Samples is null || v.CueKey != cueKey || v.FadeOutRemaining > 0)
                        continue;
                    sameCueActive++;
                    if (v.Sequence < oldestSameCueSeq)
                    {
                        oldestSameCueSeq = v.Sequence;
                        oldestSameCueIndex = i;
                    }
                }
                if (sameCueActive >= MaxSimultaneousPerCue && oldestSameCueIndex >= 0)
                {
                    StartFadeOut(ref _voices[oldestSameCueIndex], fadeOutSamples);
                }
            }

            var slot = FindFreeSlotLocked();
            if (slot < 0)
            {
                // Steal the voice closest to completion (or oldest fading voice) so we never drop fresh input.
                slot = FindStealSlotLocked();
            }

            _voices[slot] = new Voice
            {
                Samples = samples,
                Position = 0,
                Gain = Math.Clamp(gain, 0f, 1.5f),
                CueKey = cueKey,
                FadeOutRemaining = 0,
                FadeOutTotal = 0,
                Sequence = ++_nextSequence
            };
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_voices);
        }
    }

    /// <summary>
    /// Mixes active voices into <paramref name="destination"/>.
    /// Returns true if any voice contributed samples; false if the mixer is idle (buffer is zeroed).
    /// </summary>
    public bool RenderFrame(Span<short> destination, float masterGain = 1.0f)
    {
        destination.Clear();
        if (destination.IsEmpty)
            return false;

        masterGain = Math.Clamp(masterGain, 0f, 1.5f);

        lock (_gate)
        {
            var anyActive = false;
            for (var vIdx = 0; vIdx < _voices.Length; vIdx++)
            {
                if (_voices[vIdx].Samples is not null)
                {
                    anyActive = true;
                    break;
                }
            }

            if (!anyActive)
                return false;

            for (var i = 0; i < destination.Length; i++)
            {
                float sum = 0f;
                for (var vIdx = 0; vIdx < _voices.Length; vIdx++)
                {
                    ref var v = ref _voices[vIdx];
                    var src = v.Samples;
                    if (src is null)
                        continue;

                    if (v.Position >= src.Length)
                    {
                        v = default;
                        continue;
                    }

                    var sample = src[v.Position++] * (1f / 32768f) * v.Gain;
                    if (v.FadeOutRemaining > 0)
                    {
                        var env = (float)v.FadeOutRemaining / Math.Max(1, v.FadeOutTotal);
                        sample *= env;
                        v.FadeOutRemaining--;
                        if (v.FadeOutRemaining == 0)
                        {
                            v = default;
                        }
                    }
                    else if (v.Position >= src.Length)
                    {
                        v = default;
                    }

                    sum += sample;
                }

                sum *= masterGain;
                // Smooth soft-clipper above 0.85 headroom so stacked chimes never crackle or hard-clip.
                var limited = SoftLimit(sum);
                destination[i] = (short)Math.Clamp((int)MathF.Round(limited * 32767f), -32768, 32767);
            }

            return true;
        }
    }

    private static float SoftLimit(float x)
    {
        var abs = MathF.Abs(x);
        if (abs <= 0.85f)
            return x;
        // Asymptotic knee from 0.85 -> 0.995
        var excess = abs - 0.85f;
        var compressed = 0.85f + 0.145f * MathF.Tanh(excess / 0.145f);
        return MathF.CopySign(compressed, x);
    }

    private static void StartFadeOut(ref Voice voice, int fadeOutSamples)
    {
        if (voice.Samples is null)
            return;
        var remaining = voice.Samples.Length - voice.Position;
        var len = Math.Min(fadeOutSamples, Math.Max(1, remaining));
        voice.FadeOutTotal = len;
        voice.FadeOutRemaining = len;
    }

    private int FindFreeSlotLocked()
    {
        for (var i = 0; i < _voices.Length; i++)
        {
            if (_voices[i].Samples is null)
                return i;
        }
        return -1;
    }

    private int FindStealSlotLocked()
    {
        var bestSlot = 0;
        var bestScore = int.MaxValue;
        for (var i = 0; i < _voices.Length; i++)
        {
            ref var v = ref _voices[i];
            if (v.Samples is null)
                return i;
            var remaining = v.FadeOutRemaining > 0
                ? v.FadeOutRemaining - 100000 // prefer already-fading voices
                : v.Samples.Length - v.Position;
            if (remaining < bestScore)
            {
                bestScore = remaining;
                bestSlot = i;
            }
        }
        return bestSlot;
    }
}
