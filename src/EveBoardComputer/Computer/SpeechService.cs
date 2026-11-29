using System.Text.Json;
using System.Threading.Channels;
using EveBoardComputer.Setup;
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
    private readonly DataSetup? _setup;

    private readonly object _audio = new();
    private AudioSession? _session;
    private readonly object _pushLock = new();
    private readonly HashSet<string> _sending = [];
    private Dictionary<string, DateTime>? _sentDeadlines;
    private long _lastCombatTicks = DateTime.MinValue.Ticks;
    private long _mutedUntilTicks;
    private long _alertsMutedUntilTicks;
    private long _deliverySinceTicks;
    private Ambient? _ambient;

    private readonly TimeProvider _time;

    /// <summary>The engine's clock (a fake one in replay tests).</summary>
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public SpeechService(SettingsStore settings, ComputerOptions options, ILogger<SpeechService> logger, TimeProvider? time = null,
        DataSetup? setup = null, Ambient? ambient = null)
    {
        _time = time ?? TimeProvider.System;
        _settings = settings;
        _options = options;
        _logger = logger;
        _setup = setup;
        _ambient = ambient;
    }

    public string Name => "speech";

    internal Ambient Ambient => LazyInitializer.EnsureInitialized(ref _ambient, () => new Ambient(_logger, new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10), DefaultRequestHeaders = { { "User-Agent", "EVEBoardComputer/1.0" } } }, _options.Folder));

    /// <summary>Queue a line (the arbiter decides when, and drops it once stale).</summary>
    public void Enqueue(SpeechArbiter.Item item)
    {
        lock (_audio)
            if (_settings.Current.Voice && !IsMuted && _session is { Stop.IsCancellationRequested: false } session)
                session.Queue.Writer.TryWrite(item);
    }

    /// <param name="raisedAt">When the line was asked for (a remote caller's time); lines that waited too long are dropped.</param>
    public void Say(string text, int priority = 1, DateTime? raisedAt = null)
    {
        lock (_audio)
        {
            if (!_settings.Current.Voice) throw new ToolUserException("Enable speech in Notifications.");
            if (IsMuted) throw new ToolUserException("Speech is muted.");
            if (_session is not { Stop.IsCancellationRequested: false } session)
                throw new ToolUserException("Audio is unavailable. Open the active instance or wait for startup.");
            session.Queue.Writer.TryWrite(new SpeechArbiter.Item(text, priority, "say", raisedAt ?? Now));
        }
    }

    internal bool IsMuted => Now.Ticks < Interlocked.Read(ref _mutedUntilTicks) || AlertsMutedUntil is not null;

    bool ISpeechOutput.AlertsMuted => AlertsMutedUntil is not null;

    internal bool CanInterrupt(Alert alert) => AlertsMutedUntil is null && alert.Time.Ticks >= Interlocked.Read(ref _deliverySinceTicks)
        && alert.Delivery is { Live: true } delivery && delivery.Fresh(Now);

    internal DateTime? AlertsMutedUntil
    {
        get
        {
            var ticks = Interlocked.Read(ref _alertsMutedUntilTicks);
            return ticks > Now.Ticks ? new DateTime(ticks, DateTimeKind.Utc) : null;
        }
    }

    internal void MuteAlertsFor(TimeSpan duration)
    {
        lock (_audio)
        {
            var until = (Now + duration).Ticks;
            Interlocked.Exchange(ref _alertsMutedUntilTicks, until);
            Interlocked.Exchange(ref _deliverySinceTicks, until);
            ClearPlayback();
        }
    }

    internal void ResumeAlerts()
    {
        lock (_audio)
        {
            Interlocked.Exchange(ref _deliverySinceTicks, Now.Ticks);
            Interlocked.Exchange(ref _alertsMutedUntilTicks, 0);
        }
    }

    internal void MuteFor(TimeSpan duration)
    {
        lock (_audio)
        {
            Interlocked.Exchange(ref _mutedUntilTicks, (Now + duration).Ticks);
            ClearPlayback();
        }
    }

    private void ClearPlayback()
    {
        if (_session is not { } session) return;
        while (session.Queue.Reader.TryRead(out _)) { }
        session.Arbiter.Clear();
        StopPlayback(session);
    }

    internal void ResumeSpeech() => Interlocked.Exchange(ref _mutedUntilTicks, 0);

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

    internal async Task PushAlertAsync(Alert alert, string origin, CancellationToken stop, Func<bool>? away = null)
    {
        var c = _settings.Current;
        if (alert.Delivery is not { Away: not AwayAlerts.None } delivery || alert.Id is null || !c.Enabled
            || (c.PushEvents & delivery.Away) == 0 || c.PushUrl is not { } url || AlertsMutedUntil is not null
            || !delivery.Fresh(Now) || (delivery.Live && !CanInterrupt(alert))
            || (delivery.Deadline is null && string.IsNullOrWhiteSpace(delivery.Place))
            || !(away ?? global::EveBoardComputer.Computer.Ambient.IsAway)())
            return;

        var deadline = delivery.Deadline;
        lock (_pushLock)
        {
            if (deadline is not null)
            {
                _sentDeadlines ??= ReadSentDeadlines();
                foreach (var expired in _sentDeadlines.Where(kv => kv.Value <= Now).Select(kv => kv.Key).ToList())
                    _sentDeadlines.Remove(expired);
                if (_sentDeadlines.ContainsKey(delivery.Incident) || !_sending.Add(delivery.Incident)) return;
            }
        }

        try
        {
            if (AlertsMutedUntil is not null || !delivery.Fresh(Now)) return;
            var when = deadline is { } due ? $"{due:MMM d, HH:mm} UTC" : $"{delivery.Observed:HH:mm:ss} UTC";
            var text = string.Join(" · ", new[] { delivery.Pilot, delivery.Place, when }.OfType<string>());
            if (delivery.Source is { } source) text += $"\n{source}";
            var sent = await Ambient.PushAsync(url, delivery.Title, text, delivery.Live, stop, origin + alert.EventPath);
            if (sent && deadline is { } until)
                lock (_pushLock)
                {
                    _sentDeadlines![delivery.Incident] = until;
                    SaveSentDeadlines();
                }
        }
        finally
        {
            if (deadline is not null)
                lock (_pushLock) _sending.Remove(delivery.Incident);
        }
    }

    private string SentDeadlinesPath => Path.Combine(_options.Folder, "pushed-deadlines.json");

    private Dictionary<string, DateTime> ReadSentDeadlines()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, DateTime>>(File.ReadAllText(SentDeadlinesPath)) ?? []; }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "Could not read sent deadlines");
            return [];
        }
    }

    private void SaveSentDeadlines()
    {
        try
        {
            Directory.CreateDirectory(_options.Folder);
            var temp = SentDeadlinesPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_sentDeadlines));
            File.Move(temp, SentDeadlinesPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not save sent deadlines");
        }
    }

    internal async Task FlashAlertAsync(Alert alert, CancellationToken stop)
    {
        var c = _settings.Current;
        if (CanInterrupt(alert) && c.HueBridge is { Length: > 0 } bridge && c.HueKey is { Length: > 0 } key)
            await Ambient.HueFlashAsync(bridge, key, c.HueGroup, stop);
    }

    /// <summary>
    /// Two cooperating loops: one takes alerts in and cuts off a lesser line when an urgent one
    /// arrives; the other speaks whatever the arbiter says is due (see <see cref="SpeechArbiter"/>).
    /// </summary>
    public Task RunAsync(CancellationToken stop) => OperatingSystem.IsWindows()
        ? RunAudioAsync(RunSessionAsync, stop) : Task.CompletedTask;

    internal sealed class AudioSession(CancellationToken stop) : IDisposable
    {
        public CancellationTokenSource Stop { get; } = CancellationTokenSource.CreateLinkedTokenSource(stop);
        public Channel<SpeechArbiter.Item> Queue { get; } = Channel.CreateBounded<SpeechArbiter.Item>(
            new BoundedChannelOptions(200) { FullMode = BoundedChannelFullMode.DropOldest });
        public SpeechArbiter Arbiter { get; } = new();
        public SemaphoreSlim Signal { get; } = new(0);
        public object Playback { get; } = new();
        public volatile int PlayingPriority = -1;

        public void Dispose()
        {
            Queue.Writer.TryComplete();
            while (Queue.Reader.TryRead(out _)) { }
            Signal.Dispose();
            Stop.Dispose();
        }
    }

    internal async Task RunAudioAsync(Func<AudioSession, CancellationToken, Task> run, CancellationToken stop)
    {
        using var changed = new SemaphoreSlim(0, 1);
        var watching = true;
        _settings.Changed += OnChanged;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                AudioSession? session;
                lock (_audio)
                    session = _session = _settings.Current.Voice ? new AudioSession(stop) : null;
                if (session is null)
                {
                    await changed.WaitAsync(stop);
                    continue;
                }

                using (session)
                {
                    try
                    {
                        await run(session, session.Stop.Token);
                        if (!session.Stop.IsCancellationRequested) return;
                    }
                    catch (OperationCanceledException) when (session.Stop.IsCancellationRequested) { }
                    finally
                    {
                        lock (_audio) _session = null;
                    }
                }
            }
        }
        finally
        {
            _settings.Changed -= OnChanged;
            lock (_audio) watching = false;
        }

        void OnChanged()
        {
            lock (_audio)
            {
                if (!watching) return;
                if (!_settings.Current.Voice) _session?.Stop.Cancel();
                if (changed.CurrentCount == 0) changed.Release();
            }
        }
    }

    private async Task RunSessionAsync(AudioSession session, CancellationToken stop)
    {
        using var run = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var repair = RepairPiperAsync(_settings.Current, run.Token);
        try
        {
            await RunWorkersAsync(ct => IntakeLoop(session, ct), ct => SpeakLoop(session, ct), run.Token);
        }
        finally
        {
            run.Cancel();
            await repair;
        }
    }

    private async Task RepairPiperAsync(ComputerConfig config, CancellationToken stop)
    {
        if (_setup is null || stop.IsCancellationRequested || !config.Voice || config.VoiceEngine != "piper" || config.PiperPath is not null)
            return;
        try
        {
            await _setup.RepairVoiceAsync(config.PiperVoice, stop);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or TimeoutException or TaskCanceledException or UnauthorizedAccessException)
        {
            _logger.LogInformation("Piper voice not repaired: {Message}", ex.Message);
        }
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

    private async Task IntakeLoop(AudioSession session, CancellationToken stop)
    {
        while (await session.Queue.Reader.WaitToReadAsync(stop))
            while (!stop.IsCancellationRequested && session.Queue.Reader.TryRead(out var item))
            {
                if (IsMuted) continue;
                if (SpeechArbiter.Stale(item, Now))
                {
                    _logger.LogDebug("Dropped a stale line ({Kind}, raised {At:HH:mm:ss}Z)", item.Kind, item.At);
                    continue;
                }
                if (session.Arbiter.Add(item, session.PlayingPriority))
                    VoiceOutput.Stop();
                session.Signal.Release();
            }
    }

    private async Task SpeakLoop(AudioSession session, CancellationToken stop)
    {
        using var voice = new VoiceOutput(_logger, Path.Combine(_options.Folder, "voice-clips"));
        using var cut = stop.Register(() => StopPlayback(session));
        while (!stop.IsCancellationRequested)
        {
            await Cadence.WaitOrWake(session.Signal, session.Arbiter.WaitHint(Now), stop, _time);
            await PlayBatchAsync(session.Arbiter.Take(Now, InCombat), PlayLine, Ambient.RestoreEve);

            async Task<bool> PlayLine(string text, int priority)
            {
                var config = _settings.Current;
                if (!config.Voice || IsMuted || stop.IsCancellationRequested) return false;
                try
                {
                    voice.Prepare(config, stop);
                    long generation;
                    lock (session.Playback)
                    {
                        if (stop.IsCancellationRequested || IsMuted || !_settings.Current.Voice) return false;
                        generation = VoiceOutput.Generation; // interrupts after this snapshot count
                        session.PlayingPriority = priority;
                        if (config.DuckEve) Ambient.DuckEve(config.DuckLevel);
                    }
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
                    session.PlayingPriority = -1;
                }
            }
        }
    }

    private void StopPlayback(AudioSession session)
    {
        lock (session.Playback)
        {
            VoiceOutput.Stop();
            Ambient.RestoreEve();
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
        catch (Exception ex) when (ex is PlatformNotSupportedException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return [];
        }
    }

    public object Voices()
    {
        var config = _settings.Current;
        return new
        {
            engine = config.VoiceEngine,
            windows_voices = config.Voice ? WindowsVoiceNames() : [],
            piper_voices = config.Voice ? VoiceOutput.PiperVoices(config) : []
        };
    }
}
