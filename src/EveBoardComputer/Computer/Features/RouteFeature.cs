using System.Threading.Channels;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;

namespace EveBoardComputer.Computer;

/// <summary>What to do with the remembered route from eve_set_destination.</summary>
/// <param name="DestinationSystemId">The destination's solar system (a station's or structure's system).</param>
/// <param name="Systems">The planned systems, origin first, when the caller has them; else the engine plans over the stargate map.</param>
/// <param name="Clear">Forget the route.</param>
public sealed record RouteRequest(long DestinationSystemId, bool AddWaypoint = false, bool First = false, List<long>? Systems = null, bool Clear = false, string? DestinationName = null);

/// <summary>
/// Route checks on autopilot (flight assistant phase B): while the pilot's jumps follow the route
/// set through our tools (<see cref="RouteWatch"/>), the next three systems are checked against the
/// threat field every two seconds: a probable camp on the gate the pilot will arrive at or leave by
/// ("Camp likely on the Kedama gate in Okkamon, two jumps ahead"), or a recent kill on one of those
/// gates. ESI does not expose the in-game autopilot route: a route set in the client itself is not
/// known here. The systems ahead are also what the hazard prior looks up next.
/// </summary>
public sealed class RouteFeature : IBoardFeature
{
    public const string Limit = "Live warnings cover destinations set by the board computer while your jumps follow the route. ESI does not expose the in-game autopilot route. The safer or shorter preference is inferred from your jumps.";

    private readonly SettingsStore _settings;
    private readonly AlertBus _alerts;
    private readonly PilotTracker _pilot;
    private readonly KillfeedFeature _killfeed;
    private readonly HazardPriorFeature? _hazardFeature;
    private readonly HazardPriorStore? _hazard;
    private readonly TimeProvider _time;
    private readonly ChannelReader<PilotTracker.Movement> _moves;
    private readonly object _routeGate = new();
    private string? _destination;
    private string? _failure;
    private string? _ended;

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public RouteFeature(SettingsStore settings, AlertBus alerts, PilotTracker pilot, KillfeedFeature killfeed,
        HazardPriorFeature? hazardFeature = null, HazardPriorStore? hazard = null, TimeProvider? time = null)
    {
        _settings = settings;
        _alerts = alerts;
        _pilot = pilot;
        _moves = pilot.ObserveMoves().Reader;
        _killfeed = killfeed;
        _hazardFeature = hazardFeature;
        _hazard = hazard;
        _time = time ?? TimeProvider.System;
        killfeed.WarnRouteCamp = WarnCampOnRoute;
        pilot.CharacterChanged += Reset;
    }

    public string Name => "route";

    public RouteWatch Watch { get; } = new();

    private List<long>? Plan(long from, long to, bool secure)
    {
        var fix = _pilot.Now;
        return fix.Sde is { } sde
            ? Galaxy.Route(sde, from, to, secure, from == fix.SystemId ? fix.ZarzakhLock?.ExitSystem : null)
            : null;
    }

    internal sealed record WatchedRoute(string Destination, string State, int? JumpsLeft, List<string> Ahead,
        List<GateReport> Reports, string? Issue);

    private void Reset()
    {
        lock (_routeGate)
        {
            Watch.Clear();
            _destination = _failure = _ended = null;
        }
    }

