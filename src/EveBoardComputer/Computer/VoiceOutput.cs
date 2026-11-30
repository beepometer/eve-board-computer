using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

/// <summary>Windows speech with cached urgent phrases and interruptible playback.</summary>
public sealed class VoiceOutput : IDisposable
{
    private const int Rate = ClipCache.Rate;
    private const int SentenceGapMs = 250;
    private readonly ILogger _logger;
    private readonly ClipCache _clips;

    /// <summary>The synthesizer is used by one thread at a time (live speech or the pre-render).</summary>
    private readonly object _engine = new();
    private System.Speech.Synthesis.SpeechSynthesizer? _synth;
    private int _liveWaiting;
    private string? _voiceKey;

    private CancellationTokenSource? _prerender;
    private Task? _prerenderTask;

    /// <param name="clipFolder">Where pre-rendered phrases are kept (null = the data folder's voice-clips).</param>
    public VoiceOutput(ILogger logger, string? clipFolder = null)
    {
        _logger = logger;
        _clips = new ClipCache(clipFolder ?? Path.Combine(DataPaths.Root, "voice-clips"));
    }

    public void Prepare(CancellationToken stop = default)
    {
        if (_prerender is not null || stop.IsCancellationRequested) return;
        string key;
        lock (_engine)
        {
            if (Synth() is not { } synth) return;
            _voiceKey = key = ClipCache.Key(synth.Voice.Name ?? "default");
        }
        _prerender = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var token = _prerender.Token;
        _prerenderTask = Task.Run(() => Prerender(key, token));
    }

    private void EndPrerender()
    {
        _prerender?.Cancel();
        _prerenderTask?.GetAwaiter().GetResult();
        _prerender?.Dispose();
        _prerender = null;
        _prerenderTask = null;
    }

    private void Prerender(string key, CancellationToken ct)
    {
        try
        {
            if (ct.IsCancellationRequested) return;
            _clips.Use(key);
            var missing = _clips.Missing(key);
            if (missing.Count == 0) return;
            var started = Environment.TickCount64;
            var made = 0;
            foreach (var phrase in missing)
            {
                // Live speech goes first; the pre-render waits for a quiet moment
                while (Volatile.Read(ref _liveWaiting) > 0 && !ct.IsCancellationRequested) Thread.Sleep(50);
                if (ct.IsCancellationRequested) return;
                if (_clips.Has(key, phrase)) continue;
                var pcm = Synthesize(phrase, ct);
                if (pcm is null || ct.IsCancellationRequested) return;
                _clips.Put(key, phrase, pcm);
                made++;
            }
            _logger.LogInformation("Voice clips: {Count} phrases pre-rendered in {Seconds:0.0} s", made, (Environment.TickCount64 - started) / 1000.0);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Voice clip pre-render failed");
        }
    }

    /// <summary>
    /// Speak one line. Blocks until done. Returns false when <see cref="Stop"/> cut it off (an urgent line takes over).
    /// </summary>
    public bool Speak(string text, double volume, long? generation = null)
    {
        if (!OperatingSystem.IsWindows()) return true;
        var gen = generation ?? Player.Generation;
        if (gen != Player.Generation) return false;
        if (volume <= 0) return true;
        var speech = SpeechPcm(text);
        if (speech is not { Length: > 0 }) return true;
        if (!Player.Start(Wav(Scale(speech, volume)), gen)) return false;
        return Player.WaitUntil(Environment.TickCount64 + speech.Length * 1000L / Rate + 60, gen);
    }

    /// <summary>Cut off whatever is playing (an urgent alert takes over).</summary>
    public static void Stop() => Player.Stop();

    /// <summary>Changes on every <see cref="Stop"/>: take it before announcing what is playing, pass it to <see cref="Speak"/>.</summary>
    public static long Generation => Player.Generation;

    /// <summary>The spoken part of a line: cached sentences spliced with freshly synthesized ones.</summary>
    internal short[]? SpeechPcm(string text)
    {
        Interlocked.Increment(ref _liveWaiting);
        try
        {
            if (_voiceKey is not { } key) return null;
            var plan = ClipCache.Plan(text);
            if (plan.Count == 0) return null;
            if (plan.Any(p => p.Cached))
            {
                var parts = new List<short[]>();
                foreach (var (part, cached) in plan)
                {
                    var pcm = cached ? _clips.Get(key, part) : null;
                    if (pcm is null)
                    {
                        pcm = Synthesize(part);
                        if (pcm is not null && cached) _clips.Put(key, part, pcm);
                    }
                    if (pcm is null) { parts = null; break; }
                    parts.Add(pcm);
                }
                if (parts is not null) return Join(parts, SentenceGapMs);
            }
            return Synthesize(text);
        }
        finally
        {
            Interlocked.Decrement(ref _liveWaiting);
        }
    }

    private System.Speech.Synthesis.SpeechSynthesizer? Synth()
    {
        if (_synth is not null || !OperatingSystem.IsWindows()) return _synth;
        try { _synth = new System.Speech.Synthesis.SpeechSynthesizer(); }
        catch (Exception ex) when (ex is PlatformNotSupportedException or InvalidOperationException or COMException)
        {
            _logger.LogWarning(ex, "Windows speech is not available");
        }
        return _synth;
    }

    /// <summary>PCM for one piece of text with exactly this voice (silence trimmed), or null.</summary>
    private short[]? Synthesize(string text, CancellationToken stop = default)
    {
        lock (_engine)
        {
            if (stop.IsCancellationRequested) return null;
            var pcm = WindowsPcm(text);
            return pcm is null ? null : FadeEdges(TrimSilence(pcm));
        }
    }

    private short[]? WindowsPcm(string text)
    {
        if (!OperatingSystem.IsWindows() || Synth() is not { } synth)
            return null;
        try
        {
            using var stream = new MemoryStream();
            synth.SetOutputToAudioStream(stream, new System.Speech.AudioFormat.SpeechAudioFormatInfo(Rate, System.Speech.AudioFormat.AudioBitsPerSample.Sixteen, System.Speech.AudioFormat.AudioChannel.Mono));
            try
            {
                // Add short pauses at sentence breaks.
                var language = synth.Voice.Culture?.Name is { Length: > 0 } culture ? culture : "en-US";
                var body = System.Security.SecurityElement.Escape(text)!.Replace(". ", $". <break time=\"{SentenceGapMs}ms\"/> ");
                synth.SpeakSsml($"<speak version=\"1.0\" xmlns=\"http://www.w3.org/2001/10/synthesis\" xml:lang=\"{language}\"><prosody rate=\"medium\" pitch=\"-5%\">{body}</prosody></speak>");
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

    public void Dispose()
    {
        Stop();
        EndPrerender();
        lock (_engine)
        {
            _synth?.Dispose();
            _synth = null;
        }
    }
}
