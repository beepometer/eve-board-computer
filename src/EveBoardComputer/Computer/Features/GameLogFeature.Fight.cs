using System.Text.Json;
using EveBoardComputer.Auth;
using EveBoardComputer.Dogma;
using EveBoardComputer.Logs;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

/// <summary>The fight (flight assistant phase A): combat lines into <see cref="FightState"/>, its calls into alerts.</summary>
public sealed partial class GameLogFeature
{
    internal sealed class LivePilot(long? id, Guid grant = default)
    {
        internal long? Id { get; } = id;
        internal Guid Grant { get; } = grant;
        internal FightState Fight { get; } = new();
        internal readonly Queue<FightRecording> Completed = new();
        internal string? Log;
        internal volatile bool LogAvailable;
        internal volatile AbyssVisit? Abyss;
        internal DateTime AbyssPositionAt;
        private DateTime _profileAt;
        private DateTime _profileRequiredAfter;
        private long _profileRequest;

        internal void InvalidateProfile(DateTime boundary)
        {
            lock (Fight)
            {
                _profileRequiredAfter = boundary > _profileRequiredAfter ? boundary : _profileRequiredAfter;
                _profileAt = default;
                _profileRequest++;
                Fight.Ship = null;
            }
        }

        internal long? BeginProfileRefresh(DateTime now, bool force)
        {
            lock (Fight)
            {
                if (!force && now - _profileAt < TimeSpan.FromMinutes(Fight.Ship is null ? 1 : 15)) return null;
                _profileAt = now;
                return ++_profileRequest;
            }
        }

        internal bool PublishProfile(long request, FitParser.ParsedFit fit, FightState.ShipProfile profile, DateTime now)
        {
            lock (Fight)
            {
                if (request != _profileRequest || !fit.HasChargeDataAfter(_profileRequiredAfter, now)) return false;
                Fight.Ship = profile with { ItemId = fit.ShipItemId, TypeId = fit.ShipTypeId };
                return true;
            }
        }

        // Caller holds the fight lock.
        internal FightRecording[] TakeCompletedRecordings()
        {
            var recordings = Completed.ToArray();
            Completed.Clear();
            return recordings;
        }

        internal void QueueRecording(FightRecording recording)
        {
            if (recording.LastCombat == default) return;
            Completed.Enqueue(recording);
            if (Completed.Count > 64) Completed.Dequeue();
        }
    }

    private readonly LivePilot _local = new(null);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, LivePilot> _fights = new();
    private readonly SemaphoreSlim _duelGate = new(2);

    private LivePilot LiveFor(PilotFix fix)
    {
        if (fix.Who is not { } who) return _local;
        var live = _fights.GetOrAdd(who.CharacterId, _ => Create());
        if (live.Grant == who.GrantId) return live;
        return _fights.AddOrUpdate(who.CharacterId, _ => Create(), (_, prior) => prior.Grant == who.GrantId ? prior : Create());

        LivePilot Create()
        {
            var state = new LivePilot(who.CharacterId, who.GrantId);
            state.Fight.Npcs = name => _npcs.Ready(ScheduleCatalog)?.Find(name);
            state.Fight.ReactionSeconds = _settings.Current.ReactionSeconds ?? ReactionLearning.DefaultSeconds;
            state.Fight.PlayerSeen += (pilot, ship) => OnPlayerSeen(state.Fight, who.CharacterId, pilot, ship);
            return state;
        }
    }

    internal LivePilot[] FightPilots() => [.. _fights.Values, _local];

    private static void SealFight(LivePilot live, DateTime? dockedAt, (DateTime At, bool Lost)? abyssExit = null)
    {
        lock (live.Fight)
        {
            var recording = live.Fight.Recording;
            recording.DockedAt = dockedAt;
            recording.AbyssExit = abyssExit;
            live.QueueRecording(recording);
            live.Fight.ResetCombat();
        }
    }

    public FightState Fight => LiveFor(_pilot.Now).Fight;
    internal FightState FightFor(long characterId) => LiveFor(FixFor(characterId)).Fight;

