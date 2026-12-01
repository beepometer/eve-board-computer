using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class VoiceOutput : IDisposable
{
    private const int Rate = ClipCache.Rate;
    private const int SentenceGapMs = 250;
    private readonly ILogger _logger;
    private readonly IKokoroSynthesizer? _kokoro;
    private readonly ClipCache _clips;
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<KokoroVoice, Task<bool>> _prerenders = [];
    private volatile KokoroVoice? _selected;
    private int _liveWaiting;

    public VoiceOutput(ILogger logger, string? clipFolder = null) : this(logger, clipFolder, null) { }

    internal VoiceOutput(ILogger logger, string? clipFolder, IKokoroSynthesizer? kokoro)
    {
        _logger = logger;
        _kokoro = kokoro;
        _clips = new ClipCache(clipFolder ?? Path.Combine(DataPaths.Root, "voice-clips"));
    }

    /// <summary>Speak one line, returning false if stopped by a newer alert.</summary>
    public bool Speak(string text, double volume, long? generation = null, string speechVoice = "George")
    {
        var expected = generation ?? Generation;
        if (expected != Generation) return false;
        if (volume <= 0) return true;
        return Speak(text, speechVoice, pcm => PlayPcm(Scale(pcm, volume), expected),
            () => SpeakSystem(text, volume, expected), () => expected != Generation);
    }

    internal bool Speak(string text, string speechVoice, Func<short[], bool> playPcm, Func<bool> playSystem,
        Func<bool> interrupted)
    {
        if (interrupted()) return false;
        var voice = _selected = KokoroVoice.Select(speechVoice);
        if (_kokoro is { } kokoro && voice is not null)
        {
            short[]? pcm = null;
            Interlocked.Increment(ref _liveWaiting);
            try
            {
                PrepareKokoro(kokoro, voice);
                if (kokoro.IsReady)
                    pcm = RenderLine(text, KokoroKey(voice), SynthesizeLive, interrupted);
            }
            finally { Interlocked.Decrement(ref _liveWaiting); }
            if (pcm is { Length: > 0 }) return !interrupted() && playPcm(pcm);

            short[]? SynthesizeLive(string part)
            {
                var started = Stopwatch.GetTimestamp();
                var clip = kokoro.Synthesize(part, voice, _stop.Token);
                _logger.LogInformation("Kokoro {Voice} live synthesis took {ElapsedMs:0.0} ms",
                    voice.Name, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                return clip;
            }
        }
        return !interrupted() && playSystem();
    }

    private void PrepareKokoro(IKokoroSynthesizer kokoro, KokoroVoice voice)
    {
        var key = KokoroKey(voice);
        if (_prerenders.TryGetValue(voice, out var current) &&
            (!current.IsCompleted || current.IsCompletedSuccessfully && current.Result && _clips.Current == key))
            return;
        var preparation = kokoro.PrepareAsync();
        var stop = _stop.Token;
        _prerenders[voice] = Task.Run(async () =>
        {
            try
            {
                if (!await preparation.WaitAsync(stop)) return false;
                return Prerender(key, (text, ct) => kokoro.Synthesize(text, voice, ct),
                    () => _selected == voice, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return false; }
        });
    }

    private static string KokoroKey(KokoroVoice voice) => ClipCache.Key("kokoro-v1.0-int8", voice.Speaker, "ship");

    private bool Prerender(string key, Func<string, CancellationToken, short[]?> synthesize,
        Func<bool> selected, CancellationToken ct)
    {
        try
        {
            if (ct.IsCancellationRequested || !selected()) return false;
            _clips.Use(key);
            var missing = _clips.Missing(key);
            if (missing.Count == 0) return true;
            var started = Environment.TickCount64;
            var made = 0;
            foreach (var phrase in missing)
            {
                // Let live speech take the engine between pre-rendered phrases.
                while (Volatile.Read(ref _liveWaiting) > 0 && !ct.IsCancellationRequested && selected())
                    ct.WaitHandle.WaitOne(50);
                if (ct.IsCancellationRequested || !selected()) return false;
                if (_clips.Has(key, phrase)) continue;
                if (synthesize(phrase, ct) is not { } pcm) continue;
                if (ct.IsCancellationRequested) return false;
                _clips.Put(key, phrase, pcm);
                made++;
            }
            _logger.LogInformation("Voice clips: {Count} phrases pre-rendered for {Voice} in {Seconds:0.0} s",
                made, key, (Environment.TickCount64 - started) / 1000.0);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Voice clip pre-render failed");
            return false;
        }
    }

    private short[]? RenderLine(string text, string key, Func<string, short[]?> synthesize, Func<bool> interrupted)
    {
        var plan = ClipCache.Plan(text);
        if (plan.Count == 0) return null;
        var parts = new List<short[]>(plan.Count);
        foreach (var (part, cached) in plan)
        {
            if (interrupted()) return null;
            var pcm = cached ? _clips.Get(key, part) : null;
            if (pcm is null)
            {
                pcm = synthesize(part);
                if (pcm is null) return null;
                if (cached) _clips.Put(key, part, pcm);
            }
            parts.Add(pcm);
        }
        return parts.Count == 1 ? parts[0] : Join(parts, SentenceGapMs);
    }

    public void Dispose()
    {
        Stop();
        _stop.Cancel();
        Task.WhenAll(_prerenders.Values).GetAwaiter().GetResult();
        DisposeSystem();
        _stop.Dispose();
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

}
