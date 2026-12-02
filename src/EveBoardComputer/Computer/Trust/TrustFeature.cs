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
    private readonly Services.Abyss.AbyssHistory? _abyss;
    private readonly Logs.EveLogService? _logs;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly string _folder;
    private readonly ChannelReader<PilotTracker.Movement> _moves;
    private readonly object _reviewLock = new();

    /// <summary>The engine's clock (a fake one in replay tests).</summary>
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public TrustFeature(AlertBus bus, GameLogFeature gamelog, KillfeedFeature killfeed, PilotTracker pilot, SettingsStore settings,
        ComputerOptions options, IPilotKillmails killmails, ILogger<TrustFeature> logger, TimeProvider? time = null,
        Services.Abyss.AbyssHistory? abyss = null, Logs.EveLogService? logs = null)
    {
        _bus = bus;
        _gamelog = gamelog;
        _pilot = pilot;
        _moves = pilot.ObserveMoves().Reader;
        _killfeed = killfeed;
        _settings = settings;
        _killmails = killmails;
        _abyss = abyss;
        _logs = logs;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _folder = options.Folder;
        _debriefs = new JsonLineStore<Debrief>(_folder, DebriefsFile, d => d.Id);
        _fightShares = new AssistantFile(_folder, "fight-shares.json");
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
                await Task.Delay(_tracks.Count == 0 ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(1), _time, stop);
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
            WatchMoves(now);
            foreach (var live in _gamelog.FightPilots())
                WatchFight(now, _pilot.FixFor(live.Id), live);
            PublishAbyssDebriefs();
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
        var fight = alert.CharacterId is { } id ? _gamelog.FightFor(id) : _gamelog.Fight;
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
        => recording.LastCombat == default || recording == _endedRecordings.GetValueOrDefault(recording.Site?.Who?.CharacterId ?? 0) || recording.Site is not { } site
            ? null : new FightEncounter(site.Who?.CharacterId, site.SystemId, recording.Start);

    private void Feed(Evidence e)
    {
        Ledger.Feed(e);
        OnEvidence(e);
    }

    partial void OnEvidence(Evidence e);

    // ---- the pilot: jumps ----

    private readonly List<PilotTracker.Movement> _loggedExits = [];
    private static readonly TimeSpan ExitLogWait = TimeSpan.FromSeconds(15);
    internal const string UnconfirmedExit = "exit unconfirmed";

    private void WatchMoves(DateTime now)
    {
        _loggedExits.RemoveAll(move => now - move.Observed > ExitLogWait);
        while (_moves.TryRead(out var move))
        {
            if (move.From == 0 || move.At is not { } jump) continue;
            _loggedExits.Add(move);
            Feed(new Evidence.Arrived(jump, move.From, move.To, move.CharacterId));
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
        public bool Finalized;
        public bool Lost;
        public ReactionSample? Reaction;
        public readonly Dictionary<string, DateTime> Players = new(StringComparer.Ordinal);
        public readonly List<FightSample> Samples = [];
        public required FightRecording Recording;
        public required FightState State;
        public string? Ship;
    }

    private readonly Dictionary<long, Track> _tracks = [];
    private readonly List<Track> _finishedFights = [];
    private readonly Dictionary<long, FightRecording> _endedRecordings = [];
    private static readonly TimeSpan FightLogGrace = TimeSpan.FromSeconds(10);

    private void WatchFight(DateTime now, PilotFix fix, GameLogFeature.LivePilot pilot)
    {
        if (pilot.Id is null && fix.Who is not null) return;
        var key = pilot.Id ?? 0;
        var fight = pilot.Fight;
        FightRecording[] completed;
        FightRecording recording;
        FightState.View view;
        FightState.View? eventView;
        bool timedOut;
        lock (fight)
        {
            completed = pilot.TakeCompletedRecordings();
            recording = fight.Recording;
            view = fight.Read(now);
            // A late log line can still extend the same recording after it stops looking active.
            timedOut = !fight.Active(now - FightLogGrace);
            eventView = view.Active && recording.LastCombat != _tracks.GetValueOrDefault(key)?.SampledEvent
                ? fight.Read(recording.LastCombat, review: true) : null;
        }
        foreach (var previous in completed)
            Observe(previous, null, null, completed: true);
        Observe(recording, view, eventView, completed: timedOut);

        void Observe(FightRecording frame, FightState.View? live, FightState.View? logged, bool completed)
        {
            if (CurrentEncounter(frame) is not { } encounter) return;
            if (_tracks.TryGetValue(key, out var track) && track.Recording != frame)
            {
                EndFight(track, track.LocationChangedAt is not null ? UnconfirmedExit : "combat ended", null, now);
                track = null;
            }

            if (track is null)
            {
                _tracks[key] = track = new Track
                {
                    Encounter = encounter, LastEvent = frame.LastCombat, Who = frame.Site?.Who,
                    State = fight, Recording = frame, Ship = live?.Ship?.Ship ?? frame.Ship
                };
            }

            var sameCharacter = encounter.CharacterId == fix.Who?.CharacterId
                && (pilot.Id is null || pilot.Grant == fix.Who?.GrantId);
            var lastEvent = frame.LastCombat;
            var jump = _loggedExits.Where(move => move.CharacterId == encounter.CharacterId && move.From == encounter.SystemId
                    && move.At >= lastEvent && move.At >= encounter.Start)
                .MinBy(move => move.At);
            var docked = frame.DockedAt >= lastEvent ? frame.DockedAt : null;
            track.LastEvent = lastEvent;
            if (live is not null)
            {
                foreach (var a in live.Attackers.Where(a => a.Player && a.LastHit >= track.Start))
                    if (!track.Players.TryGetValue(a.Name, out var seen) || a.LastHit > seen)
                    {
                        track.Players[a.Name] = a.LastHit;
                        Feed(new Evidence.PlayerEngaged(a.LastHit, track.SystemId, a.Name, encounter.CharacterId));
                    }
                if (live.Active)
                    RecordSample(track, live, track.SampledEvent != lastEvent ? logged : null, now);
            }
            if (frame.AbyssEntry is not null)
            {
                if (live is null && frame.AbyssExit is { } exit)
                {
                    track.Lost |= exit.Outcome == AbyssOutcome.Lost;
                    EndFight(track, exit.Outcome switch
                    {
                        AbyssOutcome.Lost => "ship lost",
                        AbyssOutcome.LikelyLost => AbyssExit.LikelyLost,
                        _ => AbyssExit.Left
                    }, exit.At, now);
                }
                return;
            }
            if (docked is { } dock && (jump is null || dock < jump.At))
                EndFight(track, "docked", dock, now);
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
        var key = track.Encounter.CharacterId ?? 0;
        _tracks.Remove(key);
        _endedRecordings[key] = track.Recording;
        track.LeftAt = leftAt;
        var finalCheck = now.AddMinutes(5.5);
        var minimum = track.LastEvent + PredictionRules.LossGrace;
        var lastAbyssCheck = leftAt + AbyssExit.LossWindow - TimeSpan.FromMinutes(1);
        track.Checks = track.Recording.AbyssExit is { Outcome: AbyssOutcome.LikelyLost }
            && lastAbyssCheck is { } check && check > finalCheck
            ? [now.AddSeconds(45), now.AddMinutes(3), finalCheck, check]
            : [now.AddSeconds(45), now.AddMinutes(3), finalCheck > minimum ? finalCheck : minimum];
        _finishedFights.Add(track);
        Feed(new Evidence.FightEnded(track.LastEvent, track.Encounter, how, leftAt));
        FightEnded(track, leftAt is not null && (track.Recording.AbyssExit is null or { Outcome: AbyssOutcome.Left }), how, leftAt, now);
    }

    partial void RecordSample(Track track, FightState.View view, FightState.View? eventView, DateTime now);
    partial void FightEnded(Track track, bool left, string how, DateTime? leftAt, DateTime now);
}
