using System.Text.Json;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

/// <summary>The fight (flight assistant phase A): combat lines into <see cref="FightState"/>, its calls into alerts.</summary>
public sealed partial class GameLogFeature
{
    private readonly FightState _fight = new();
    private readonly SemaphoreSlim _duelGate = new(2);
    private bool _duelHooked;
    private readonly Queue<FightRecording> _completedRecordings = new();

    // Read and written under the FightState lock.
    internal FightRecording[] TakeCompletedRecordings()
    {
        var recordings = _completedRecordings.ToArray();
        _completedRecordings.Clear();
        return recordings;
    }

    private void QueueRecording(FightRecording recording)
    {
        if (recording.LastCombat == default) return;
        _completedRecordings.Enqueue(recording);
        if (_completedRecordings.Count > 64) _completedRecordings.Dequeue();
    }

    private void SealFight(DateTime? dockedAt)
    {
        lock (_fight)
        {
            var recording = _fight.Recording;
            recording.DockedAt = dockedAt;
            QueueRecording(recording);
            _fight.ResetCombat();
        }
    }

    /// <summary>The live fight rebuilt from the combat log.</summary>
    public FightState Fight => _fight;

    internal event Action<Alert>? DuelEstimated;

    private void OnPlayerSeen(string pilot, string? ship)
    {
        var fix = _fight.Recording.Site ?? _pilot.Now;
        var started = _fight.Started;
        if (DuelEstimated is null || ship is null || _dogma is null || fix.Who is not { } who) return;
        var context = DuelContext(pilot);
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
                var current = _pilot.Now;
                bool sameFight;
                lock (_fight) sameFight = _fight.Started == started && _fight.Active(at);
                if (sameFight && current.Who?.CharacterId == who.CharacterId && current.SystemId == fix.SystemId)
                    DuelEstimated?.Invoke(new Alert(at, 1, "combat", DuelEstimateText(result), RuleId: "fight.duel",
                        Confidence: result.PWin, SystemId: fix.SystemId == 0 ? null : fix.SystemId, Subject: pilot,
                        Payload: JsonSerializer.SerializeToElement(new
                        {
                            ship = result.Ship, opponent_id = result.OpponentId, fight_start = started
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
    internal DuelService.Context DuelContext(string pilot)
    {
        var now = Now;
        int others;
        FightState.PlayerFire? fire;
        lock (_fight)
        {
            others = Math.Max(0, _fight.PlayersOnYou(now) - 1);
            fire = _fight.FireOf(pilot);
        }
        var local = _scans?.RecentLocal(ScanMemory.Scope.For(_pilot.Now), now);
        return new DuelService.Context(others, local, fire is null ? null : new DuelModel.Observed(fire.Weapon, fire.TopHit > 0 ? fire.TopHit : null));
    }

    internal static string DuelEstimateText(DuelService.Result result)
        => $"Win chance vs {result.Pilot} ({result.Ship}) · {result.PWin:P0} ({result.PWinLow:P0}–{result.PWinHigh:P0})";

    /// <summary>One stripped combat-log line of the followed pilot.</summary>
    internal void HandleCombat(string line, long? logPilot = null, PilotSession.Snapshot? session = null, string? initialSystem = null,
        string? listener = null)
    {
        if (!_duelHooked)
        {
            _fight.PlayerSeen += OnPlayerSeen;
            _duelHooked = true;
            _ = _npcs.Ready(ScheduleCatalog);
        }
        var fix = _pilot.Now;
        var pilot = fix.Who is { } who && who.CharacterId == logPilot
            && session?.State != PilotSession.Where.Docked ? who : null;
        var place = session?.System ?? initialSystem ?? fix.SystemName;
        var system = place is null ? fix.SystemId : fix.Sde?.SystemByName.GetValueOrDefault(place) ?? 0;
        var site = fix with { SystemId = system };

        List<FightState.Call> calls;
        DateTime? started;
        lock (_fight)
        {
            var previous = _fight.Recording;
            calls = _fight.Feed(line, Now, site, listener);
            if (previous != _fight.Recording) QueueRecording(previous);
            started = _fight.Started;
        }
        RaiseFightCalls(calls, pilot, started, system, place);
    }

    /// <summary>Calls that become due between lines (see <see cref="FightState.Tick"/>).</summary>
    private void TickFight()
    {
        List<FightState.Call> calls;
        long system;
        lock (_fight)
        {
            calls = _fight.Tick(Now);
            system = _fight.Recording.Site?.SystemId ?? 0;
        }
        RaiseFightCalls(calls, system: system);
    }

    private void RaiseFightCalls(List<FightState.Call> calls, Auth.StoredCharacter? pilot = null, DateTime? started = null,
        long system = 0, string? place = null)
    {
        foreach (var c in calls)
        {
            AlertDelivery? delivery = null;
            if (c.Cue is { } cue && pilot is not null && started is { } fight && _pilot.Now.Who?.CharacterId == pilot.CharacterId)
            {
                var (stage, title) = cue.Kind switch
                {
                    "scram" => (3, "Scram attempt"),
                    "point" => (2, "Warp disruption attempt"),
                    _ => (1, "Player contact")
                };
                delivery = new($"fight:{pilot.CharacterId}:{system}:{fight.Ticks}:{cue.Source}", stage, title, pilot.CharacterId, pilot.Name,
                    place, cue.At, cue.Expires, cue.At.AddHours(24), cue.Player && stage > 1 ? AwayAlerts.Tackle : AwayAlerts.None,
                    FromSystem: system, Source: cue.Ship is null ? cue.Source : $"{cue.Source} · {cue.Ship}");
            }
            _alerts.Raise(c.Priority, "combat", c.Text, c.Speech, key: $"fight:{c.Speech}", cooldown: TimeSpan.FromSeconds(c.Priority >= 2 ? 15 : 30),
                facts: new AlertFacts(c.Rule, SystemId: system == 0 ? null : system, Subject: c.Speech, Payload: new { why = c.Why }),
                delivery: delivery);
        }
    }

    /// <summary>Pilot input ("armor sixty", "rep on") or a measured reading pins the HP estimate.</summary>
    public void FightAnchor(double? shield, double? armor, double? hull, string source)
    {
        lock (_fight) _fight.Anchor(Now, shield, armor, hull, source);
    }

    /// <summary>Fly this mission: its waves and triggers feed the fight calls.</summary>
    public void FightMission(string title, List<FightState.MissionWave>? waves) => _fight.SetMission(title, waves);

    public void FightRepairer(bool running)
    {
        lock (_fight) _fight.Repairer(Now, running);
    }

    public object FightSnapshot()
    {
        lock (_fight) return _fight.Snapshot(Now);
    }

    private DateTime _profileAt = DateTime.MinValue;

    private void ResetFollowedFight()
    {
        lock (_fight)
        {
            QueueRecording(_fight.Recording);
            _fight.ClearFollowedPilot();
            _combatLog = null;
            _profileAt = DateTime.MinValue;
        }
    }

    /// <summary>The flown ship through the fitting engine (raw HP per layer, repairs, align), refreshed every 15 minutes.</summary>
    public async Task RefreshShipProfileAsync(CancellationToken stop, bool force = false)
    {
        if (_dogma is null || _pilot.Now.Who is not { } who) return;
        lock (_fight)
        {
            if (_pilot.Now.Who?.CharacterId != who.CharacterId || !force && Now - _profileAt < TimeSpan.FromMinutes(15)) return;
            _profileAt = Now;
        }
        try
        {
            var fit = await new FitAnalysisService(_dogma, _sdeService, _me).CurrentShipAsync(who.Name, null, stop);
            var s = fit.Stats;
            // The main weapon (most damage) and its loaded charge, for the ammunition advice
            var main = s.Damage.Weapons.MaxBy(w => w.Dps);
            var profile = new FightState.ShipProfile(fit.Name, s.Tank.Layer("shield").Hp, s.Tank.Layer("armor").Hp, s.Tank.Layer("hull").Hp,
                s.Tank.ArmorRepHpPerSecond ?? 0, s.Tank.ShieldBoostHpPerSecond ?? 0, s.Navigation.Align(),
                s.Capacitor.Capacity, s.Capacitor.RechargeSeconds, s.Capacitor.UsagePerSecond, s.Damage.ByTypeDps.Shares(),
                TurretGeometry.From(s.Damage.Weapons), FightProfiles.Resonance(s.Tank), main?.Weapon, main?.Charge);
            lock (_fight)
            {
                if (_pilot.Now.Who?.CharacterId != who.CharacterId) return;
                _fight.Ship = profile;
            }
            _logger.LogInformation("Fight profile: {Ship} {Shield}/{Armor}/{Hull} HP, reps {Rep}/s, align {Align}s", profile.Ship, profile.Shield, profile.Armor, profile.Hull, profile.ArmorRepPerSecond + profile.ShieldRepPerSecond, profile.AlignSeconds);
        }
        catch (Exception ex) when (ex is Esi.EsiApiException or HttpRequestException or ArgumentException or InvalidOperationException or KeyNotFoundException or System.Text.Json.JsonException or Auth.SsoException
                                   or TaskCanceledException or IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Fight profile not refreshed");
        }
    }
}
