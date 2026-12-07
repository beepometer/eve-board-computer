using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EveBoardComputer.Computer;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace EveBoardComputer.Tests.Computer.Replay;

/// <summary>
/// The engine as the app composes it, with the outside world replaced: a fake clock, the EVE log
/// folders in a temp directory, a scripted killfeed, and recorders for alerts and speech. A replay
/// appends each recorded log line to its file (or puts each kill on the feed) at its own time, then
/// lets the feature read it, exactly as the loops do.
/// </summary>
internal sealed class ReplayEngine : IDisposable
{
    public const long Tama = 30002813, Nourvukaiken = 30002806, Kedama = 30002814, Okkamon = 30002811, Sujarento = 30002810, Jita = 30000142;
    public const long TamaNourvukaikenGate = 50001248;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "evebc-replay-" + Guid.NewGuid().ToString("N"));
    private readonly ServiceProvider _services;
    private readonly List<(DateTime At, int Order, Func<Task> Deliver)> _script = [];

    public FakeTimeProvider Time { get; }
    public RecordingAlerts Alerts { get; } = new();
    public RecordingSpeech Speech { get; } = new();
    public ScriptedKillFeed Feed { get; }
    public ScriptedEveKillFeed EveKill { get; }
    public ScriptedHistory History { get; } = new();
    public PilotTracker Pilot => _services.GetRequiredService<PilotTracker>();
    public GameLogFeature GameLog => _services.GetRequiredService<GameLogFeature>();
    public ChatIntelFeature Chat => _services.GetRequiredService<ChatIntelFeature>();
    public KillfeedFeature Killfeed => _services.GetRequiredService<KillfeedFeature>();
    public TrustFeature Trust => _services.GetRequiredService<TrustFeature>();
    public ScriptedKillmails PilotKillmails { get; } = new();
    public T Get<T>() where T : notnull => _services.GetRequiredService<T>();
    internal IServiceProvider Services => _services;
    public string GameLogs => Path.Combine(_root, "logs", "Gamelogs");
    public string ChatLogs => Path.Combine(_root, "logs", "Chatlogs");

    /// <summary>How long after its timestamp a line is read (the client writes, the engine polls).</summary>
    public TimeSpan ReadLag { get; init; } = TimeSpan.FromSeconds(1);

    public ReplayEngine(DateTime start, ComputerConfig config, EveBoardComputer.Esi.EsiClient? esi = null,
        Action<IHostApplicationBuilder>? configure = null)
    {
        Directory.CreateDirectory(GameLogs);
        Directory.CreateDirectory(ChatLogs);
        Time = new FakeTimeProvider(new DateTimeOffset(start, TimeSpan.Zero));
        Feed = new(Time);
        EveKill = new(Time);
        var b = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = [], ContentRootPath = AppContext.BaseDirectory, DisableDefaults = true });
        b.Configuration["Computer:DataPath"] = Path.Combine(_root, "data");
        b.Configuration["EveLogs:Path"] = Path.Combine(_root, "logs");
        b.Configuration["EveSso:TokenFile"] = Path.Combine(_root, "data", "tokens.json");
        b.Configuration["Sde:Path"] = Path.Combine(_root, "sde");
        b.AddEveCore().AddBoardComputerEngine("computer", exitIfPassive: false);
        b.Services.RemoveAll<EveBoardComputer.Dogma.DogmaService>();
        b.Services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Time));
        if (esi is not null)
        {
            b.Services.Replace(ServiceDescriptor.Singleton(esi));
            b.Services.Replace(ServiceDescriptor.Singleton(new EveBoardComputer.Services.UniverseService(esi)));
        }
        b.Services.Replace(ServiceDescriptor.Singleton<IKillFeed>(Feed));
        b.Services.Replace(ServiceDescriptor.Singleton<IEveKillFeed>(EveKill));
        b.Services.RemoveAll<IEveKillStream>();
        b.Services.RemoveAll<IKillmailStream>();
        b.Services.RemoveAll<IEveCynoCamps>();
        b.Services.Replace(ServiceDescriptor.Singleton<IKillHistory>(History));
        b.Services.Replace(ServiceDescriptor.Singleton<ISpeechOutput>(Speech));
        b.Services.Replace(ServiceDescriptor.Singleton<IPilotKillmails>(PilotKillmails));
        configure?.Invoke(b);
        _services = b.Services.BuildServiceProvider();
        _services.GetRequiredService<SettingsStore>().Freeze(config);
        _services.GetRequiredService<AlertBus>().Raised += Alerts.Record;
        Pilot.SetSde(Sde());
    }

    /// <summary>A few systems south of Tama, joined by stargates as in the game; Jita far away.</summary>
    public static SdeLite Sde()
    {
        var sde = new SdeLite
        {
            Systems =
            {
                [Tama] = new("Tama", 0.3, 10000016, 20000180),
                [Nourvukaiken] = new("Nourvukaiken", 0.8, 10000016, 20000180),
                [Kedama] = new("Kedama", 0.4, 10000016, 20000180),
                [Okkamon] = new("Okkamon", 0.5, 10000016, 20000180),
                [Sujarento] = new("Sujarento", 0.4, 10000016, 20000180),
                [Jita] = new("Jita", 0.95, 10000002, 20000020),
            },
            Gates =
            {
                [Nourvukaiken] = [Tama],
                [Tama] = [Nourvukaiken, Kedama],
                [Kedama] = [Tama, Okkamon],
                [Okkamon] = [Kedama, Sujarento],
                [Sujarento] = [Okkamon],
            },
            GateDestinations = { [TamaNourvukaikenGate] = Nourvukaiken },
            GatePositions = { [Tama] = [new(TamaNourvukaikenGate, 100_000_000, 200_000_000, 300_000_000)] },
            Types =
            {
                [32880] = new("Venture", 25, true, 29500),
                [670] = new("Capsule", 29, true, 500),
                [587] = new("Rifter", 25, true, 27289),
                [608] = new("Atron", 25, true, 22500),
                [626] = new("Vexor", 26, true, 115000),
                [16240] = new("Catalyst", 420, true, 55000),
                [16242] = new("Thrasher", 420, true, 43000),
                [22456] = new("Sabre", 541, true, 43000),
                [2873] = new("200mm AutoCannon II", 55, true, 5),
            },
            Groups = { [25] = new("Frigate", 6), [26] = new("Cruiser", 6), [29] = new("Capsule", 6), [420] = new("Destroyer", 6), [541] = new("Interdictor", 6), [55] = new("Projectile Weapon", 7) }
        };
        sde.Index();
        return sde;
    }

    public static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Computer", "Replay", name);

    /// <summary>A recorded game log: the header goes into the file now, each line at its time.</summary>
    public void GameLogFile(string fixture, string fileName)
    {
        var path = Path.Combine(GameLogs, fileName);
        var (header, lines) = Split(File.ReadAllLines(Fixture(fixture)));
        File.WriteAllText(path, string.Join("\r\n", header) + "\r\n", new UTF8Encoding(false));
        foreach (var (at, line) in lines)
            _script.Add((at, 0, async () =>
            {
                File.AppendAllText(path, line + "\r\n", new UTF8Encoding(false));
                await GameLog.StepAsync(clientRunning: true, CancellationToken.None);
            }));
    }

    /// <summary>A recorded chat log (UTF-16, as the client writes them).</summary>
    public void ChatLogFile(string fixture, string fileName)
    {
        var path = Path.Combine(ChatLogs, fileName);
        var (header, lines) = Split(File.ReadAllLines(Fixture(fixture)));
        File.WriteAllText(path, string.Join("\r\n", header) + "\r\n", new UnicodeEncoding(false, true));
        foreach (var (at, line) in lines)
            _script.Add((at, 1, () =>
            {
                File.AppendAllText(path, line + "\r\n", new UnicodeEncoding(false, false));
                Chat.ReadOnce();
                return Task.CompletedTask;
            }));
    }

    /// <summary>A killfeed recording: each kill appears on the feed when zKillboard had it (its killmail time).</summary>
    public void Killmails(string fixture, TimeSpan? feedDelay = null)
    {
        foreach (var kill in JsonSerializer.Deserialize<List<LiveKill>>(File.ReadAllText(Fixture(fixture)))!)
            _script.Add((kill.Esi!.KillmailTime.ToUniversalTime() + (feedDelay ?? TimeSpan.FromSeconds(20)), 2, async () =>
            {
                Feed.Publish(kill);
                await Killfeed.StepAsync(CancellationToken.None);
            }));
    }

    /// <summary>Something else at a time (a fit, a jump by ESI…).</summary>
    public void At(DateTime at, Action action) => At(at, () => { action(); return Task.CompletedTask; });

    public void At(DateTime at, Func<Task> deliver) => _script.Add((at, 3, deliver));

    /// <summary>Plays arrivals in time order up to <paramref name="until"/> with the loops' idle rounds.</summary>
    public async Task RunAsync(DateTime until)
    {
        // The first look at each folder starts at the end of the files, like at app start
        _ = Trust; // listening from the first alert
        Chat.ReadOnce();
        await GameLog.StepAsync(true, CancellationToken.None);
        await Killfeed.StepAsync(CancellationToken.None);
        foreach (var (at, _, deliver) in _script.OrderBy(s => s.At).ThenBy(s => s.Order))
        {
            var due = at + ReadLag;
            if (due > until) break;
            if (due > Time.GetUtcNow().UtcDateTime) Time.SetUtcNow(new DateTimeOffset(due, TimeSpan.Zero));
            await deliver();
            await Trust.StepAsync(CancellationToken.None);
        }
        while (until - Time.GetUtcNow().UtcDateTime is { Ticks: > 0 } remaining)
        {
            Time.Advance(remaining < TimeSpan.FromSeconds(30) ? remaining : TimeSpan.FromSeconds(30));
            await GameLog.StepAsync(true, CancellationToken.None);
            await Trust.StepAsync(CancellationToken.None);
        }
    }

    private static readonly Regex Stamp = new(@"^\[\s*(\d{4}\.\d\d\.\d\d \d\d:\d\d:\d\d)\s*\]");

    private static (List<string> Header, List<(DateTime At, string Line)> Lines) Split(string[] all)
    {
        var header = new List<string>();
        var lines = new List<(DateTime, string)>();
        foreach (var line in all)
        {
            var m = Stamp.Match(line);
            if (m.Success)
                lines.Add((DateTime.SpecifyKind(DateTime.ParseExact(m.Groups[1].Value, "yyyy.MM.dd HH:mm:ss", CultureInfo.InvariantCulture), DateTimeKind.Utc), line));
            else if (lines.Count == 0)
                header.Add(line);
        }
        return (header, lines);
    }

    public void Dispose()
    {
        _services.Dispose();
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

internal sealed class RecordingAlerts
{
    private readonly List<Alert> _alerts = [];
    public void Record(Alert alert) { lock (_alerts) _alerts.Add(alert); }
    public List<Alert> All { get { lock (_alerts) return _alerts.ToList(); } }
}

internal sealed class RecordingSpeech : ISpeechOutput
{
    private readonly List<SpeechArbiter.Item> _items = [];
    public void Enqueue(SpeechArbiter.Item item) { lock (_items) _items.Add(item); }
    public List<SpeechArbiter.Item> All { get { lock (_items) return _items.ToList(); } }
}

/// <summary>The pilot's ESI killmails as a list (empty: nothing lost, nothing killed).</summary>
internal sealed class ScriptedKillmails : IPilotKillmails
{
    private readonly List<Killmail> _mails = [];
    public int Calls { get; private set; }
    public int? FailOnCall { get; set; }
    public void Add(Killmail mail) { lock (_mails) _mails.Add(mail); }

    public Task<PilotKillmailBatch> RecentAsync(EveBoardComputer.Auth.StoredCharacter who, IReadOnlySet<long> known, int max, CancellationToken ct)
    {
        lock (_mails)
        {
            Calls++;
            if (Calls == FailOnCall) throw new HttpRequestException("Simulated ESI outage");
            var unseen = _mails.Where(m => !known.Contains(m.KillmailId)).OrderByDescending(m => m.KillmailTime).Take(max + 1).ToList();
            return Task.FromResult(new PilotKillmailBatch(unseen.Take(max).ToList(), true, unseen.Count > max));
        }
    }
}

/// <summary>R2Z2 as a list: published kills get the next sequence numbers.</summary>
internal sealed class ScriptedKillFeed(TimeProvider time) : IKillFeed
{
    private const long First = 98_000_000;
    private readonly List<LiveKill> _kills = [];

    public bool BackingOff { get; set; }
    public int ExpiredEntries { get; set; }

    public void Publish(LiveKill kill) { lock (_kills) _kills.Add(kill); }

    public bool HasWatermark { get; set; } = true;
    public bool FreshFrontier { get; set; }
    public int HeadBatchSize { get; set; } = 1;

    public Task<KillFeedHead> LiveSequenceAsync(CancellationToken ct)
    {
        lock (_kills) return Task.FromResult(new KillFeedHead(First + _kills.Count / HeadBatchSize * HeadBatchSize,
            HasWatermark ? time.GetUtcNow().UtcDateTime : null));
    }

    public Task<KillFeedRead> LiveKillAsync(long sequence, CancellationToken ct)
    {
        lock (_kills)
        {
            if (BackingOff) throw new EveBoardComputer.Services.ZkillBusyException(429, TimeSpan.FromMinutes(1));
            var i = sequence - First - 1;
            if (i >= ExpiredEntries && i < _kills.Count) return Task.FromResult(new KillFeedRead(_kills[(int)i]));
            return Task.FromResult(new KillFeedRead(null, FreshFrontier && i == _kills.Count ? time.GetUtcNow().UtcDateTime : null));
        }
    }
}

internal sealed class ScriptedEveKillFeed(TimeProvider time) : IEveKillFeed, IEveKillRouteHistory
{
    private readonly List<EveKillEntry> _kills = [];
    public bool BackingOff { get; set; }
    public int ExpiredEntries { get; set; }
    public bool HasWatermark { get; set; } = true;
    public long LastCursor { get; private set; }
    public int PageLimit { get; set; } = int.MaxValue;
    public TimeSpan ObservationLag { get; set; }

    public ConcurrentQueue<(long[] Systems, DateTime From, DateTime Through)> RouteSearches { get; } = new();
    public Func<long[], CancellationToken, Task<IReadOnlyList<LiveKill>>>? RouteResults { get; set; }

    public Task<IReadOnlyList<LiveKill>> SearchAsync(long[] systems, DateTime from, DateTime through, CancellationToken ct)
    {
        RouteSearches.Enqueue((systems, from, through));
        return RouteResults?.Invoke(systems, ct) ?? Task.FromResult<IReadOnlyList<LiveKill>>([]);
    }

    public void Publish(LiveKill kill) => _kills.Add(new(_kills.Count + 2, kill));

    public Task<EveKillPage> PollAsync(long after, CancellationToken ct)
    {
        LastCursor = after;
        if (BackingOff) throw new HttpRequestException("EVE-KILL unavailable");
        return Task.FromResult(new EveKillPage(_kills.Count + 1, after == 0 ? [] :
            _kills.Skip(Math.Max(ExpiredEntries, (int)Math.Clamp(after - 1, 0, _kills.Count))).Take(PageLimit).ToArray(),
            HasWatermark ? time.GetUtcNow().UtcDateTime : null) { ObservedAt = time.GetUtcNow().UtcDateTime - ObservationLag });
    }
}

internal sealed class ScriptedHistory : IKillHistory
{
    public readonly List<(long Constellation, DateTime From, DateTime Through)> Requests = [];
    public Func<long, IReadOnlyList<LiveKill>?> Kills = _ => null;

    public Task<IReadOnlyList<LiveKill>?> FetchAsync(long constellation, IReadOnlySet<long> systems, DateTime from, DateTime through, CancellationToken ct)
    {
        Requests.Add((constellation, from, through));
        return Task.FromResult(Kills(constellation));
    }
}
