using EveBoardComputer.Models;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

/// <summary>
/// Trust and learning (flight assistant phase E). Listens to the alert bus, the killfeed and the
/// pilot's game log, and scores every checkable claim the board computer makes in the
/// <see cref="PredictionLedger"/>. Reads the other features (the fight, the session, the pilot's
/// position) and never changes them.
/// </summary>
public sealed partial class TrustFeature : IBoardFeature
{
    private readonly AlertBus _bus;
    private readonly GameLogFeature _gamelog;
    private readonly IPilotContext _pilot;
    private readonly SettingsStore _settings;
    private readonly IPilotKillmails _killmails;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly HashSet<long> _seenKills = [];
    private readonly string _folder;
    private readonly object _reviewLock = new();

    /// <summary>The engine's clock (a fake one in replay tests).</summary>
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public TrustFeature(AlertBus bus, GameLogFeature gamelog, KillfeedFeature killfeed, IPilotContext pilot, SettingsStore settings,
        ComputerOptions options, IPilotKillmails killmails, ILogger<TrustFeature> logger, TimeProvider? time = null)
    {
        _bus = bus;
        _gamelog = gamelog;
        _pilot = pilot;
        _settings = settings;
        _killmails = killmails;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _folder = options.Folder;
        _debriefs = new JsonLineStore<Debrief>(_folder, DebriefsFile, d => d.Id);
        Ledger = new PredictionLedger(options.Folder);
        Ledger.Settled += OnSettled;
        bus.Raised += OnAlert;
        bus.Wording = Wording;
        killfeed.KillSeen += OnKill;
    }

    public string Name => "trust";

    /// <summary>Every scored claim (predictions.jsonl).</summary>
    public PredictionLedger Ledger { get; }

