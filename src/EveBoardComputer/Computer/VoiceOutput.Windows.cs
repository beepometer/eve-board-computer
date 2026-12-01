using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class VoiceOutput
{
    private readonly object _engine = new();
    private System.Speech.Synthesis.SpeechSynthesizer? _synth;
    private string? _systemVoiceKey;
    private Task<bool>? _systemPrerender;

    private bool SpeakSystem(string text, double volume, long generation)
    {
        if (!OperatingSystem.IsWindows()) return true;
        short[]? pcm;
        bool Interrupted() => generation != Generation;
        Interlocked.Increment(ref _liveWaiting);
        try { pcm = RenderSystem(text, Interrupted); }
        finally { Interlocked.Decrement(ref _liveWaiting); }
        if (Interrupted()) return false;
        return pcm is not { Length: > 0 } || PlayPcm(Scale(pcm, volume), generation);
    }

    private short[]? RenderSystem(string text, Func<bool> interrupted)
    {
        if (_systemVoiceKey is null)
        {
            lock (_engine)
            {
                if (Synth() is not { } synth) return null;
                _systemVoiceKey = ClipCache.Key(synth.Voice.Name ?? "default");
            }
        }

        var key = _systemVoiceKey;
        if (_systemPrerender is null ||
            (_systemPrerender.IsCompletedSuccessfully && (!_systemPrerender.Result || _clips.Current != key)))
        {
            var stop = _stop.Token;
            _systemPrerender = Task.Run(() => Prerender(key, SynthesizeSystem,
                () => _selected is null || _kokoro is not { IsReady: true }, stop));
        }

        var pcm = RenderLine(text, key, part => SynthesizeSystem(part), interrupted);
        return pcm ?? (interrupted() ? null : SynthesizeSystem(text));
    }

    private static bool PlayPcm(short[] pcm, long generation)
    {
        if (!OperatingSystem.IsWindows()) return true;
        if (!Player.Start(Wav(pcm), generation)) return false;
        return Player.WaitUntil(Environment.TickCount64 + pcm.Length * 1000L / Rate + 60, generation);
    }

    /// <summary>Cut off whatever is playing (an urgent alert takes over).</summary>
    public static void Stop()
    {
        if (OperatingSystem.IsWindows()) Player.Stop();
    }

    /// <summary>Changes on every <see cref="Stop"/>: take it before announcing what is playing, pass it to <see cref="Speak"/>.</summary>
    public static long Generation => Player.Generation;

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
    private short[]? SynthesizeSystem(string text, CancellationToken stop = default)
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
                if (!PlaySound(_buffer, IntPtr.Zero, SndMemory | SndAsync | SndNoDefault))
                {
                    Release();
                    throw new InvalidOperationException("Windows could not start PCM playback.");
                }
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

    private void DisposeSystem()
    {
        _systemPrerender?.GetAwaiter().GetResult();
        lock (_engine)
        {
            _synth?.Dispose();
            _synth = null;
        }
    }
}
