using System.Threading.Channels;
using EveBoardComputer.Auth;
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
    private readonly KillfeedFeature _killfeed;
    private readonly SettingsStore _settings;
    private readonly IPilotKillmails _killmails;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly string _folder;
    private readonly ChannelReader<PilotTracker.Movement> _moves;
    private readonly object _reviewLock = new();

    /// <summary>The engine's clock (a fake one in replay tests).</summary>
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public TrustFeature(AlertBus bus, GameLogFeature gamelog, KillfeedFeature killfeed, PilotTracker pilot, SettingsStore settings,
        ComputerOptions options, IPilotKillmails killmails, ILogger<TrustFeature> logger, TimeProvider? time = null)
    {
        _bus = bus;
        _gamelog = gamelog;
        _pilot = pilot;
        _moves = pilot.ObserveMoves().Reader;
        _killfeed = killfeed;
        _settings = settings;
        _killmails = killmails;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _folder = options.Folder;
        _debriefs = new JsonLineStore<Debrief>(_folder, DebriefsFile, d => d.Id);
        Autopsies = new JsonLineStore<Autopsy>(_folder, AutopsiesFile, a => a.Id, keep: 50);
        Ledger = new PredictionLedger(options.Folder);
        Ledger.Settled += OnSettled;
        bus.Raised += OnAlert;
        gamelog.DuelEstimated += OnAlert;
        bus.Wording = Wording;
        killfeed.KillSeen += OnKill;
    }

    public string Name => "trust";

    /// <summary>Every scored claim (predictions.jsonl).</summary>
    public PredictionLedger Ledger { get; }

    public async Task RunAsync(CancellationToken stop)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var killmails = CheckRecentKillmailsAsync(lifetime.Token);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(_track is null ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(1), _time, stop);
                await StepAsync(stop);
            }
        }
        finally
        {
            await lifetime.CancelAsync();
            try { await killmails; }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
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
        lock (_reviewLock)
        {
            var checkedAt = Now;
            CompleteFightChecks(checkedAt);
            Ledger.Feed(new Evidence.Clock(checkedAt));
        }
    }

    partial void ApplySettings();

    // ---- alerts in: predictions opened ----

    private void OnAlert(Alert a)
    {
        try
        {
            lock (_reviewLock)
            {
                var encounter = a.RuleId?.StartsWith("fight.", StringComparison.Ordinal) == true ? EncounterFor(a) : null;
                if (a.RuleId == "fight.duel" && encounter is null) return;
                RememberCall(a, encounter);
                if (PredictionRules.Open(a, GateTo) is { } p)
                    Ledger.Open(encounter is null ? p : p with { SystemId = encounter.SystemId, Encounter = encounter });
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or FormatException)
        {
            _logger.LogDebug(ex, "Prediction not opened for {Rule}", a.RuleId);
        }
    }

    partial void RememberCall(Alert a, FightEncounter? encounter);

    private long? GateTo(long gateId) => _pilot.Now.Sde?.GateDestinations.TryGetValue(gateId, out var to) == true ? to : null;

    private FightEncounter? EncounterFor(Alert alert)
    {
        var fix = _pilot.Now;
        var fight = _gamelog.Fight;
        if (alert.CharacterId is { } character && character != fix.Who?.CharacterId) return null;
        lock (fight)
        {
            if (!fight.Active(alert.Time) || fight.Started is not { } start || fight.LastEvent <= _trackEnded) return null;
            if (alert.Payload is { ValueKind: System.Text.Json.JsonValueKind.Object } payload
                && payload.TryGetProperty("fight_start", out var value)
                && (value.ValueKind != System.Text.Json.JsonValueKind.String || !value.TryGetDateTime(out var called) || called != start))
                return null;
            if (alert.SystemId is { } system && system != fix.SystemId) return null;
            return _track is { } running && running.LogStart == start
                && running.Encounter.CharacterId == fix.Who?.CharacterId && running.SystemId == fix.SystemId
                ? running.Encounter : new FightEncounter(fix.Who?.CharacterId, fix.SystemId, SegmentStart(fight.Recording, start, fight.LastEvent));
        }
    }

    private void Feed(Evidence e)
    {
        Ledger.Feed(e);
        OnEvidence(e);
    }

    partial void OnEvidence(Evidence e);

    // ---- the pilot: jumps, docking ----

    private long? _observedCharacter;
    private PilotSession.Where _where = PilotSession.Where.Unknown;
    private DateTime? _jumpedAt, _dockedAt;

    private void WatchPilot(DateTime now)
    {
        var fix = _pilot.Now;
        var session = _gamelog.Session;
        var character = fix.Who?.CharacterId;
        if (_observedCharacter != character)
        {
            if (_track is { } running) running.FeedInterrupted = true;
            foreach (var track in _finishedFights) track.FeedInterrupted = true;
            _observedCharacter = character;
            _where = PilotSession.Where.Unknown;
            _jumpedAt = _dockedAt = null;
        }

        while (_moves.TryRead(out var move))
        {
            if (move.From == 0) continue;
            var jump = move.At ?? now;
            Feed(new Evidence.Arrived(jump, move.From, move.To));
            if (_track is { } running && running.Encounter.CharacterId == character && move.From == running.SystemId
                && jump >= running.LastEvent && jump > running.Start && (_jumpedAt is null || jump < _jumpedAt))
                _jumpedAt = jump;
        }
        // Prefer the docking log's timestamp when the last line is fresh.
        var at = session is { } s && s.LastLine != default && now - s.LastLine < TimeSpan.FromSeconds(15) && s.LastLine <= now ? s.LastLine : now;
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
        public required FightEncounter Encounter;
        public required DateTime LogStart;
        public StoredCharacter? Who;
        public DateTime Start => Encounter.Start;
        public long SystemId => Encounter.SystemId;
        public DateTime LastEvent;
        public DateTime? SampledEvent;
        public DateTime? LeftAt;
        public DateTime[] Checks = [];
        public bool InitialCheckDone;
        public int NextCheck;
        public bool CheckFailed;
        public bool FeedInterrupted;
        public bool Finalized;
        public bool Lost;
        public ReactionSample? Reaction;
        public readonly Dictionary<string, DateTime> Players = new(StringComparer.Ordinal);
        public readonly List<FightSample> Samples = [];
        public required FightRecording Recording;
        public readonly FightGaps FeedGaps = new();
        public string? Ship;
    }

    private Track? _track;
    private readonly List<Track> _finishedFights = [];
    private DateTime _trackEnded = DateTime.MinValue;

    private void WatchFight(DateTime now)
    {
        var fight = _gamelog.Fight;
        var fix = _pilot.Now;
        FightState.View view;
        FightRecording recording;
        FightState.View? eventView;
        DateTime lastEvent;
        lock (fight)
        {
            view = fight.Read(now);
            recording = fight.Recording;
            lastEvent = fight.LastEvent;
            eventView = view.Active && lastEvent != _track?.SampledEvent ? fight.Read(lastEvent) : null;
        }

        if (_track is { } previous)
        {
            var sameCharacter = previous.Encounter.CharacterId == fix.Who?.CharacterId;
            if (sameCharacter && previous.SystemId == fix.SystemId) ObserveFightFeed(previous, now);
            var jumped = sameCharacter ? _jumpedAt : null;
            var docked = sameCharacter ? _dockedAt : null;
            if (docked is { } dock && dock >= previous.LastEvent && dock >= previous.Start)
                EndFight(previous, "docked", dock, now);
            else if (jumped is { } jump && jump >= previous.LastEvent && jump > previous.Start)
                EndFight(previous, "jumped out", jump, now);
            else if (!sameCharacter || previous.SystemId != fix.SystemId || previous.LogStart != view.Started || !view.Active)
                EndFight(previous, "combat ended", null, now);
        }

        if (!view.Active || view.Started is not { } started || lastEvent <= _trackEnded) return;
        if (_track is null)
        {
            var start = SegmentStart(recording, started, lastEvent);
            _track = new Track
            {
                Encounter = new FightEncounter(fix.Who?.CharacterId, fix.SystemId, start),
                LogStart = started, LastEvent = lastEvent, Who = fix.Who, Recording = recording, Ship = view.Ship?.Ship
            };
            ObserveFightFeed(_track, start);
        }

        var track = _track;
        foreach (var a in view.Attackers.Where(a => a.Player && a.LastHit >= track.Start))
            if (!track.Players.TryGetValue(a.Name, out var seen) || a.LastHit > seen)
            {
                track.Players[a.Name] = a.LastHit;
                Feed(new Evidence.PlayerEngaged(a.LastHit, track.SystemId, a.Name));
            }
        if (lastEvent >= track.LastEvent)
        {
            track.LastEvent = lastEvent;
            RecordSample(track, view, eventView, now);
        }
    }

    private void EndFight(Track track, string how, DateTime? leftAt, DateTime now)
    {
        var fix = _pilot.Now;
        lock (_gamelog.Fight)
        {
            if (leftAt is { } at)
                track.LastEvent = track.Recording.LastThrough(at, track.LastEvent);
            else if (fix.SystemId == track.SystemId || fix.Who?.CharacterId != track.Encounter.CharacterId)
                track.LastEvent = track.Recording.LastCombat;
            else
                track.Recording.LogGaps.Observe(track.LastEvent, gap: true);
        }
        _track = null;
        _trackEnded = leftAt is { } exit && exit > track.LastEvent ? exit : track.LastEvent;
        _dockedAt = _jumpedAt = null;
        track.LeftAt = leftAt;
        var finalCheck = now.AddMinutes(5.5);
        var minimum = track.LastEvent + PredictionRules.LossGrace;
        track.Checks = [now.AddSeconds(45), now.AddMinutes(3), finalCheck > minimum ? finalCheck : minimum];
        _finishedFights.Add(track);
        Feed(new Evidence.FightEnded(track.LastEvent, track.Encounter, how, leftAt));
        FightEnded(track, leftAt is not null, how, leftAt, now);
    }

    private DateTime SegmentStart(FightRecording recording, DateTime started, DateTime fallback)
    {
        if (started > _trackEnded) return started;
        lock (_gamelog.Fight) return recording.FirstAfter(_trackEnded) ?? fallback;
    }

    partial void RecordSample(Track track, FightState.View view, FightState.View? eventView, DateTime now);
    partial void FightEnded(Track track, bool left, string how, DateTime? leftAt, DateTime now);
}
