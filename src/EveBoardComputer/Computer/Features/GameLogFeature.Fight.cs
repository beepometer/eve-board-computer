using System.Collections.Concurrent;
using System.Text.Json;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

/// <summary>The fight (flight assistant phase A): combat lines into <see cref="FightState"/>, its calls into alerts.</summary>
public sealed partial class GameLogFeature
{
    private readonly FightState _fight = new();
    private readonly ConcurrentDictionary<(string, string), (DateTime At, string Spoken, string Text)> _duels = new();
    private readonly ConcurrentDictionary<(string, string), byte> _duelsRunning = new();
    private readonly SemaphoreSlim _duelGate = new(2);
    private bool _duelHooked;

    /// <summary>The live fight rebuilt from the combat log.</summary>
    public FightState Fight => _fight;

    /// <summary>
    /// A player engaged: work out the duel (their likely fits against this ship) and say it,
    /// a few seconds after "Player. Comet." Cached per pilot and hull for 30 minutes.
    /// </summary>
    private void OnPlayerSeen(string pilot, string? ship)
    {
        if (ship is null || _dogma is null || _pilot.Now.Who is not { } who) return;
        if (!_duelsRunning.TryAdd((pilot, ship), 0)) return; // already being worked out
        _ = Task.Run(async () =>
        {
            await _duelGate.WaitAsync();
            try
            {
                if (!_duels.TryGetValue((pilot, ship), out var d) || DateTime.UtcNow - d.At > TimeSpan.FromMinutes(30))
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                    var r = await DuelService.RunAsync(_dogma, _sdeService, _me, _me.Search, new GameplayService(_me.Client), _zkill, pilot, ship, 3, who.Name, cts.Token);
                    if (r.Fits.Count == 0) return;
                    var f = r.Fits[0];
                    d = (DateTime.UtcNow, $"{ship}: {r.Spoken}",
                        $"Duel vs {pilot} ({r.Ship}): {r.Verdict} Best case for them: they kill you in {(double.IsInfinity(r.Fits.Min(x => x.TheyKillMeS)) ? "never" : $"{r.Fits.Min(x => x.TheyKillMeS):0} s")}, you kill them in {(double.IsInfinity(r.Fits.Max(x => x.IKillThemS)) ? "never" : $"{r.Fits.Max(x => x.IKillThemS):0} s")} (paper numbers, their skills all V).");
                    _duels[(pilot, ship)] = d;
                }
                if (_fight.Active(DateTime.UtcNow))
                    _alerts.Raise(2, "combat", d.Text, d.Spoken, key: $"duel:{pilot}", cooldown: TimeSpan.FromMinutes(5),
                        facts: new AlertFacts("fight.duel", Subject: pilot, Payload: new { ship }));
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Duel verdict for {Pilot} failed", pilot);
            }
            finally
            {
                _duelGate.Release();
                _duelsRunning.TryRemove((pilot, ship), out _);
            }
        });
    }

    /// <summary>One stripped combat-log line of the followed pilot.</summary>
    internal void HandleCombat(string line)
    {
        if (!_duelHooked)
        {
            _fight.PlayerSeen += OnPlayerSeen;
            _duelHooked = true;
        }
        List<FightState.Call> calls;
        lock (_fight)
            calls = _fight.Feed(line, DateTime.UtcNow);
        RaiseFightCalls(calls);
    }

    /// <summary>Advice the throttle held back (see <see cref="FightState.Tick"/>).</summary>
    private void TickFight()
    {
        List<FightState.Call> calls;
        lock (_fight)
            calls = _fight.Tick(DateTime.UtcNow);
        RaiseFightCalls(calls);
    }

    private void RaiseFightCalls(List<FightState.Call> calls)
    {
        foreach (var c in calls)
            _alerts.Raise(c.Priority, "combat", c.Text, c.Speech, key: $"fight:{c.Speech}", cooldown: TimeSpan.FromSeconds(c.Priority >= 2 ? 15 : 30),
                facts: new AlertFacts("fight.call", Subject: c.Speech, Payload: new { why = c.Why }));
    }

    /// <summary>Pilot input ("armor sixty", "rep on") or a measured reading pins the HP estimate.</summary>
    public void FightAnchor(double? shield, double? armor, double? hull, string source)
    {
        lock (_fight) _fight.Anchor(DateTime.UtcNow, shield, armor, hull, source);
    }

    /// <summary>Fly this mission: its waves and triggers feed the fight calls.</summary>
    public void FightMission(string title, List<FightState.MissionWave>? waves) => _fight.SetMission(title, waves);

    public void FightRepairer(bool running)
    {
        lock (_fight) _fight.Repairer(DateTime.UtcNow, running);
    }

    public object FightSnapshot()
    {
        lock (_fight) return _fight.Snapshot(DateTime.UtcNow);
    }

    private static readonly JsonSerializerOptions SnapshotJson = new() { PropertyNamingPolicy = null };
    private readonly object _sharedFightLock = new();
    private (DateTime At, string? Json) _sharedFight;

    /// <summary>
    /// The fight snapshot as JSON, built at most about once a second and shared by every live web
    /// stream (each phone or browser tab used to build and serialize its own).
    /// </summary>
    public string SharedFightJson()
    {
        var now = DateTime.UtcNow;
        lock (_sharedFightLock)
        {
            if (_sharedFight.Json is null || FightSnapshotStale(_sharedFight.At, now))
                _sharedFight = (now, JsonSerializer.Serialize(FightSnapshot(), SnapshotJson));
            return _sharedFight.Json;
        }
    }

    /// <summary>Streams tick once a second each, out of step: a snapshot younger than 0.9 s is still current.</summary>
    internal static bool FightSnapshotStale(DateTime builtAt, DateTime now) => now - builtAt >= TimeSpan.FromMilliseconds(900) || now < builtAt;

    private DateTime _profileAt = DateTime.MinValue;

    /// <summary>The flown ship through the fitting engine (raw HP per layer, repairs, align), refreshed every 15 minutes.</summary>
    public async Task RefreshShipProfileAsync(CancellationToken stop, bool force = false)
    {
        if (_dogma is null || _pilot.Now.Who is not { } who || (!force && DateTime.UtcNow - _profileAt < TimeSpan.FromMinutes(15))) return;
        _profileAt = DateTime.UtcNow;
        try
        {
            var fit = await new FitAnalysisService(_dogma, _sdeService, _me).CurrentShipAsync(who.Name, null, stop);
            var s = fit.Stats;
            var profile = new FightState.ShipProfile(fit.Name, s.Tank.Layer("shield").Hp, s.Tank.Layer("armor").Hp, s.Tank.Layer("hull").Hp,
                s.Tank.ArmorRepHpPerSecond ?? 0, s.Tank.ShieldBoostHpPerSecond ?? 0, s.Navigation.Align(),
                s.Capacitor.Capacity, s.Capacitor.RechargeSeconds, s.Capacitor.UsagePerSecond, s.Damage.ByTypeDps.Shares());
            lock (_fight) _fight.Ship = profile;
            _logger.LogInformation("Fight profile: {Ship} {Shield}/{Armor}/{Hull} HP, reps {Rep}/s, align {Align}s", profile.Ship, profile.Shield, profile.Armor, profile.Hull, profile.ArmorRepPerSecond + profile.ShieldRepPerSecond, profile.AlignSeconds);
        }
        catch (Exception ex) when (ex is Esi.EsiApiException or HttpRequestException or ArgumentException or InvalidOperationException or KeyNotFoundException or System.Text.Json.JsonException or Auth.SsoException
                                   or TaskCanceledException or IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Fight profile not refreshed");
        }
    }
}