    /// <summary>Remember (or forget) the route after the waypoint request succeeds.</summary>
    public object Apply(RouteRequest request)
    {
        lock (_routeGate)
        {
            var now = Now;
            var fix = _pilot.Now;
            FollowMoves(now, fix);
            if (request.Clear) Reset();
            else if (request.DestinationSystemId != 0 || request.DestinationName is not null)
            {
                var name = request.DestinationName ?? SystemName(fix, request.DestinationSystemId);
                var path = request.Systems;
                if (path is { Count: > 1 } && (path.Skip(1).SkipLast(1).Contains(Galaxy.Zarzakh)
                    || (path[0] == Galaxy.Zarzakh && fix.ZarzakhLock is { } gate && path[1] != gate.ExitSystem)))
                    path = null;
                var issue = request.DestinationSystemId == 0 || fix.Sde is { } sde && !sde.Systems.ContainsKey(request.DestinationSystemId)
                    ? "Destination system unknown" : null;
                var previous = Watch.Current;
                if (issue is null && Watch.Set(fix.SystemId, request.DestinationSystemId, request.AddWaypoint,
                    request.First, path, Plan, now) is null)
                    issue = "No stargate route";

                if (issue is not null)
                {
                    Watch.Clear();
                    _destination = name;
                }
                else if (!request.AddWaypoint || !request.First || previous is null)
                    _destination = name;
                _failure = issue;
                _ended = null;
                _hazardFeature?.Want(Watch.Ahead(10).Select(l => l.System));
            }
            return Status();
        }
    }

    private static string SystemName(PilotFix fix, long id) => fix.Sde?.Systems.GetValueOrDefault(id)?.Name ?? id.ToString();

    private string State(PilotFix fix, RouteWatch.State? route)
    {
        var config = _settings.Current;
        if (_failure is not null) return "unavailable";
        if (route is null) return _ended ?? "idle";
        if (!config.Enabled || !config.Killfeed) return "paused";
        if (route.Systems.Count == 0 || fix.SystemId == 0 || fix.Sde is null) return "pending";
        if (!route.Following || route.Here != fix.SystemId) return "off_route";
        return route.JumpsLeft == 0 ? "arrived" : "watching";
    }

    /// <summary>The remembered route for the tools.</summary>
    public object Status()
    {
        lock (_routeGate)
        {
            var now = Now;
            var fix = _pilot.Now;
            string Sys(long id) => SystemName(fix, id);
            var s = Watch.Current;
            var state = State(fix, s);
            return new
            {
                watching = state == "watching",
                state,
                destination = _destination,
                issue = _failure,
                route = s is null ? null : new
                {
                    destination = _destination ?? Sys(s.Destinations[^1]),
                    waypoints = s.Destinations.Count > 1 ? s.Destinations.SkipLast(1).Select(Sys).ToList() : null,
                    jumps_left = s.Following && s.Here == fix.SystemId && s.Systems.Count > 0 ? (int?)s.JumpsLeft : null,
                    following = s.Following,
                    planned = s.Source,
                    preference = s.Secure ? "safer" : "shorter",
                    set_at = s.SetAt,
                    ahead = Watch.Ahead(5).Select(l => new { jumps = l.Jumps, system = Sys(l.System), usually = _hazard?.Get(l.System)?.Usually(now) }).ToList()
                },
                note = Limit
            };
        }
    }

    internal string? PhoneNextGate(PilotFix fix)
    {
        lock (_routeGate)
        {
            var route = Watch.Current;
            return State(fix, route) == "watching" ? SystemName(fix, route!.Systems[route.Index + 1]) : null;
        }
    }

    internal WatchedRoute? View(PilotFix fix)
    {
        lock (_routeGate)
        {
            var route = Watch.Current;
            var state = State(fix, route);
            if (route is null)
                return state == "idle" || _destination is null ? null : new(_destination, state, null, [], [], _failure);
            var sde = fix.Sde;
            var watching = state == "watching" && sde is not null;
            return new(_destination ?? SystemName(fix, route.Destinations[^1]), state,
                watching ? route.JumpsLeft : null,
                watching ? RouteWatch.Ahead(route, 3).Select(l => SystemName(fix, l.System)).ToList() : [],
                watching ? _killfeed.GateReports(RouteWatch.TravelLegs(route.Systems, route.Index, 3), sde!, Now) : [], null);
        }
    }

