using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

/// <summary>
/// Turns alert text into pleasant audio: a soft chime by priority, then the spoken line
/// (Windows voice, or a local Piper neural voice when enabled), at the configured volume.
/// Fast path for urgent lines: one synthesizer and one Piper process stay alive, fixed phrases
/// come pre-rendered from a <see cref="ClipCache"/>, and the chime plays while the rest of the
/// line is synthesized.
/// </summary>
public sealed class VoiceOutput : IDisposable
{
    private const int Rate = ClipCache.Rate;
    private const int SentenceGapMs = 250;
    private const int ChimeGapMs = 90;
    private readonly ILogger _logger;
    private readonly ClipCache _clips;

    /// <summary>Synthesizer and Piper process are used by one thread at a time (live speech or the pre-render).</summary>
    private readonly object _engine = new();
    private System.Speech.Synthesis.SpeechSynthesizer? _synth;
    private volatile string? _synthSetting = "\0"; // config.VoiceName the voice was resolved for
    private volatile string? _synthVoice;           // the voice selected in _synth
    private volatile PiperProcess? _piper;
    private string? _piperProblem;
    private int _liveWaiting;

    private string? _preparedKey;
    private CancellationTokenSource? _prerender;
    private Task? _prerenderTask;

    /// <param name="clipFolder">Where pre-rendered phrases are kept (null = the data folder's voice-clips).</param>
    public VoiceOutput(ILogger logger, string? clipFolder = null)
    {
        _logger = logger;
        _clips = new ClipCache(clipFolder ?? Path.Combine(DataPaths.Root, "voice-clips"));
    }

