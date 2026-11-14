using System.Diagnostics;
using System.IO;
using LauncherLess.Desktop.Services;

internal static partial class Program
{
    private static Task RunLaunchReadinessPolicyChecksAsync()
    {
        static TimeSpan At(double seconds) => TimeSpan.FromSeconds(seconds);
        var policy = new GameLaunchReadinessPolicy();
        Check(!policy.Observe(1, 1, true, true, At(0)), "A window appearing is not sufficient");
        Check(!policy.Observe(1, 1, true, true, At(2)), "A matching game title does not skip startup");
        Check(!policy.Observe(1, 1, true, true, At(7.9)), "Transient fullscreen retains coverage");
        Check(policy.Observe(1, 1, true, true, At(8)), "Stable main window completes startup without audio");
        policy = new();
        policy.Observe(2, 1, true, false, At(0));
        Check(!policy.Observe(2, 1, true, false, At(11.9)), "Windowed startup has its own settling period");
        Check(policy.Observe(2, 1, true, false, At(12)), "Windowed games work without sound");
        Check(!policy.Observe(2, 1, true, true, At(13)), "Changing presentation resets the wait even with the same HWND");
        Check(!policy.Observe(3, 2, true, true, At(20)), "Successor cannot inherit bootstrap age");
        Check(!policy.Observe(0, 2, false, false, At(50)), "Windowless intervals cannot complete startup");
        Check(!policy.Observe(3, 2, true, true, At(51)), "Reappearing windows settle again");

        policy = new();
        Check(!policy.Observe(4, 3, true, true, At(0), audible: true), "Sound does not release a window that has just appeared");
        Check(policy.Observe(4, 3, true, true, At(2)), "Sound from a stable main window shortens the wait to two seconds");
        Check(!policy.Observe(5, 3, true, true, At(3), audible: true), "A new window starts its own wait even with sound");
        Check(!policy.Observe(0, 3, false, false, At(4), audible: true), "Sound never releases an unusable window");
        Check(!policy.Observe(5, 3, true, true, At(5)), "Sound heard before the window was usable does not carry over");
        Check(!policy.Observe(5, 3, true, true, At(12.9)), "Without sound the full-screen wait still applies");
        Check(policy.Observe(5, 3, true, true, At(13)), "Silent games complete startup as before");
        using (var silent = Process.GetCurrentProcess())
            Check(GameAudioActivity.PeakOf(silent.Id) <= GameAudioActivity.AudiblePeak && !GameAudioActivity.IsAudible(0),
                "A process without sound reads as silent and the session meter never throws");
        // the positive case: this process plays a quiet tone (5 %) and the meter must hear it through its own session
        if (new WindowsAudioEndpointService().GetOutputs().Count > 0)
        {
            using var tone = new MemoryStream(QuietTone());
            using var player = new System.Media.SoundPlayer(tone);
            player.Play();
            using var self = Process.GetCurrentProcess();
            var heard = false;
            var listening = Stopwatch.StartNew();
            while (!heard && listening.Elapsed < TimeSpan.FromSeconds(2))
            {
                heard = GameAudioActivity.IsAudible(self.Id);
                if (!heard) Thread.Sleep(50);
            }
            player.Stop();
            Check(heard, "The session meter hears a process that is playing sound");
        }
        using var process = Process.GetCurrentProcess();
        Check(string.Equals(LocalProcessTree.ReadExecutablePath((uint)process.Id), process.MainModule!.FileName,
            StringComparison.OrdinalIgnoreCase), "Limited process access resolves the executable without module enumeration");
        return Task.CompletedTask;
    }

    // 1.5 s of a 440 Hz sine at 5 % volume, 16-bit mono PCM
    private static byte[] QuietTone()
    {
        const int rate = 44100;
        const int samples = rate * 3 / 2;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8.ToArray()); writer.Write(36 + samples * 2); writer.Write("WAVE"u8.ToArray());
        writer.Write("fmt "u8.ToArray()); writer.Write(16); writer.Write((short)1); writer.Write((short)1);
        writer.Write(rate); writer.Write(rate * 2); writer.Write((short)2); writer.Write((short)16);
        writer.Write("data"u8.ToArray()); writer.Write(samples * 2);
        for (var index = 0; index < samples; index++)
            writer.Write((short)(Math.Sin(2 * Math.PI * 440 * index / rate) * short.MaxValue * .05));
        writer.Flush();
        return stream.ToArray();
    }
}