    public async Task RunAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), _time, stop);
            Step();
        }
    }

    /// <summary>One look: follow a jump, then check the gates ahead.</summary>
    internal void Step() => _pilot.ForCharacter(null, fix =>
    {
        lock (_routeGate)
            CheckGates(fix);
        return true;
    });

    private void CheckGates(PilotFix fix)
    {
        var now = Now;
        FollowMoves(now, fix);
        if (Watch.Current is not { } route || State(fix, route) != "watching" || fix.Sde is not { } sde) return;
        var threats = _killfeed.Threats;
        var camps = threats.Camps(now);
        var kills = threats.Recent(now - TimeSpan.FromMinutes(20));
        foreach (var leg in RouteWatch.TravelLegs(route.Systems, route.Index, 3))
        {
            bool OnPath(long gate) => leg.Side(sde, gate) is not null;
            var system = sde.Systems.GetValueOrDefault(leg.System)?.Name ?? leg.System.ToString();
            var ahead = leg.Jumps switch { 1 => "one jump", 2 => "two jumps", _ => "three jumps" };
            // Warned once when first seen ahead, and again just before the jump into it
            var stage = leg.Jumps == 1 ? "next" : "ahead";

            var legCamps = camps.Where(c => c.SystemId == leg.System && c.Probability >= 0.5 && OnPath(c.GateId)).ToList();
            foreach (var camp in legCamps)
                WarnCamp(camp, leg, sde, fix, route);

            if (leg.Jumps == 0) continue;
            var gateKills = kills.Where(k => k.SystemId == leg.System && !k.Pod && k.GateId is { } g && OnPath(g))
                .GroupBy(k => k.GateId!.Value);
            foreach (var onGate in gateKills)
            {
                if (legCamps.Any(c => c.GateId == onGate.Key)) continue;
                var last = onGate.Last();
                var gate = _killfeed.GateName(last.GateId!.Value);
                var side = leg.Side(sde, onGate.Key);
                var minutes = Math.Max(0, (int)Math.Round((now - last.Time).TotalMinutes));
                var p = camps.FirstOrDefault(c => c.GateId == last.GateId)?.Probability;
                _alerts.Raise(1, "intel",
                    $"Gate kill on {gate} in {system}, {ahead} ahead on your route: {last.Victim} {minutes} minutes ago by {last.Attackers.Count} pilots (your {side} gate).",
                    $"Gate kill on {gate} in {system}, {ahead} ahead.",
                    key: $"route-kill:{last.GateId}:{stage}", cooldown: TimeSpan.FromMinutes(15),
                    facts: new AlertFacts("route.gate_kill_ahead", p, leg.System, gate,
                        new { gate_id = last.GateId, jumps = leg.Jumps, side, kills = onGate.Count(), minutes_ago = minutes, last_kill = last.Time, route = Watch.Current?.Source }, fix.Who?.CharacterId));
            }
        }
    }

    private void FollowMoves(DateTime now, PilotFix fix)
    {
        if (Watch.Current is { } old && now - old.LastMove > RouteWatch.Idle) Reset();
        while (_moves.TryRead(out var move))
        {
            if (move.CharacterId != fix.Who?.CharacterId || fix.Sde is null) continue;
            var change = Watch.Moved(move.To, Plan, move.At ?? now);
            if (change == RouteWatch.Change.Unreachable) _failure = "No stargate route";
            if (change == RouteWatch.Change.Left) _ended = "off_route";
            if (change == RouteWatch.Change.Arrived) _ended = "arrived";
            if (change is not RouteWatch.Change.None) _hazardFeature?.Want(Watch.Ahead(10).Select(l => l.System));
        }
        if (fix.ZarzakhLock is { } gate && Watch.RestrictZarzakhDeparture(gate.ExitSystem, Plan))
            _hazardFeature?.Want(Watch.Ahead(10).Select(l => l.System));
    }

    private bool WarnCampOnRoute(ThreatField.Camp camp, long? characterId) => _pilot.ForCharacter(null, fix =>
    {
        if (fix.Who?.CharacterId != characterId) return false;
        lock (_routeGate)
        {
            FollowMoves(Now, fix);
            if (Watch.Current is not { } route || State(fix, route) != "watching" || fix.Sde is not { } sde)
                return false;
            var leg = RouteWatch.TravelLegs(route.Systems, route.Index, 3)
                .FirstOrDefault(l => l.System == camp.SystemId && l.Side(sde, camp.GateId) is not null);
            return leg is not null && WarnCamp(camp, leg, sde, fix, route);
        }
    });

    private AlertDelivery? NextGateDelivery(ThreatField.Camp camp, RouteWatch.Leg leg, SdeLite sde, PilotFix fix, RouteWatch.State route)
    {
        var now = Now;
        var end = camp.LastKill.AddMinutes(5);
        if (camp.Probability < 0.7 || camp.LastKill > now || end <= now || fix.Who is not { } pilot)
            return null;

        var next = route.Systems[route.Index + 1];
        var side = leg.Side(sde, camp.GateId);
        if (!(leg.Jumps == 0 && leg.System == fix.SystemId && leg.Next == next && side == "exit"
            || leg.Jumps == 1 && leg.System == next && leg.Prev == fix.SystemId && side == "arrival"))
            return null;

        var smartbombs = camp.Smartbombs && _killfeed.Threats.Recent(now.AddMinutes(-5)).Any(k =>
            k.GateId == camp.GateId && k.Time <= now && k.Attackers.Any(a => a.Smartbomb));
        var place = $"{_killfeed.GateName(camp.GateId)} · {sde.Systems.GetValueOrDefault(leg.System)?.Name ?? leg.System.ToString()}";
        var expires = now.AddSeconds(30);
        return new($"gate:{pilot.CharacterId}:{camp.GateId}", smartbombs ? 2 : 1,
            smartbombs ? "Smartbombs at gate" : "Likely gate camp", pilot.CharacterId, pilot.Name, place,
            camp.LastKill, end < expires ? end : expires, end, AwayAlerts.Gate, FromSystem: fix.SystemId, NextSystem: next);
    }

    private bool WarnCamp(ThreatField.Camp camp, RouteWatch.Leg leg, SdeLite sde, PilotFix fix, RouteWatch.State route)
    {
        var delivery = NextGateDelivery(camp, leg, sde, fix, route);
        if (leg.Jumps == 0 && delivery is null) return false;
        var gate = _killfeed.GateName(camp.GateId);
        var system = sde.Systems.GetValueOrDefault(leg.System)?.Name ?? leg.System.ToString();
        var side = leg.Side(sde, camp.GateId);
        var ahead = leg.Jumps switch { 0 => "before the jump", 1 => "one jump ahead", 2 => "two jumps ahead", _ => "three jumps ahead" };
        var stage = leg.Jumps <= 1 ? "next" : "ahead";
        var warning = delivery?.Stage == 2 ? "Smartbombs" : camp.Probability >= 0.7 ? "Camp likely" : "Possible camp";
        return _alerts.Raise(camp.Probability >= 0.7 && leg.Jumps <= 2 ? 2 : 1, "intel",
            $"Camp {(camp.Probability >= 0.7 ? "likely" : "possible")} on {gate} in {system}, {ahead} on your route (your {side} gate): {camp.Reasons}.",
            $"{warning} on {gate} in {system}, {ahead}.",
            key: $"route-camp:{camp.GateId}:{stage}", cooldown: TimeSpan.FromMinutes(20),
            facts: new AlertFacts("route.camp_ahead", camp.Probability, leg.System, gate,
                new { gate_id = camp.GateId, jumps = leg.Jumps, side, kills = camp.Kills, pods = camp.Pods, pilots = camp.Pilots,
                    last_kill = camp.LastKill, smartbombs = camp.Smartbombs, route = route.Source }, fix.Who?.CharacterId), delivery: delivery) is not null;
    }
}