    internal FightState.CombatCue[] CombatCues(PilotFix fix, DateTime now)
    {
        if (fix.Who is not { } who || !_fights.TryGetValue(who.CharacterId, out var live) || live.Grant != who.GrantId
            || !live.LogAvailable || fix.ConfirmedDocked(now) || SessionFor(who.CharacterId)?.State == PilotSession.Where.Docked)
            return [];
        return live.Fight.ReadCombatCues(fix, now);
    }

    internal event Action<Alert>? DuelEstimated;

    private void OnPlayerSeen(FightState state, long characterId, string pilot, string? ship)
    {
        var fix = state.Recording.Site ?? FixFor(characterId);
        var started = state.Started;
        if (DuelEstimated is null || ship is null || _dogma is null || fix.Who is not { } who) return;
        var context = DuelContext(pilot, state, fix);
        _settings.TryStartEngineWork(async stop =>
        {
            var entered = false;
            try
            {
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(25), _time);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop, budget.Token);
                await _duelGate.WaitAsync(cts.Token);
                entered = true;
                var result = await DuelService.RunAsync(_dogma, _sdeService, _me, _me.Search, new GameplayService(_me.Client), _zkill,
                    pilot, ship, 3, who.Name, cts.Token, context);
                if (result.Fits.Count == 0 || cts.IsCancellationRequested) return;
                var at = Now;
                var current = FixFor(who.CharacterId);
                bool sameFight;
                lock (state) sameFight = state.Started == started && state.Active(at);
                if (sameFight && current.Who?.GrantId == who.GrantId && current.SystemId == fix.SystemId)
                    DuelEstimated?.Invoke(new Alert(at, 1, "combat", DuelEstimateText(result), RuleId: "fight.duel",
                        SystemId: fix.SystemId == 0 ? null : fix.SystemId, Subject: pilot,
                        Payload: JsonSerializer.SerializeToElement(new
                        {
                            fight_start = started
                        }, AlertJournal.LineJson)) { CharacterId = who.CharacterId });
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Duel estimate for {Pilot} failed", pilot);
            }
            finally
            {
                if (entered) _duelGate.Release();
            }
        }, _logger);
    }

    /// <summary>
    /// What the fight tells the duel model about <paramref name="pilot"/>: other players shooting you
    /// (players on you minus this one), the last Local paste in this system, and the weapon named
    /// on most of their hits with their biggest hit.
    /// </summary>
    internal DuelService.Context DuelContext(string pilot) => DuelContext(pilot, Fight, _pilot.Now);

    private DuelService.Context DuelContext(string pilot, FightState fight, PilotFix fix)
    {
        var now = Now;
        int others;
        FightState.PlayerFire? fire;
        lock (fight)
        {
            others = Math.Max(0, fight.PlayersOnYou(now) - 1);
            fire = fight.FireOf(pilot);
        }
        var local = _scans?.RecentLocal(ScanMemory.Scope.For(fix), now);
        return new DuelService.Context(others, local, fire is null ? null : new DuelModel.Observed(fire.Weapon, fire.TopHit > 0 ? fire.TopHit : null));
    }

    internal static string DuelEstimateText(DuelService.Result result)
    {
        var fits = result.Fits.Count;
        var tackle = result.Fits.Count(f => f.Scram || f.Point || f.Web);
        var neuts = result.Fits.Count(f => f.Neut);
        return $"{result.Ship} · {fits} loss {(fits == 1 ? "fit" : "fits")}"
            + (tackle > 0 ? $" · {tackle} with tackle" : "") + (neuts > 0 ? $" · {neuts} with neuts" : "");
    }

    internal void HandleCombat(string line)
    {
        var fix = _pilot.Now;
        if (EveLogService.ParseGameLine(line) is { } parsed)
            HandleCombat(LiveFor(fix), fix, parsed, null, null, fix.Who?.Name);
    }

    private void HandleCombat(LivePilot live, PilotFix fix, LogLine line, PilotSession.Snapshot? session,
        string? initialSystem, string? listener)
    {
        var fight = live.Fight;
        var visit = live.Abyss;
        if (line.Time < (visit?.Entry ?? live.AbyssPositionAt)) return;
        var pilot = visit is null && session?.State == PilotSession.Where.Docked ? null : fix.Who;
        var place = session?.System ?? initialSystem ?? fix.SystemName;
        var system = visit?.System ?? (place is null ? fix.SystemId : fix.Sde?.SystemByName.GetValueOrDefault(place) ?? 0);
        var site = fix with { SystemId = system };
        if (visit is not null) place = site.SystemName;

        List<FightState.Call> calls;
        DateTime? started;
        lock (fight)
        {
            var previous = fight.Recording;
            calls = fight.Feed(line, Now, site, listener, visit?.Entry);
            if (previous != fight.Recording) live.QueueRecording(previous);
            started = fight.Started;
        }
        RaiseFightCalls(calls, pilot, started, system, place, live.Id);
    }

    /// <summary>Calls that become due between lines (see <see cref="FightState.Tick"/>).</summary>
    private void TickFight(LivePilot live)
    {
        if (!live.LogAvailable || live.Abyss is null && SessionFor(live.Id)?.State == PilotSession.Where.Docked) return;
        List<FightState.Call> calls;
        FightRecording recording;
        lock (live.Fight)
        {
            calls = live.Fight.Tick(Now);
            recording = live.Fight.Recording;
        }
        var site = recording.Site;
        var session = SessionFor(live.Id);
        RaiseFightCalls(calls, site?.Who, recording.Start, site?.SystemId ?? 0, site?.SystemName ?? session?.System, live.Id);
    }

    private void RaiseFightCalls(List<FightState.Call> calls, StoredCharacter? pilot, DateTime? started,
        long system, string? place, long? characterId)
    {
        foreach (var c in calls)
        {
            AlertDelivery? delivery = null;
            if (c.Cue is { } cue && pilot is not null && started is { } fight)
            {
                var incident = $"fight:{pilot.CharacterId}:{system}:{fight.Ticks}:{cue.Kind}:{cue.At.Ticks}";
                delivery = new(incident, cue.Stage, cue.Title, pilot.CharacterId, pilot.Name, place,
                    cue.At, cue.Expires, cue.Expires, cue.Kind is "scram" or "point" ? AwayAlerts.Tackle : AwayAlerts.None,
                    FromSystem: system, Source: cue.Source);
            }
            var alt = pilot is not null && pilot.CharacterId != _pilot.Now.Who?.CharacterId;
            _alerts.Raise(c.Priority, "combat", c.Text, alt ? $"{pilot!.Name}. {c.Speech}" : c.Speech,
                facts: new AlertFacts(c.Rule, SystemId: system == 0 ? null : system, Subject: c.Cue?.Source,
                    Payload: new { why = c.Why }, CharacterId: characterId),
                delivery: delivery, useFollowedPilot: false);
        }
    }

    /// <summary>Pilot input ("armor sixty") or a measured reading pins the HP estimate.</summary>
    public void FightAnchor(double? shield, double? armor, double? hull, string source)
    {
        var fight = Fight;
        var at = Now;
        lock (fight) fight.Anchor(at, shield, armor, hull, source);
        if (_pilot.Now.Who is { } who)
        {
            try { _abyss?.SampleHp(who.CharacterId, at, shield, armor, hull); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { _logger.LogWarning(ex, "Abyss HP sample could not be saved"); }
        }
    }

    public void FightMission(string title, List<FightState.MissionWave>? waves) => Fight.SetMission(title, waves);

    public object FightSnapshot()
    {
        var fight = Fight;
        lock (fight) return fight.Snapshot(Now);
    }

    internal const string UndockChargeWarning = "fit.undock_no_charges";

    internal static AlertDelivery UndockChargeDelivery(long pilot, string name, DateTime at, IEnumerable<string> modules)
        => new($"undock:{pilot}:{at.Ticks}", 1,
            "No charges · " + string.Join(", ", modules.GroupBy(m => m)
                .Select(g => g.Count() == 1 ? g.Key : $"{g.Count()}× {g.Key}")), pilot, name,
            null, at, at.AddMinutes(2), at.AddMinutes(2));

    internal static FitCharges.MissingCharge[] UndockMissingCharges(FitEngine engine, FitParser.ParsedFit fit,
        PilotSession.Snapshot? session, DateTime undockedAt, DateTime now)
        // The undock bounds the last possible station refit, which the game log does not report.
        => session is { State: PilotSession.Where.InSpace } && session.UndockedAt == undockedAt &&
            now - undockedAt < TimeSpan.FromMinutes(2) && fit.HasChargeDataAfter(undockedAt, now)
            ? FitCharges.Missing(engine, fit, fit.Cargo) : [];

    internal static FightState.ShipProfile BuildShipProfile(FitEngine engine, FitParser.ParsedFit fit)
    {
        var s = FitStats.Compute(engine, null, simulateCap: false);
        return new(fit.Name, s.Tank.Layer("shield").Hp, s.Tank.Layer("armor").Hp, s.Tank.Layer("hull").Hp,
            s.Tank.ArmorRepHpPerSecond ?? 0, s.Tank.ShieldBoostHpPerSecond ?? 0, s.Navigation.Align(),
            TurretGeometry.From(s.Damage.Weapons), FightProfiles.Resonance(s.Tank))
        {
            Capacitor = FightCapacitorFit.Read(engine, fit)
        };
    }

    /// <summary>The flown ship through the fitting engine, refreshed every 15 minutes.</summary>
    public async Task RefreshShipProfileAsync(CancellationToken stop, bool force = false, StoredCharacter? character = null,
        DateTime? undockedAt = null)
    {
        var fix = character is null ? _pilot.Now : FixFor(character.CharacterId);
        if (_dogma is null || fix.Who is not { } who) return;
        var live = LiveFor(fix);
        if (live.BeginProfileRefresh(Now, force) is not { } request) return;
        try
        {
            var analysis = new FitAnalysisService(_dogma, _sdeService, _me);
            var prepare = await analysis.PrepareAsync(new("current", "mine", Character: who.CharacterId.ToString()),
                requireLogin: true, stop);
            var context = await prepare("current");
            var fit = context.Fit;
            if (fit.Unknown.Count != 0) return;
            var engine = context.BuildChosen(fit);
            var profile = BuildShipProfile(engine, fit);
            if (FixFor(who.CharacterId).Who?.GrantId != who.GrantId || !live.PublishProfile(request, fit, profile, Now)) return;
            if (undockedAt is { } at && IsFollowed(who.CharacterId) && _pilot.Now.Who?.GrantId == who.GrantId)
            {
                var missing = UndockMissingCharges(engine, fit, SessionFor(who.CharacterId), at, Now);
                if (missing.Length > 0)
                {
                    var delivery = UndockChargeDelivery(who.CharacterId, who.Name, at, missing.Select(m => m.Module));
                    _alerts.Raise(2, "briefing", delivery.Title, facts: new AlertFacts(UndockChargeWarning,
                        CharacterId: who.CharacterId), delivery: delivery);
                }
            }
            _logger.LogInformation("Fight profile: {Ship} {Shield}/{Armor}/{Hull} HP, reps {Rep}/s, align {Align}s", profile.Ship, profile.Shield, profile.Armor, profile.Hull, profile.ArmorRepPerSecond + profile.ShieldRepPerSecond, profile.AlignSeconds);
        }
        catch (Exception ex) when (ex is Esi.EsiApiException or HttpRequestException or ArgumentException or InvalidOperationException or KeyNotFoundException or System.Text.Json.JsonException or Auth.SsoException
                                   or TaskCanceledException or IOException or UnauthorizedAccessException or NotLoggedInException)
        {
            _logger.LogDebug(ex, "Fight profile not refreshed");
        }
    }
}
