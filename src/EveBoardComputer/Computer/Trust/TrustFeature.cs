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
    private readonly PilotTracker _pilot;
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
        lock (_reviewLock) ReconcileDebriefs();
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
        _pilot.ForCharacter(null, fix =>
        {
            lock (_reviewLock)
            {
                WatchPilot(now, fix);
                WatchFight(now, fix);
            }
            return true;
        });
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
        var fight = _gamelog.Fight;
        lock (fight)
        {
            var recording = fight.Recording;
            var encounter = CurrentEncounter(recording);
            if (encounter is null || !fight.Active(alert.Time)
                || alert.CharacterId is { } character && character != encounter.CharacterId
                || alert.SystemId is { } system && system != encounter.SystemId) return null;
            if (alert.Payload is { ValueKind: System.Text.Json.JsonValueKind.Object } payload
                && payload.TryGetProperty("fight_start", out var value)
                && (value.ValueKind != System.Text.Json.JsonValueKind.String || !value.TryGetDateTime(out var called) || called != encounter.Start))
                return null;
            return encounter;
        }
    }

    private FightEncounter? CurrentEncounter(FightRecording recording)
        => recording.LastCombat == default || recording == _endedRecording || recording.Site is not { } site
            ? null : new FightEncounter(site.Who?.CharacterId, site.SystemId, recording.Start);

    private void Feed(Evidence e)
    {
        Ledger.Feed(e);
        OnEvidence(e);
    }

    partial void OnEvidence(Evidence e);

    // ---- the pilot: jumps, docking ----

    private long? _observedCharacter;
    private PilotSession.Where _where = PilotSession.Where.Unknown;
    private DateTime? _dockedAt;
    private readonly List<PilotTracker.Movement> _loggedExits = [];
    private static readonly TimeSpan ExitLogWait = TimeSpan.FromSeconds(15);
    internal const string UnconfirmedExit = "exit unconfirmed";

    private void WatchPilot(DateTime now, PilotFix fix)
    {
        var character = fix.Who?.CharacterId;
        var session = _gamelog.SessionFor(character);
        if (_observedCharacter != character)
        {
            if (_track is { } running) running.FeedInterrupted = true;
            foreach (var track in _finishedFights) track.FeedInterrupted = true;
            _observedCharacter = character;
            _where = PilotSession.Where.Unknown;
            _dockedAt = null;
        }

        _loggedExits.RemoveAll(move => now - move.Observed > ExitLogWait);
        while (_moves.TryRead(out var move))
        {
            if (move.From == 0 || move.At is not { } jump) continue;
            _loggedExits.Add(move);
            if (move.CharacterId == character)
                Feed(new Evidence.Arrived(jump, move.From, move.To));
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
        public StoredCharacter? Who;
        public DateTime Start => Encounter.Start;
        public long SystemId => Encounter.SystemId;
        public DateTime LastEvent;
        public DateTime? SampledEvent;
        public DateTime? LeftAt;
        public DateTime? LocationChangedAt;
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
    private FightRecording? _endedRecording;

    private void WatchFight(DateTime now, PilotFix fix)
    {
        var fight = _gamelog.Fight;
        FightRecording[] completed;
        FightRecording recording;
        FightState.View view;
        FightState.View? eventView;
        lock (fight)
        {
            completed = _gamelog.TakeCompletedRecordings();
            recording = fight.Recording;
            view = fight.Read(now);
            eventView = view.Active && recording.LastCombat != _track?.SampledEvent
                ? fight.Read(recording.LastCombat) : null;
        }
        foreach (var previous in completed)
            Observe(previous, null, null, completed: true);
        Observe(recording, view, eventView, completed: !view.Active);

        void Observe(FightRecording frame, FightState.View? live, FightState.View? logged, bool completed)
        {
            if (CurrentEncounter(frame) is not { } encounter) return;
            if (_track is { } old && old.Recording != frame)
                EndFight(old, old.LocationChangedAt is not null ? UnconfirmedExit : "combat ended", null, now);

            if (_track is null)
            {
                _track = new Track
                {
                    Encounter = encounter, LastEvent = frame.LastCombat, Who = frame.Site?.Who,
                    Recording = frame, Ship = live?.Ship?.Ship ?? frame.Ship
                };
                ObserveFightFeed(_track, encounter.Start);
            }

            var track = _track;
            var sameCharacter = encounter.CharacterId == fix.Who?.CharacterId;
            if (sameCharacter) ObserveFightFeed(track, now);
            var lastEvent = frame.LastCombat;
            var jump = _loggedExits.Where(move => move.CharacterId == encounter.CharacterId && move.From == encounter.SystemId
                    && move.At >= lastEvent && move.At >= encounter.Start)
                .MinBy(move => move.At);
            var docked = sameCharacter && _dockedAt >= lastEvent && _dockedAt >= encounter.Start ? _dockedAt : null;
            track.LastEvent = lastEvent;
            if (live is not null)
            {
                foreach (var a in live.Attackers.Where(a => a.Player && a.LastHit >= track.Start))
                    if (!track.Players.TryGetValue(a.Name, out var seen) || a.LastHit > seen)
                    {
                        track.Players[a.Name] = a.LastHit;
                        Feed(new Evidence.PlayerEngaged(a.LastHit, track.SystemId, a.Name));
                    }
                if (live.Active)
                    RecordSample(track, live, track.SampledEvent != lastEvent ? logged : null, now);
            }
            if (docked is { } dock && (jump is null || dock < jump.At))
            {
                _dockedAt = null;
                EndFight(track, "docked", dock, now);
            }
            else if (jump?.At is { } jumped)
            {
                _loggedExits.Remove(jump);
                EndFight(track, "jumped out", jumped, now);
            }
            else if (sameCharacter && fix.SystemId != 0 && encounter.SystemId != 0 && fix.SystemId != encounter.SystemId)
            {
                track.LocationChangedAt ??= now;
                if (completed && live is null || now - track.LocationChangedAt >= ExitLogWait)
                    EndFight(track, UnconfirmedExit, null, now);
            }
            else if (completed || !sameCharacter)
                EndFight(track, track.LocationChangedAt is not null ? UnconfirmedExit : "combat ended", null, now);
        }
    }

    private void EndFight(Track track, string how, DateTime? leftAt, DateTime now)
    {
        _track = null;
        _endedRecording = track.Recording;
        track.LeftAt = leftAt;
        var finalCheck = now.AddMinutes(5.5);
        var minimum = track.LastEvent + PredictionRules.LossGrace;
        track.Checks = [now.AddSeconds(45), now.AddMinutes(3), finalCheck > minimum ? finalCheck : minimum];
        _finishedFights.Add(track);
        Feed(new Evidence.FightEnded(track.LastEvent, track.Encounter, how, leftAt));
        FightEnded(track, leftAt is not null, how, leftAt, now);
    }

    partial void RecordSample(Track track, FightState.View view, FightState.View? eventView, DateTime now);
    partial void FightEnded(Track track, bool left, string how, DateTime? leftAt, DateTime now);
}
