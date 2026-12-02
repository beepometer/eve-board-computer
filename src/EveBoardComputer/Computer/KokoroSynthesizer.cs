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
    short[]? Synthesize(string text, KokoroVoice voice, Func<bool> interrupted);
}

/// <summary>One engine per host, with background model setup and serialized native inference.</summary>
internal sealed class KokoroSynthesizer(ComputerOptions options, IHttpClientFactory http, ILogger<KokoroSynthesizer> logger)
    : IKokoroSynthesizer, IDisposable
{
    private readonly object _setupGate = new();
    private readonly object _engine = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly KokoroModel _model = new(options.Folder, http, logger);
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

            var folder = await _model.EnsureAsync(_stop.Token);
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
            try
            {
                if (GetHandle(tts).Handle == IntPtr.Zero || tts.SampleRate != ShipVoiceEffect.InputRate ||
                    tts.NumSpeakers <= KokoroVoice.George.Id)
                    throw new InvalidDataException("The Kokoro engine could not open the expected model.");
                logger.LogInformation("Kokoro initialized at {Rate} Hz in {ElapsedMs:0.0} ms", tts.SampleRate,
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds);

                started = Stopwatch.GetTimestamp();
                _ = Render(KokoroVoice.George, () => _stop.IsCancellationRequested,
                    (callback, interrupted) => Generate(tts, "Gate danger reported.", KokoroVoice.George, callback, interrupted));
                _stop.Token.ThrowIfCancellationRequested();
                logger.LogDebug("Kokoro warm-up took {ElapsedMs:0.0} ms", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
            catch
            {
                tts.Dispose();
                throw;
            }
            Volatile.Write(ref _tts, tts);
            return true;
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return false; }
        catch (Exception ex)
        {
            if (_model.ArchiveRetryExhausted)
            {
                _retryAfter = long.MaxValue;
                logger.LogWarning(ex, "Kokoro archive verification failed three times. Using system speech until restart");
            }
            else
            {
                var archiveDelay = _model.ArchiveRetryDelay;
                _retryAfter = Environment.TickCount64 + Math.Max(30_000, (long)Math.Ceiling(archiveDelay.TotalMilliseconds));
                if (archiveDelay > TimeSpan.Zero && ex is InvalidOperationException)
                    logger.LogDebug(ex, "Kokoro archive verification will retry on a later alert");
                else
                    logger.LogWarning(ex, "Kokoro setup failed. Using system speech and retrying on a later alert");
            }
            return false;
        }
    }

    // The 1.13.8 binding does not expose the creation result. Its query methods
    // dereference the native handle, including when SherpaOnnxCreateOfflineTts returns null.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_handle")]
    private static extern ref HandleRef GetHandle(OfflineTts tts);

    public short[]? Synthesize(string text, KokoroVoice voice, Func<bool> interrupted)
        => Render(voice, interrupted, (callback, canceled) => _tts is { } tts
            ? Generate(tts, text, voice, callback, canceled) : null);

    internal short[]? Render(KokoroVoice voice, Func<bool> interrupted,
        Func<OfflineTtsCallbackProgressWithArg, Func<bool>, (float[] Samples, int Rate)?> generate)
    {
        var started = Stopwatch.GetTimestamp();
        bool Canceled() => _stop.IsCancellationRequested || interrupted();
        try
        {
            if (Canceled() || !Monitor.TryEnter(_engine, TimeSpan.FromMilliseconds(150))) return null;
            (float[] Samples, int Rate)? audio;
            try
            {
                if (Canceled()) return null;
                audio = generate((_, _, _, _) => Canceled() ? 0 : 1, Canceled);
            }
            finally { Monitor.Exit(_engine); }
            if (Canceled() || audio is not { } generated) return null;
            ShipVoiceEffect.CompensateSherpaSpectrum(generated.Samples);
            var pcm = ShipVoiceEffect.Render(generated.Samples, generated.Rate, voice.HighPass, voice.DeEss);
            if (Array.TrueForAll(pcm, static sample => sample == 0))
                throw new InvalidDataException("Kokoro returned silent audio.");
            return pcm;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Kokoro {Voice} synthesis failed. Using system speech", voice.Name);
            return null;
        }
        finally
        {
            logger.LogDebug("Kokoro {Voice} render attempt took {ElapsedMs:0.0} ms",
                voice.Name, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    private static (float[] Samples, int Rate)? Generate(OfflineTts tts, string text, KokoroVoice voice,
        OfflineTtsCallbackProgressWithArg callback, Func<bool> interrupted)
    {
        var config = new OfflineTtsGenerationConfig { Sid = voice.Id, Speed = voice.Speed };
        config.Extra["lang"] = voice.EspeakVoice;
        var audio = tts.GenerateWithConfig(text, config, callback);
        try
        {
            if (interrupted()) return null;
            if (audio.Handle == IntPtr.Zero || audio.NumSamples <= 0)
                throw new InvalidDataException("Kokoro returned no audio.");
            return (audio.Samples, audio.SampleRate);
        }
        finally { audio.Dispose(); }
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
