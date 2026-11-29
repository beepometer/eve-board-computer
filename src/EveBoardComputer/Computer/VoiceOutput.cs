using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

/// <summary>
/// Turns alert text into pleasant audio: a soft chime by priority, then the
/// spoken line (Windows voice, or a local Piper neural voice when enabled),
/// mixed into one WAV at the configured volume and played synchronously.
/// </summary>
public sealed class VoiceOutput
{
    private const int Rate = 22050;
    private readonly ILogger _logger;

    public VoiceOutput(ILogger logger) => _logger = logger;

    public void Play(string text, int priority, ComputerConfig config)
    {
        if (Render(text, priority, config) is { } wav)
            PlayWav(wav);
    }

    /// <summary>Chime + speech as one WAV (the slow part: synthesis).</summary>
    public byte[]? Render(string text, int priority, ComputerConfig config)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        var speech = config.VoiceEngine == "piper" ? PiperPcm(text, config) : null;
        speech ??= WindowsPcm(text, config);
        var chime = config.Chimes ? Chime(priority) : [];
        var gap = new short[Rate * 90 / 1000];
        var pcm = chime.Concat(gap).Concat(speech ?? []).ToArray();
        var volume = Math.Clamp(config.Volume, 0.05, 1.0);
        for (var i = 0; i < pcm.Length; i++)
            pcm[i] = (short)Math.Clamp(pcm[i] * volume, short.MinValue, short.MaxValue);
        return Wav(pcm);
    }

    /// <summary>Play synchronously; returns early if <see cref="Stop"/> is called from another thread.</summary>
    public void PlayWav(byte[] wav) => PlaySound(wav, IntPtr.Zero, SndMemory | SndNoDefault);

    /// <summary>Cut off whatever is playing (an urgent alert takes over).</summary>
    public static void Stop() => StopSound(IntPtr.Zero, IntPtr.Zero, 0);

    // ---- speech engines ----

    private short[]? WindowsPcm(string text, ComputerConfig config)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        try
        {
            using var synth = new System.Speech.Synthesis.SpeechSynthesizer();
            var voice = config.VoiceName ?? PreferredVoice(synth);
            if (voice is not null)
                synth.SelectVoice(voice);
            using var stream = new MemoryStream();
            synth.SetOutputToAudioStream(stream, new System.Speech.AudioFormat.SpeechAudioFormatInfo(Rate, System.Speech.AudioFormat.AudioBitsPerSample.Sixteen, System.Speech.AudioFormat.AudioChannel.Mono));
            // Calm pacing: slightly slower than default, short pauses at sentence breaks
            var rate = Math.Clamp(config.VoiceRate, -10, 10);
            var ssmlRate = rate switch { < 0 => "slow", 0 => "medium", 1 => "medium", _ => "fast" };
            var body = System.Security.SecurityElement.Escape(text).Replace(". ", ". <break time=\"250ms\"/> ");
            synth.SpeakSsml($"<speak version=\"1.0\" xmlns=\"http://www.w3.org/2001/10/synthesis\" xml:lang=\"en-GB\"><prosody rate=\"{ssmlRate}\" pitch=\"-5%\">{body}</prosody></speak>");
            var bytes = stream.ToArray();
            var pcm = new short[bytes.Length / 2];
            Buffer.BlockCopy(bytes, 0, pcm, 0, pcm.Length * 2);
            return FadeEdges(pcm);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or PlatformNotSupportedException)
        {
            _logger.LogWarning(ex, "Windows speech failed");
            return null;
        }
    }

    /// <summary>Best-sounding installed Windows voice: the OneCore voices (Hazel, Susan, George) beat the older Desktop ones.</summary>
    private static string? PreferredVoice(System.Speech.Synthesis.SpeechSynthesizer synth)
    {
        var names = synth.GetInstalledVoices().Where(v => v.Enabled).Select(v => v.VoiceInfo.Name).ToList();
        foreach (var wanted in new[] { "Microsoft Hazel", "Microsoft Susan", "Microsoft George", "Microsoft Zira Desktop" })
            if (names.Contains(wanted))
                return wanted;
        return names.FirstOrDefault();
    }

    /// <summary>A fully qualified path on a local fixed drive (no UNC, no \\?\ prefixes, no removable media).</summary>
    internal static bool LocalFixedFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.StartsWith("//")) return false;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return root is { Length: > 0 } && new DriveInfo(root).DriveType == DriveType.Fixed;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Local neural voice through Piper (only when the user enabled it); returns null on any failure.</summary>
    private short[]? PiperPcm(string text, ComputerConfig config)
    {
        var folder = config.PiperPath ?? DataPaths.Piper;
        // Never run a program from a network share or removable drive
        if (!LocalFixedFolder(folder))
        {
            _logger.LogWarning("Piper path {Path} is not a folder on a local fixed drive; using the Windows voice", folder);
            return null;
        }
        var exe = Path.Combine(folder, "piper", "piper.exe");
        // Only the known voices: the name ends up in a file path
        if (!Setup.DataSetup.Voices.ContainsKey(config.PiperVoice))
            return null;
        var model = Path.Combine(folder, "voices", config.PiperVoice + ".onnx");
        if (!File.Exists(exe) || !File.Exists(model))
        {
            _logger.LogWarning("Piper not found at {Exe} / {Model}; using the Windows voice", exe, model);
            return null;
        }
        var output = Path.Combine(Path.GetTempPath(), $"eve-computer-{Guid.NewGuid():N}.wav");
        try
        {
            // length_scale > 1 is slower: map VoiceRate -10..10 to 1.3..0.8
            var lengthScale = Math.Round(1.05 - Math.Clamp(config.VoiceRate, -10, 10) * 0.025, 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var psi = new ProcessStartInfo(exe)
            {
                ArgumentList = { "--model", model, "--output_file", output, "--length_scale", lengthScale, "--sentence_silence", "0.25" },
                RedirectStandardInput = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exe)!
            };
            using var p = Process.Start(psi)!;
            p.StandardInput.WriteLine(text);
            p.StandardInput.Close();
            // Drain both pipes asynchronously so a chatty or hung Piper can't block us past the timeout
            p.ErrorDataReceived += (_, _) => { };
            p.OutputDataReceived += (_, _) => { };
            p.BeginErrorReadLine();
            p.BeginOutputReadLine();
            if (!p.WaitForExit(20_000))
            {
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                _logger.LogWarning("Piper timed out; using the Windows voice");
                return null;
            }
            if (p.ExitCode != 0 || !File.Exists(output))
                return null;
            return ReadWavMono16(File.ReadAllBytes(output));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _logger.LogWarning(ex, "Piper failed; using the Windows voice");
            return null;
        }
        finally
        {
            try { File.Delete(output); } catch (IOException) { }
        }
    }

    /// <summary>16-bit mono PCM from a WAV file, resampled to 22050 Hz if needed.</summary>
    private static short[]? ReadWavMono16(byte[] wav)
    {
        if (wav.Length < 44 || Encoding.ASCII.GetString(wav, 0, 4) != "RIFF")
            return null;
        int pos = 12, rate = Rate, channels = 1, bits = 16;
        while (pos + 8 <= wav.Length)
        {
            var id = Encoding.ASCII.GetString(wav, pos, 4);
            var size = BitConverter.ToInt32(wav, pos + 4);
            if (id == "fmt ")
            {
                channels = BitConverter.ToInt16(wav, pos + 10);
                rate = BitConverter.ToInt32(wav, pos + 12);
                bits = BitConverter.ToInt16(wav, pos + 22);
            }
            else if (id == "data" && bits == 16)
            {
                var count = Math.Min(size, wav.Length - pos - 8) / 2 / channels;
                var pcm = new short[count];
                for (var i = 0; i < count; i++)
                    pcm[i] = BitConverter.ToInt16(wav, pos + 8 + i * 2 * channels);
                return FadeEdges(rate == Rate ? pcm : Resample(pcm, rate, Rate));
            }
            pos += 8 + size + (size & 1);
        }
        return null;
    }

    private static short[] Resample(short[] pcm, int from, int to)
    {
        var n = (int)((long)pcm.Length * to / from);
        var result = new short[n];
        for (var i = 0; i < n; i++)
        {
            var src = (double)i * from / to;
            var j = (int)src;
            var frac = src - j;
            var a = pcm[Math.Min(j, pcm.Length - 1)];
            var b = pcm[Math.Min(j + 1, pcm.Length - 1)];
            result[i] = (short)(a + (b - a) * frac);
        }
        return result;
    }

    private static short[] FadeEdges(short[] pcm)
    {
        var fade = Math.Min(pcm.Length / 2, Rate / 200); // 5 ms: no clicks
        for (var i = 0; i < fade; i++)
        {
            var g = (double)i / fade;
            pcm[i] = (short)(pcm[i] * g);
            pcm[^(i + 1)] = (short)(pcm[^(i + 1)] * g);
        }
        return pcm;
    }

    // ---- chimes ----

    /// <summary>
    /// Soft bell-like tones: notable = two rising notes, urgent = three notes,
    /// info = one gentle note. Sine plus a quiet octave, fast attack, smooth decay.
    /// </summary>
    internal static short[] Chime(int priority)
    {
        (double Freq, double Seconds)[] notes = priority switch
        {
            >= 2 => [(880, 0.16), (1046.5, 0.16), (1318.5, 0.34)], // A5 C6 E6
            1 => [(659.3, 0.18), (987.8, 0.36)],                  // E5 B5
            _ => [(784, 0.28)]                                     // G5
        };
        var output = new List<short>();
        foreach (var (freq, seconds) in notes)
        {
            var n = (int)(Rate * seconds);
            for (var i = 0; i < n; i++)
            {
                var t = (double)i / Rate;
                var attack = Math.Min(1, t / 0.008);
                var decay = Math.Exp(-t * 7);
                var s = Math.Sin(2 * Math.PI * freq * t) + 0.25 * Math.Sin(4 * Math.PI * freq * t);
                output.Add((short)(s * attack * decay * 0.28 * short.MaxValue / 1.25));
            }
        }
        return output.ToArray();
    }

    // ---- WAV / playback ----

    private static byte[] Wav(short[] pcm)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        var dataBytes = pcm.Length * 2;
        w.Write("RIFF"u8);
        w.Write(36 + dataBytes);
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(16);
        w.Write((short)1);
        w.Write((short)1);
        w.Write(Rate);
        w.Write(Rate * 2);
        w.Write((short)2);
        w.Write((short)16);
        w.Write("data"u8);
        w.Write(dataBytes);
        foreach (var s in pcm)
            w.Write(s);
        w.Flush();
        return ms.ToArray();
    }

    private const uint SndMemory = 0x0004, SndNoDefault = 0x0002;

    [DllImport("winmm.dll", SetLastError = true)]
    private static extern bool PlaySound(byte[] data, IntPtr module, uint flags);

    [DllImport("winmm.dll", EntryPoint = "PlaySound", SetLastError = true)]
    private static extern bool StopSound(IntPtr data, IntPtr module, uint flags);

    public static List<string> PiperVoices(ComputerConfig config)
    {
        var dir = Path.Combine(config.PiperPath ?? DataPaths.Piper, "voices");
        return Directory.Exists(dir) ? Directory.GetFiles(dir, "*.onnx").Select(Path.GetFileNameWithoutExtension).OfType<string>().ToList() : [];
    }
}
