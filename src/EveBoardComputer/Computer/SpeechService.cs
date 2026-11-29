using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

/// <summary>
/// Everything that leaves the PC as sound or light: the spoken queue (through the
/// <see cref="SpeechArbiter"/>), ducking EVE while speaking, and urgent alerts to the phone and the lights.
/// </summary>
public sealed class SpeechService : IBoardFeature, ISpeechOutput
{
    private readonly SettingsStore _settings;
    private readonly ComputerOptions _options;
    private readonly ILogger _logger;

    // Every line keeps the time it was raised: one that waited (for example while this instance was passive) is dropped, not spoken late
    private readonly Channel<SpeechArbiter.Item> _queue = Channel.CreateBounded<SpeechArbiter.Item>(new BoundedChannelOptions(200) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly SpeechArbiter _arbiter = new();
    private readonly Dictionary<string, DateTime> _ambientSent = [];
    private readonly SemaphoreSlim _signal = new(0);
    private volatile int _playingPriority = -1;
    private long _lastCombatTicks = DateTime.MinValue.Ticks;
    private Ambient? _ambient;

    private readonly TimeProvider _time;

    /// <summary>The engine's clock (a fake one in replay tests).</summary>
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public SpeechService(SettingsStore settings, ComputerOptions options, ILogger<SpeechService> logger, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _settings = settings;
        _options = options;
        _logger = logger;
    }

    public string Name => "speech";

    internal Ambient Ambient => LazyInitializer.EnsureInitialized(ref _ambient, () => new Ambient(_logger, new HttpClient { Timeout = TimeSpan.FromSeconds(10), DefaultRequestHeaders = { { "User-Agent", "EVEBoardComputer/1.0" } } }, _options.Folder));

    /// <summary>Queue a line (the arbiter decides when, and drops it once stale).</summary>
    public void Enqueue(SpeechArbiter.Item item) => _queue.Writer.TryWrite(item);

    /// <param name="raisedAt">When the line was asked for (a remote caller's time); lines that waited too long are dropped.</param>
    public void Say(string text, int priority = 1, DateTime? raisedAt = null)
        => Enqueue(new SpeechArbiter.Item(text, priority, "say", raisedAt ?? Now));

    /// <summary>Combat seen in the game log at this time (keeps lesser lines for quiet moments).</summary>
    public void NoteCombat(DateTime at)
    {
        long seen;
        do
        {
            seen = Interlocked.Read(ref _lastCombatTicks);
            if (at.Ticks <= seen) return;
        } while (Interlocked.CompareExchange(ref _lastCombatTicks, at.Ticks, seen) != seen);
    }

    /// <summary>Combat seen in the gamelog within the last 30 seconds.</summary>
    private bool InCombat => Now - new DateTime(Interlocked.Read(ref _lastCombatTicks), DateTimeKind.Utc) < TimeSpan.FromSeconds(30);

    /// <summary>Urgent alerts to the phone (when away) and the lights, at most every 30 s per alert type.</summary>
    public void BeyondSpeakers(string kind, string text, string key)
    {
        lock (_ambientSent)
        {
            if (_ambientSent.TryGetValue(key, out var last) && Now - last < TimeSpan.FromSeconds(30)) return;
            _ambientSent[key] = Now;
        }
        var c = _settings.Current;
        if (!string.IsNullOrWhiteSpace(c.PushUrl) && (c.PushIdleMinutes <= 0 || Ambient.Idle() >= TimeSpan.FromMinutes(c.PushIdleMinutes)))
            _ = Ambient.PushAsync(c.PushUrl, $"EVE: {kind}", text, urgent: true, CancellationToken.None);
        if (!string.IsNullOrWhiteSpace(c.HueBridge) && !string.IsNullOrWhiteSpace(c.HueKey))
            _ = Ambient.HueFlashAsync(c.HueBridge, c.HueKey, c.HueGroup, CancellationToken.None);
    }

    /// <summary>
    /// Two cooperating loops: one takes alerts in and cuts off a lesser line when an urgent one
    /// arrives; the other speaks whatever the arbiter says is due (see <see cref="SpeechArbiter"/>).
    /// </summary>
    public Task RunAsync(CancellationToken stop)
    {
        if (!OperatingSystem.IsWindows())
            return Task.CompletedTask;
        return RunWorkersAsync(IntakeLoop, SpeakLoop, stop);
    }

    internal static async Task RunWorkersAsync(Func<CancellationToken, Task> intake,
        Func<CancellationToken, Task> playback, CancellationToken stop)
    {
        using var pair = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var reading = Run(intake);
        var speaking = Run(playback);
        var first = await Task.WhenAny(reading, speaking);
        try
        {
            pair.Cancel();
        }
        finally
        {
            // The supervisor can start another pair only after both workers have stopped.
            await Task.WhenAll(reading, speaking).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await first;
        var sibling = first == reading ? speaking : reading;
        if (sibling.IsFaulted) await sibling;

        async Task Run(Func<CancellationToken, Task> worker) => await worker(pair.Token);
    }

    private async Task IntakeLoop(CancellationToken stop)
    {
        while (await _queue.Reader.WaitToReadAsync(stop))
            while (_queue.Reader.TryRead(out var item))
            {
                if (SpeechArbiter.Stale(item, Now))
                {
                    _logger.LogDebug("Dropped a stale line ({Kind}, raised {At:HH:mm:ss}Z)", item.Kind, item.At);
                    continue;
                }
                if (_arbiter.Add(item, _playingPriority))
                    VoiceOutput.Stop();
                _signal.Release();
            }
    }

    private async Task SpeakLoop(CancellationToken stop)
    {
        using var voice = new VoiceOutput(_logger, Path.Combine(_options.Folder, "voice-clips"));
        using var cut = stop.Register(VoiceOutput.Stop);
        using var restore = Ambient.RestoreAtExit(); // EVE's volume back at exit, and now if a run died while ducked
        while (!stop.IsCancellationRequested)
        {
            await Cadence.WaitAsync(_signal, _arbiter.WaitHint(Now), _time, stop);
            var config = _settings.Current;
            if (!config.Voice)
            {
                Ambient.RestoreEve();
                continue;
            }
            voice.Prepare(config); // pre-renders the urgent phrases when the voice changed
            await PlayBatchAsync(_arbiter.Take(Now, InCombat), PlayLine, Ambient.RestoreEve);

            async Task<bool> PlayLine(string text, int priority)
            {
                try
                {
                    var generation = VoiceOutput.Generation; // before _playingPriority: an interrupt from now on counts
                    _playingPriority = priority;
                    if (config.DuckEve) Ambient.DuckEve(config.DuckLevel);
                    // Cut off by an urgent line: leave the rest of this batch, speak that one next
                    return await Task.Run(() => voice.Speak(text, priority, config, generation), stop);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Speech failed");
                    return true;
                }
                finally
                {
                    _playingPriority = -1;
                }
            }
        }
    }

    internal static async Task PlayBatchAsync(List<(string Text, int Priority)> lines,
        Func<string, int, Task<bool>> play, Action playbackIdle)
    {
        try
        {
            foreach (var (text, priority) in lines)
                if (!await play(text, priority)) break;
        }
        finally
        {
            playbackIdle();
        }
    }

    /// <summary>Enabled Windows (SAPI) voices installed on this PC.</summary>
    public static List<string> WindowsVoiceNames()
    {
        if (!OperatingSystem.IsWindows()) return [];
        try
        {
            using var synth = new System.Speech.Synthesis.SpeechSynthesizer();
            return synth.GetInstalledVoices().Where(v => v.Enabled).Select(v => v.VoiceInfo.Name).OfType<string>().ToList();
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or InvalidOperationException)
        {
            return [];
        }
    }

    public object Voices()
    {
        var windows = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            using var synth = new System.Speech.Synthesis.SpeechSynthesizer();
            windows = synth.GetInstalledVoices().Where(v => v.Enabled).Select(v => v.VoiceInfo.Name).OfType<string>().ToList();
        }
        var config = _settings.Current;
        return new
        {
            engine = config.VoiceEngine,
            windows_voices = windows,
            piper_voices = VoiceOutput.PiperVoices(config),
            note = "Piper is a local neural voice (offline). Enable with configure voiceEngine=piper piperVoice=<name>."
        };
    }
}
