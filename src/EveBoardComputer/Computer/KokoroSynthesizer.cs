using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using SherpaOnnx;

namespace EveBoardComputer.Computer;

internal sealed record KokoroVoice(string Name, string Speaker, int Id, string EspeakVoice, float Speed, int HighPass, bool DeEss)
{
    // eSpeak's British English (en-gb) voice file is named "en".
    internal static readonly KokoroVoice George = new("George", "bm_george", 26, "en", 1.1f, 200, false);
    internal static readonly KokoroVoice Nicole = new("Nicole", "af_nicole", 6, "en-US", 1.15f, 160, true);
    internal const string System = "System";

    internal static string Normalize(string? voice) => voice?.Trim().ToLowerInvariant() switch
    {
        "nicole" => Nicole.Name,
        "system" => System,
        _ => George.Name
    };

    internal static KokoroVoice? Select(string voice) => Normalize(voice) switch
    {
        System => null,
        "Nicole" => Nicole,
        _ => George
    };
}

internal interface IKokoroSynthesizer
{
    bool IsReady { get; }
    Task<bool> PrepareAsync();
    short[]? Synthesize(string text, KokoroVoice voice, CancellationToken stop);
}

/// <summary>One engine per host, with background model setup and serialized native inference.</summary>
internal sealed class KokoroSynthesizer(ComputerOptions options, IHttpClientFactory http, ILogger<KokoroSynthesizer> logger)
    : IKokoroSynthesizer, IDisposable
{
    private readonly object _setupGate = new();
    private readonly object _engine = new();
    private readonly CancellationTokenSource _stop = new();
    private Task<bool>? _preparation;
    private long _retryAfter;
    private OfflineTts? _tts;
    private bool _disposed;

    public bool IsReady => Volatile.Read(ref _tts) is not null;

    public Task<bool> PrepareAsync()
    {
        lock (_setupGate)
        {
            if (_disposed) return Task.FromResult(false);
            if (_preparation is null || (_preparation.IsCompletedSuccessfully && !_preparation.Result &&
                Environment.TickCount64 >= _retryAfter))
                _preparation = Task.Run(LoadAsync);
            return _preparation;
        }
    }

    private async Task<bool> LoadAsync()
    {
        try
        {
            // Probe before construction: the binding's finalizer also calls into the native library.
            if (!NativeLibrary.TryLoad("sherpa-onnx-c-api", typeof(OfflineTts).Assembly, null, out var native))
                throw new DllNotFoundException("Could not load the sherpa-onnx native runtime.");
            NativeLibrary.Free(native);

            var folder = await new KokoroModel(options.Folder, http, logger).EnsureAsync(_stop.Token);
            _stop.Token.ThrowIfCancellationRequested();
            var started = Stopwatch.GetTimestamp();
            var config = new OfflineTtsConfig();
            config.Model.NumThreads = Math.Clamp(Environment.ProcessorCount, 1, 4);
            config.Model.Kokoro.Model = Path.Combine(folder, "model.int8.onnx");
            config.Model.Kokoro.Voices = Path.Combine(folder, "voices.bin");
            config.Model.Kokoro.Tokens = Path.Combine(folder, "tokens.txt");
            config.Model.Kokoro.DataDir = Path.Combine(folder, "espeak-ng-data");
            config.Model.Kokoro.Lang = KokoroVoice.George.EspeakVoice;
            var tts = new OfflineTts(config);
            if (GetHandle(tts).Handle == IntPtr.Zero || tts.SampleRate != ShipVoiceEffect.InputRate || tts.NumSpeakers <= KokoroVoice.George.Id)
            {
                tts.Dispose();
                throw new InvalidDataException("The Kokoro engine could not open the expected model.");
            }
            logger.LogInformation("Kokoro initialized at {Rate} Hz in {ElapsedMs:0} ms", tts.SampleRate,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            Volatile.Write(ref _tts, tts);
            return true;
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _retryAfter = Environment.TickCount64 + 30_000;
            logger.LogWarning(ex, "Kokoro setup failed. Using system speech and retrying on a later alert");
            return false;
        }
    }

    // The 1.13.8 binding does not expose the creation result. Its query methods
    // dereference the native handle, including when SherpaOnnxCreateOfflineTts returns null.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_handle")]
    private static extern ref HandleRef GetHandle(OfflineTts tts);

    public short[]? Synthesize(string text, KokoroVoice voice, CancellationToken stop)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            float[] samples;
            int rate;
            lock (_engine)
            {
                if (_tts is not { } tts || stop.IsCancellationRequested) return null;
                var config = new OfflineTtsGenerationConfig { Sid = voice.Id, Speed = voice.Speed };
                config.Extra["lang"] = voice.EspeakVoice;
                var audio = tts.GenerateWithConfig(text, config, static (_, _, _, _) => 1);
                try
                {
                    if (audio.Handle == IntPtr.Zero || audio.NumSamples <= 0)
                        throw new InvalidDataException("Kokoro returned no audio.");
                    samples = audio.Samples;
                    rate = audio.SampleRate;
                }
                finally { audio.Dispose(); }
            }
            if (stop.IsCancellationRequested) return null;
            var pcm = ShipVoiceEffect.Render(samples, rate, voice.HighPass, voice.DeEss);
            if (Array.TrueForAll(pcm, sample => sample == 0))
                throw new InvalidDataException("Kokoro returned silent audio.");
            return pcm;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogWarning(ex, "Kokoro {Voice} synthesis failed. Using system speech", voice.Name);
            return null;
        }
        finally
        {
            logger.LogDebug("Kokoro {Voice} sentence synthesized in {ElapsedMs:0.0} ms",
                voice.Name, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    public void Dispose()
    {
        Task<bool>? preparation;
        lock (_setupGate)
        {
            if (_disposed) return;
            _disposed = true;
            preparation = _preparation;
        }
        _stop.Cancel();
        preparation?.GetAwaiter().GetResult();
        lock (_engine)
        {
            _tts?.Dispose();
            Volatile.Write(ref _tts, null);
        }
        _stop.Dispose();
    }
}