    public async Task RunAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            await Task.Delay(_track is null ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(1), _time, stop);
            await StepAsync(stop);
        }
    }

    /// <summary>One look at the pilot and the fight: jumps, docking, players shooting, a fight ending; killmail checks when due; expiry.</summary>
    internal async Task StepAsync(CancellationToken stop)
    {
        var now = Now;
        ApplySettings();
        lock (_reviewLock)
        {
            WatchPilot(now);
            WatchFight(now);
        }
        await PollKillmailsAsync(now, stop);
        Ledger.Feed(new Evidence.Clock(now));
        AfterStep(now);
    }

    partial void AfterStep(DateTime now);
    partial void ApplySettings();

    // ---- alerts in: predictions opened ----

    private void OnAlert(Alert a)
    {
        try
        {
            lock (_reviewLock)
            {
                RememberCall(a);
                if (PredictionRules.Open(a, GateTo) is { } p)
                    Ledger.Open(p);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or FormatException)
        {
            _logger.LogDebug(ex, "Prediction not opened for {Rule}", a.RuleId);
        }
    }

    partial void RememberCall(Alert a);

    private long? GateTo(long gateId) => _pilot.Now.Sde?.GateDestinations.TryGetValue(gateId, out var to) == true ? to : null;

    // ---- kills in: evidence ----

    /// <summary>A kill from the live feed: evidence when near (10 jumps) or when the pilot is on it.</summary>
    private void OnKill(LiveKill kill)
    {
        if (kill.Esi is not { } esi) return;
        var fix = _pilot.Now;
        var me = fix.Who?.CharacterId;
        var victim = me is not null && esi.Victim?.CharacterId == me;
        var attacker = me is not null && esi.Attackers.Any(a => a.CharacterId == me);
        var jumps = _pilot.JumpsTo(esi.SolarSystemId);
        if (jumps is null or > 10 && !victim && !attacker) return;
        lock (_seenKills)
            if (!_seenKills.Add(kill.KillmailId)) return;
        var gate = kill.Zkb?.LocationId is >= 50_000_000 and < 60_000_000 ? kill.Zkb.LocationId : null;
        var keys = esi.Attackers.Where(a => a.CharacterId is not null)
            .Select(a => a.AllianceId is { } al ? $"a{al}" : $"c{a.CorporationId}").ToHashSet();
        var (ship, pod) = Hull(fix, esi.Victim?.ShipTypeId);
        Feed(new Evidence.Kill(esi.KillmailTime.ToUniversalTime(), esi.SolarSystemId, gate, kill.Zkb?.Npc == true, victim, attacker, pod,
            ship, keys, jumps, kill.KillmailId, AttackersText(fix, esi.Attackers.Count, esi.Attackers.Select(a => a.ShipTypeId))));
    }

    /// <summary>"3 attackers (Thrasher, Atron)".</summary>
    private static string AttackersText(PilotFix fix, int count, IEnumerable<long?> ships)
    {
        var names = ships.OfType<long>().Select(t => fix.Sde?.Types.GetValueOrDefault(t)?.Name).OfType<string>()
            .GroupBy(n => n).OrderByDescending(g => g.Count()).Select(g => g.Key).Take(3).ToList();
        return $"{count} attacker{(count == 1 ? "" : "s")}{(names.Count > 0 ? $" ({string.Join(", ", names)})" : "")}";
    }

    private static (string? Name, bool Pod) Hull(PilotFix fix, long? typeId)
        => typeId is { } t && fix.Sde?.Types.GetValueOrDefault(t) is { } type ? (type.Name, type.GroupId == ThreatField.CapsuleGroup) : (null, false);

    private void Feed(Evidence e)
    {
        lock (_reviewLock)
        {
            Ledger.Feed(e);
            OnEvidence(e);
        }
    }

    /// <summary>Evidence for the parts beyond the ledger (the loss autopsy).</summary>
    partial void OnEvidence(Evidence e);

    // ---- the pilot: jumps, docking ----

    private long _system;
    private PilotSession.Where _where = PilotSession.Where.Unknown;
    private DateTime? _jumpedAt, _dockedAt;

    private void WatchPilot(DateTime now)
    {
        var fix = _pilot.Now;
        var session = _gamelog.Session;
        // The log line's own time when it is fresh (the jump or dock happened then), else now
        var at = session is { } s && s.LastLine != default && now - s.LastLine < TimeSpan.FromSeconds(15) && s.LastLine <= now ? s.LastLine : now;
        if (fix.SystemId != 0 && fix.SystemId != _system)
        {
            if (_system != 0)
            {
                _jumpedAt = at;
                Feed(new Evidence.Arrived(at, _system, fix.SystemId));
            }
            _system = fix.SystemId;
        }
        if (session is { } snap && snap.State != _where)
        {
            if (snap.State == PilotSession.Where.Docked && _where != PilotSession.Where.Unknown) _dockedAt = at;
            _where = snap.State;
        }
    }

    // ---- the fight: players shooting, the end ----

    /// <summary>The fight being followed (null between fights).</summary>
    private sealed class Track
    {
        public required DateTime Start;
        public DateTime LastEvent;
        public DateTime? SampledEvent;
        public FightState.View? Last;
        public readonly Dictionary<string, DateTime> Players = new(StringComparer.Ordinal);
        /// <summary>The fight once a second (debrief, autopsy, reaction times).</summary>
        public readonly List<FightSample> Samples = [];
        /// <summary>The session's damage totals before the fight, and the latest seen during it.</summary>
        public long BaseIn, BaseOut, In, Out;
        public string? Ship;
        public long SystemId;
    }

    private Track? _track;
    /// <summary>The last fight that ended (the loss autopsy looks at it).</summary>
    private Track? _lastFight;
    private DateTime _trackEnded = DateTime.MinValue;

    private void WatchFight(DateTime now)
    {
        var fight = _gamelog.Fight;
        FightState.View view;
        FightState.View? eventView;
        DateTime lastEvent;
        lock (fight)
        {
            view = fight.Read(now);
            lastEvent = fight.LastEvent;
            eventView = view.Active && lastEvent != _track?.SampledEvent ? fight.Read(lastEvent) : null;
        }
        if (_track is null)
        {
            if (!view.Active || view.Started is not { } started || lastEvent <= _trackEnded) return;
            _track = new Track { Start = started > _trackEnded ? started : lastEvent, LastEvent = lastEvent };
            CheckKillmails(now, TimeSpan.Zero); // what is already there is not news from this fight
            FightStarted(_track, view, now);
        }
        var track = _track;
        foreach (var a in view.Attackers.Where(a => a.Player))
            if (!track.Players.TryGetValue(a.Name, out var seen) || a.LastHit > seen)
            {
                track.Players[a.Name] = a.LastHit;
                Feed(new Evidence.PlayerEngaged(a.LastHit, _system, a.Name));
            }
        if (view.Active && lastEvent >= track.LastEvent)
        {
            track.LastEvent = lastEvent;
            track.Last = view;
            RecordSample(track, view, eventView, now);
        }

        // The end: docked or jumped out of it, or the log quiet long enough
        string? how = null;
        var left = false;
        DateTime? leftAt = null;
        if (_dockedAt is { } docked && docked >= track.LastEvent - TimeSpan.FromSeconds(5)) { how = "docked"; left = true; leftAt = docked; }
        else if (_jumpedAt is { } jumped && jumped >= track.LastEvent - TimeSpan.FromSeconds(5) && jumped > track.Start) { how = "jumped out"; left = true; leftAt = jumped; }
        else if (!view.Active)
        {
            // Hits that stopped while the call was "losing" or "leave": the pilot warped out (inferred)
            var verdict = track.Last?.Verdict;
            left = verdict is FightState.Verdict.Leave or FightState.Verdict.Thinning;
            how = left ? "warped out (inferred: the hits stopped while losing)" : verdict == FightState.Verdict.Tackled ? "stayed (tackled)" : "stayed";
            if (left) leftAt = track.LastEvent;
        }
        if (how is null) return;
        _track = null;
        _trackEnded = track.LastEvent;
        _dockedAt = _jumpedAt = null;
        var lossCheck = LossCheckAvailable();
        Feed(new Evidence.FightEnded(track.LastEvent, left, how, lossCheck));
        CheckKillmails(now, TimeSpan.FromSeconds(45), TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(5.5));
        FightEnded(track, left, how, leftAt, now);
    }

    partial void FightStarted(Track track, FightState.View view, DateTime now);
    partial void RecordSample(Track track, FightState.View view, FightState.View? eventView, DateTime now);
    partial void FightEnded(Track track, bool left, string how, DateTime? leftAt, DateTime now);
    partial void ReactionsFrom(Debrief d, Track track);

    // ---- the pilot's own killmails (ESI) ----

    private readonly List<DateTime> _killmailChecks = [];
    private bool? _esiKillmails;

    /// <summary>Would a loss show up? ESI killmails readable, or the killfeed on while the pilot is online.</summary>
    private bool LossCheckAvailable()
    {
        var c = _settings.Current;
        return _esiKillmails == true || (c.Enabled && c.Killfeed && _pilot.Now.Online);
    }

    /// <summary>Check the killmails at these times from now (after a fight: when a loss or kill has had time to reach ESI).</summary>
    private void CheckKillmails(DateTime now, params TimeSpan[] after)
    {
        foreach (var a in after) _killmailChecks.Add(now + a);
    }

    private async Task PollKillmailsAsync(DateTime now, CancellationToken stop)
    {
        if (!_killmailChecks.Any(t => t <= now)) return;
        _killmailChecks.RemoveAll(t => t <= now);
        var fix = _pilot.Now;
        if (fix.Who is not { } who) { _esiKillmails = false; return; }
        IReadOnlyList<Killmail> mails;
        try
        {
            HashSet<long> known;
            lock (_seenKills) known = [.. _seenKills];
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            mails = await _killmails.RecentAsync(who, known, 10, cts.Token);
            _esiKillmails = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
        {
            // No scope, no token, ESI down: say so on the Trust page; fight claims then stay unresolved
            _esiKillmails = false;
            _logger.LogDebug(ex, "Killmails not read");
            return;
        }
        foreach (var k in mails.OrderBy(k => k.KillmailTime))
        {
            lock (_seenKills)
                if (!_seenKills.Add(k.KillmailId)) continue;
            var victim = k.Victim?.CharacterId == who.CharacterId;
            var (ship, pod) = Hull(fix, k.Victim?.ShipTypeId);
            var keys = (k.Attackers ?? []).Where(a => a.CharacterId is not null)
                .Select(a => a.AllianceId is { } al ? $"a{al}" : $"c{a.CorporationId}").ToHashSet();
            Feed(new Evidence.Kill(k.KillmailTime.ToUniversalTime(), k.SolarSystemId, null, (k.Attackers ?? []).All(a => a.CharacterId is null),
                victim, !victim, pod, ship, keys, _pilot.JumpsTo(k.SolarSystemId), k.KillmailId,
                AttackersText(fix, k.Attackers?.Count ?? 0, (k.Attackers ?? []).Select(a => a.ShipTypeId))));
        }
    }

    /// <summary>For the Trust page: whether losses can be seen at all.</summary>
    public string LossSource => _esiKillmails switch
    {
        true => "your ESI killmails and the killfeed",
        false when _settings.Current.Killfeed => "the killfeed only (ESI killmails not readable: log in with the killmail scope)",
        false => "none (killfeed off, ESI killmails not readable): fight calls stay unresolved",
        null => "not checked yet (after the first fight)"
    };
}