    /// <summary>The engine and voice a config resolves to (Piper only when it is installed and working).</summary>
    internal sealed record VoiceSpec(string Engine, string Voice, int Rate, string? PiperExe = null, string? PiperModel = null)
    {
        public string Key => ClipCache.Key(Engine, Voice, Rate);
        public string LengthScale => Math.Round(1.05 - Math.Clamp(Rate, -10, 10) * 0.025, 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Call before speaking (cheap when nothing changed): when the voice changed, switch the clip
    /// cache to it and pre-render its missing phrases in the background.
    /// </summary>
    public void Prepare(ComputerConfig config, CancellationToken stop = default)
    {
        if (!OperatingSystem.IsWindows() || stop.IsCancellationRequested) return;
        var spec = Resolve(config);
        if (spec is null || spec.Key == _preparedKey) return;
        _preparedKey = spec.Key;
        EndPrerender();
        if (stop.IsCancellationRequested) return;
        var cts = _prerender = CancellationTokenSource.CreateLinkedTokenSource(stop);
        _prerenderTask = Task.Run(() => Prerender(spec, cts.Token));
    }

    private void EndPrerender()
    {
        _prerender?.Cancel();
        _prerenderTask?.GetAwaiter().GetResult();
        _prerender?.Dispose();
        _prerender = null;
        _prerenderTask = null;
    }

    private void Prerender(VoiceSpec spec, CancellationToken ct)
    {
        try
        {
            if (ct.IsCancellationRequested) return;
            _clips.Use(spec.Key);
            var missing = _clips.Missing(spec.Key);
            if (missing.Count == 0) return;
            var started = Environment.TickCount64;
            var made = 0;
            foreach (var phrase in missing)
            {
                // Live speech goes first; the pre-render waits for a quiet moment
                while (Volatile.Read(ref _liveWaiting) > 0 && !ct.IsCancellationRequested) Thread.Sleep(50);
                if (ct.IsCancellationRequested) return;
                if (_clips.Has(spec.Key, phrase)) continue;
                var pcm = Synthesize(spec, phrase, ct);
                if (pcm is null || ct.IsCancellationRequested) return;
                _clips.Put(spec.Key, phrase, pcm);
                made++;
            }
            _logger.LogInformation("Voice clips: {Count} phrases pre-rendered for {Voice} in {Seconds:0.0} s", made, spec.Voice, (Environment.TickCount64 - started) / 1000.0);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Voice clip pre-render failed");
        }
    }

    /// <summary>
    /// Speak one line: chime (played while the speech is prepared), then the speech. Blocks until
    /// done. Returns false when <see cref="Stop"/> cut it off (an urgent line takes over).
    /// </summary>
    public bool Speak(string text, int priority, ComputerConfig config, long? generation = null)
    {
        if (!OperatingSystem.IsWindows()) return true;
        var gen = generation ?? Player.Generation;
        if (gen != Player.Generation) return false;
        var volume = Math.Clamp(config.Volume, 0.05, 1.0);
        var speechAt = Environment.TickCount64;
        if (config.Chimes)
        {
            var chime = Chimes[Math.Clamp(priority, 0, 2)];
            if (!Player.Start(Wav(Scale(chime, volume)), gen)) return false;
            speechAt += chime.Length * 1000L / Rate + ChimeGapMs;
        }
        var speech = SpeechPcm(text, config);
        if (!Player.WaitUntil(speechAt, gen)) return false;
        if (speech is not { Length: > 0 }) return true;
        if (!Player.Start(Wav(Scale(speech, volume)), gen)) return false;
        return Player.WaitUntil(Environment.TickCount64 + speech.Length * 1000L / Rate + 60, gen);
    }

    /// <summary>Cut off whatever is playing (an urgent alert takes over).</summary>
    public static void Stop() => Player.Stop();

    /// <summary>Changes on every <see cref="Stop"/>: take it before announcing what is playing, pass it to <see cref="Speak"/>.</summary>
    public static long Generation => Player.Generation;

    /// <summary>The spoken part of a line: cached sentences spliced with freshly synthesized ones.</summary>
    internal short[]? SpeechPcm(string text, ComputerConfig config)
    {
        Interlocked.Increment(ref _liveWaiting);
        try
        {
            var spec = Resolve(config);
            if (spec is null) return null;
            var plan = ClipCache.Plan(text);
            if (plan.Count == 0) return null;
            if (plan.Any(p => p.Cached))
            {
                var parts = new List<short[]>();
                foreach (var (part, cached) in plan)
                {
                    var pcm = cached ? _clips.Get(spec.Key, part) : null;
                    if (pcm is null)
                    {
                        pcm = Synthesize(spec, part);
                        if (pcm is not null && cached) _clips.Put(spec.Key, part, pcm);
                    }
                    if (pcm is null) { parts = null; break; }
                    parts.Add(pcm);
                }
                if (parts is not null) return Join(parts, SentenceGapMs);
            }
            return Synthesize(spec, text) ?? (spec.Engine == "piper" ? Synthesize(WindowsSpec(config), text) : null);
        }
        finally
        {
            Interlocked.Decrement(ref _liveWaiting);
        }
    }

    // ---- engines ----

    /// <summary>Piper when chosen, installed and working; otherwise the Windows voice.</summary>
    internal VoiceSpec? Resolve(ComputerConfig config)
    {
        if (config.VoiceEngine == "piper" && PiperSpec(config) is { } piper)
            return piper;
        return WindowsSpec(config);
    }

    private VoiceSpec? PiperSpec(ComputerConfig config)
    {
        var folder = config.PiperPath ?? DataPaths.Piper;
        var exe = Path.Combine(folder, "piper", "piper.exe");
        var model = Path.Combine(folder, "voices", config.PiperVoice + ".onnx");
        var spec = new VoiceSpec("piper", config.PiperVoice, Math.Clamp(config.VoiceRate, -10, 10), exe, model);
        string? problem = null;
        // Never run a program from a network share or removable drive
        if (!LocalFixedFolder(folder))
            problem = $"Piper path {folder} is not a folder on a local fixed drive";
        // Only the known voices: the name ends up in a file path
        else if (!Setup.DataSetup.Voices.ContainsKey(config.PiperVoice))
            problem = $"Unknown Piper voice {config.PiperVoice}";
        else if (!File.Exists(exe) || !File.Exists(model))
            problem = $"Piper not found at {exe} / {model}";
        // A voice from another revision crashes the pinned Piper: skip it until it is downloaded again
        else if (config.PiperPath is null && !Setup.DataSetup.VoiceCurrent(folder, config.PiperVoice))
            problem = $"Piper voice {config.PiperVoice} is not the pinned version (it is downloaded again)";
        else if (_piper is { Broken: true } p && p.Matches(exe, model, spec.LengthScale))
            problem = $"Piper cannot speak with {config.PiperVoice}";
        if (problem != _piperProblem)
        {
            _piperProblem = problem;
            if (problem is not null) _logger.LogWarning("{Problem}; using the Windows voice", problem);
        }
        return problem is null ? spec : null;
    }

    private VoiceSpec WindowsSpec(ComputerConfig config)
    {
        var rate = Math.Clamp(config.VoiceRate, -10, 10);
        if (config.VoiceName == _synthSetting)
            return new VoiceSpec("windows", _synthVoice ?? "default", rate); // resolved already: no wait for the engine
        lock (_engine)
        {
            // Resolve the voice once per setting, not per line
            if (config.VoiceName != _synthSetting && Synth() is { } synth)
            {
                var names = synth.GetInstalledVoices().Where(v => v.Enabled).Select(v => v.VoiceInfo.Name).OfType<string>().ToList();
                var voice = config.VoiceName is { } wanted && names.Contains(wanted) ? wanted : PreferredVoice(names);
                if (voice is not null && voice != _synthVoice)
                {
                    try { synth.SelectVoice(voice); _synthVoice = voice; }
                    catch (ArgumentException ex) { _logger.LogWarning(ex, "Windows voice {Voice} not available", voice); }
                }
                _synthSetting = config.VoiceName; // last: the lock-free fast path reads it
            }
            return new VoiceSpec("windows", _synthVoice ?? "default", rate);
        }
    }

    private System.Speech.Synthesis.SpeechSynthesizer? Synth()
    {
        if (_synth is not null || !OperatingSystem.IsWindows()) return _synth;
        try { _synth = new System.Speech.Synthesis.SpeechSynthesizer(); }
        catch (Exception ex) when (ex is PlatformNotSupportedException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Windows speech is not available");
        }
        return _synth;
    }

    /// <summary>PCM for one piece of text with exactly this voice (silence trimmed), or null.</summary>
    private short[]? Synthesize(VoiceSpec spec, string text, CancellationToken stop = default)
    {
        lock (_engine)
        {
            if (stop.IsCancellationRequested) return null;
            var pcm = spec.Engine == "piper" ? PiperPcm(spec, text) : WindowsPcm(spec, text);
            return pcm is null ? null : FadeEdges(TrimSilence(pcm));
        }
    }

    private short[]? WindowsPcm(VoiceSpec spec, string text)
    {
        if (!OperatingSystem.IsWindows() || Synth() is not { } synth)
            return null;
        try
        {
            if (spec.Voice != (_synthVoice ?? "default"))
                return null; // the voice changed under us: do not store another voice's audio under this key
            using var stream = new MemoryStream();
            synth.SetOutputToAudioStream(stream, new System.Speech.AudioFormat.SpeechAudioFormatInfo(Rate, System.Speech.AudioFormat.AudioBitsPerSample.Sixteen, System.Speech.AudioFormat.AudioChannel.Mono));
            try
            {
                // Calm pacing: slightly slower than default, short pauses at sentence breaks
                var ssmlRate = spec.Rate switch { < 0 => "slow", 0 => "medium", 1 => "medium", _ => "fast" };
                var body = System.Security.SecurityElement.Escape(text).Replace(". ", $". <break time=\"{SentenceGapMs}ms\"/> ");
                synth.SpeakSsml($"<speak version=\"1.0\" xmlns=\"http://www.w3.org/2001/10/synthesis\" xml:lang=\"en-GB\"><prosody rate=\"{ssmlRate}\" pitch=\"-5%\">{body}</prosody></speak>");
            }
            finally
            {
                synth.SetOutputToNull();
            }
            var bytes = stream.ToArray();
            var pcm = new short[bytes.Length / 2];
            Buffer.BlockCopy(bytes, 0, pcm, 0, pcm.Length * 2);
            return pcm;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or PlatformNotSupportedException or COMException)
        {
            _logger.LogWarning(ex, "Windows speech failed");
            return null;
        }
    }

    /// <summary>Local neural voice through the long-lived Piper process; null on any failure.</summary>
    private short[]? PiperPcm(VoiceSpec spec, string text)
    {
        if (spec.PiperExe is null || spec.PiperModel is null) return null;
        if (_piper is null || !_piper.Matches(spec.PiperExe, spec.PiperModel, spec.LengthScale))
        {
            _piper?.Dispose();
            _piper = new PiperProcess(spec.PiperExe, spec.PiperModel, spec.LengthScale, _logger);
        }
        return _piper.Synthesize(text);
    }

    /// <summary>Best-sounding installed Windows voice: the OneCore voices (Hazel, Susan, George) beat the older Desktop ones.</summary>
    private static string? PreferredVoice(List<string> names)
    {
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

    // ---- PCM helpers ----

    /// <summary>16-bit mono PCM from a WAV file, resampled to 22050 Hz if needed.</summary>
    internal static short[]? ReadWavMono16(byte[] wav)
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
                channels = Math.Max((short)1, BitConverter.ToInt16(wav, pos + 10));
                rate = BitConverter.ToInt32(wav, pos + 12);
                bits = BitConverter.ToInt16(wav, pos + 22);
            }
            else if (id == "data" && bits == 16)
            {
                var count = Math.Min(size, wav.Length - pos - 8) / 2 / channels;
                var pcm = new short[count];
                for (var i = 0; i < count; i++)
                    pcm[i] = BitConverter.ToInt16(wav, pos + 8 + i * 2 * channels);
                return rate == Rate ? pcm : Resample(pcm, rate, Rate);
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

    /// <summary>Cut the engine's leading and trailing silence (keeping 15 ms), so spliced pieces get even pauses.</summary>
    internal static short[] TrimSilence(short[] pcm, int threshold = 250)
    {
        var first = Array.FindIndex(pcm, s => Math.Abs((int)s) > threshold);
        if (first < 0) return pcm;
        var last = Array.FindLastIndex(pcm, s => Math.Abs((int)s) > threshold);
        var margin = Rate * 15 / 1000;
        var start = Math.Max(0, first - margin);
        var end = Math.Min(pcm.Length, last + 1 + margin);
        return pcm[start..end];
    }

    /// <summary>Pieces in order with a pause between them.</summary>
    internal static short[] Join(IReadOnlyList<short[]> parts, int gapMs)
    {
        var gap = Rate * gapMs / 1000;
        var result = new short[parts.Sum(p => p.Length) + gap * Math.Max(0, parts.Count - 1)];
        var pos = 0;
        for (var i = 0; i < parts.Count; i++)
        {
            if (i > 0) pos += gap;
            parts[i].CopyTo(result, pos);
            pos += parts[i].Length;
        }
        return result;
    }

    private static short[] Scale(short[] pcm, double volume)
    {
        var result = new short[pcm.Length];
        for (var i = 0; i < pcm.Length; i++)
            result[i] = (short)Math.Clamp(pcm[i] * volume, short.MinValue, short.MaxValue);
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

    private static readonly short[][] Chimes = [Chime(0), Chime(1), Chime(2)];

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

    internal static byte[] Wav(short[] pcm)
    {
        var dataBytes = pcm.Length * 2;
        var wav = new byte[44 + dataBytes];
        using var ms = new MemoryStream(wav);
        using var w = new BinaryWriter(ms);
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
        w.Flush();
        Buffer.BlockCopy(pcm, 0, wav, 44, dataBytes);
        return wav;
    }

    /// <summary>
    /// Asynchronous winmm playback from unmanaged memory, with a generation counter so a
    /// <see cref="Stop"/> between "decided to play" and "started" still wins.
    /// </summary>
    private static class Player
    {
        private static readonly object Lock = new();
        private static long _generation;
        private static IntPtr _buffer;

        public static long Generation { get { lock (Lock) return _generation; } }

        /// <summary>Start playing (replacing any sound); false when stopped since <paramref name="generation"/>.</summary>
        public static bool Start(byte[] wav, long generation)
        {
            lock (Lock)
            {
                if (generation != _generation) return false;
                // Stop the previous sound before freeing its memory
                StopSound(IntPtr.Zero, IntPtr.Zero, 0);
                Release();
                _buffer = Marshal.AllocHGlobal(wav.Length);
                Marshal.Copy(wav, 0, _buffer, wav.Length);
                PlaySound(_buffer, IntPtr.Zero, SndMemory | SndAsync | SndNoDefault);
                return true;
            }
        }

        /// <summary>Wait until a moment (TickCount64); false when stopped in the meantime.</summary>
        public static bool WaitUntil(long tick, long generation)
        {
            lock (Lock)
            {
                while (generation == _generation)
                {
                    var left = tick - Environment.TickCount64;
                    if (left <= 0) return true;
                    Monitor.Wait(Lock, (int)Math.Min(left, int.MaxValue));
                }
                return false;
            }
        }

        public static void Stop()
        {
            lock (Lock)
            {
                _generation++;
                StopSound(IntPtr.Zero, IntPtr.Zero, 0);
                Release();
                Monitor.PulseAll(Lock);
            }
        }

        private static void Release()
        {
            if (_buffer == IntPtr.Zero) return;
            Marshal.FreeHGlobal(_buffer);
            _buffer = IntPtr.Zero;
        }
    }

    private const uint SndMemory = 0x0004, SndNoDefault = 0x0002, SndAsync = 0x0001;

    [DllImport("winmm.dll", SetLastError = true)]
    private static extern bool PlaySound(IntPtr data, IntPtr module, uint flags);

    [DllImport("winmm.dll", EntryPoint = "PlaySound", SetLastError = true)]
    private static extern bool StopSound(IntPtr data, IntPtr module, uint flags);

    public static List<string> PiperVoices(ComputerConfig config)
    {
        var dir = Path.Combine(config.PiperPath ?? DataPaths.Piper, "voices");
        return Directory.Exists(dir) ? Directory.GetFiles(dir, "*.onnx").Select(Path.GetFileNameWithoutExtension).OfType<string>().ToList() : [];
    }

    public void Dispose()
    {
        Stop();
        EndPrerender();
        lock (_engine)
        {
            _piper?.Dispose();
            _piper = null;
            _synth?.Dispose();
            _synth = null;
        }
    }
}
