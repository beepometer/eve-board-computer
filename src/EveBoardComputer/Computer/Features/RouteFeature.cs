using System.Threading.Channels;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;

namespace EveBoardComputer.Computer;

/// <summary>What to do with the remembered route from eve_set_destination.</summary>
/// <param name="DestinationSystemId">The destination's solar system (a station's or structure's system).</param>
/// <param name="Systems">The planned systems, origin first, when the caller has them; else the engine plans over the stargate map.</param>
/// <param name="Clear">Forget the route.</param>
public sealed record RouteRequest(long DestinationSystemId, bool AddWaypoint = false, bool First = false, List<long>? Systems = null, bool Clear = false);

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
    public const string Limit = "Live warnings cover routes set with eve_set_destination while your jumps follow the route. ESI does not expose the in-game autopilot route. The safer or shorter preference is inferred from your jumps.";

    private readonly SettingsStore _settings;
    private readonly AlertBus _alerts;
    private readonly IPilotContext _pilot;
    private readonly KillfeedFeature _killfeed;
    private readonly HazardPriorFeature? _hazardFeature;
    private readonly HazardPriorStore? _hazard;
    private readonly TimeProvider _time;
    private readonly ChannelReader<PilotTracker.Movement> _moves;
    private readonly object _routeGate = new();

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

    /// <summary>Remember (or forget) the route; returns what is known now.</summary>
    public object Apply(RouteRequest request)
    {
        lock (_routeGate)
        {
            FollowMoves(Now, _settings.Current.Enabled);
            return ApplyRoute(request);
        }
    }

    private object ApplyRoute(RouteRequest request)
    {
        if (request.Clear) Watch.Clear();
        else if (request.DestinationSystemId != 0)
        {
            var fix = _pilot.Now;
            if (fix.Sde is { } sde && !sde.Systems.ContainsKey(request.DestinationSystemId))
                throw new ArgumentException($"Unknown solar system {request.DestinationSystemId}.");
            var path = request.Systems;
            if (path is { Count: > 1 } && (path.Skip(1).SkipLast(1).Contains(Galaxy.Zarzakh)
                || (path[0] == Galaxy.Zarzakh && fix.ZarzakhLock is { } gate && path[1] != gate.ExitSystem)))
                path = null;
            Watch.Set(fix.SystemId, request.DestinationSystemId, request.AddWaypoint, request.First, path, Plan, Now);
            _hazardFeature?.Want(Watch.Ahead(10).Select(l => l.System));
        }
        return Status();
    }

    /// <summary>The remembered route for the tools.</summary>
    public object Status()
    {
        var now = Now;
        var sde = _pilot.Now.Sde;
        string Sys(long id) => sde?.Systems.GetValueOrDefault(id)?.Name ?? id.ToString();
        if (Watch.Current is not { } s)
            return new { route = (object?)null, note = Limit };
        return new
        {
            route = new
            {
                destination = Sys(s.Destinations[^1]),
                waypoints = s.Destinations.Count > 1 ? s.Destinations.SkipLast(1).Select(Sys).ToList() : null,
                jumps_left = s.Systems.Count == 0 ? (int?)null : s.JumpsLeft,
                following = s.Following,
                planned = s.Source,
                preference = s.Secure ? "safer" : "shorter",
                set_at = s.SetAt,
                ahead = Watch.Ahead(5).Select(l => new { jumps = l.Jumps, system = Sys(l.System), usually = _hazard?.Get(l.System)?.Usually(now) }).ToList()
            },
            note = Limit
        };
    }

    internal string? PhoneNextGate()
    {
        var fix = _pilot.Now;
        var config = _settings.Current;
        return config.Enabled && config.Killfeed && Watch.Current is { Following: true, JumpsLeft: > 0 } route && route.Here == fix.SystemId
            ? fix.Sde?.Systems.GetValueOrDefault(route.Systems[route.Index + 1])?.Name : null;
    }

    internal object? PhoneRoute()
    {
        var fix = _pilot.Now;
        var now = Now;
        var config = _settings.Current;
        if (Watch.Current is not { } route) return null;
        var legs = RouteWatch.Ahead(route, 3);
        var sde = fix.Sde;
        string SystemName(long id) => sde?.Systems.GetValueOrDefault(id)?.Name ?? id.ToString();
        var state = !config.Enabled || !config.Killfeed ? "paused"
            : route.Systems.Count == 0 || fix.SystemId == 0 || sde is null ? "pending"
            : route.Following && route.Here == fix.SystemId ? "watching" : "off_route";
        var reports = state == "watching" && sde is not null ? PhoneGateReports(legs, sde, now) : [];
        return new
        {
            Destination = SystemName(route.Destinations[^1]), State = state,
            JumpsLeft = route.Systems.Count == 0 ? (int?)null : route.JumpsLeft,
            Ahead = legs.Select(l => SystemName(l.System)).ToList(), Reports = reports
        };
    }

    private sealed record GateReport(string System, string Gate, int Jumps, string Side, string Kind,
        DateTime At, int Kills, int Pods, int Pilots, string? Evidence);

    private List<GateReport> PhoneGateReports(List<RouteWatch.Leg> legs, SdeLite sde, DateTime now)
    {
        var camps = _killfeed.Threats.Camps(now);
        var kills = _killfeed.Threats.Recent(now - TimeSpan.FromMinutes(20));
        var reports = new List<GateReport>();
        foreach (var leg in legs)
        {
            var system = sde.Systems.GetValueOrDefault(leg.System)?.Name ?? leg.System.ToString();
            var onRoute = camps.Where(c => c.SystemId == leg.System && c.Probability >= 0.5 && GateSide(sde, leg, c.GateId) is not null)
                .ToDictionary(c => c.GateId);
            foreach (var camp in onRoute.Values)
                reports.Add(new(system, _killfeed.GateName(camp.GateId), leg.Jumps, GateSide(sde, leg, camp.GateId)!,
                    camp.Probability >= 0.7 ? "likely_camp" : "possible_camp", camp.LastKill, camp.Kills, camp.Pods, camp.Pilots, camp.Reasons));
            foreach (var group in kills.Where(k => k.SystemId == leg.System && k.GateId is { } gate
                && !onRoute.ContainsKey(gate) && GateSide(sde, leg, gate) is not null).GroupBy(k => k.GateId!.Value))
            {
                if (group.All(k => k.Pod)) continue;
                reports.Add(new(system, _killfeed.GateName(group.Key), leg.Jumps, GateSide(sde, leg, group.Key)!, "gate_kill",
                    group.Last().Time, group.Count(k => !k.Pod), group.Count(k => k.Pod),
                    group.SelectMany(k => k.Attackers).Select(a => a.CharacterId).OfType<long>().Distinct().Count(), null));
            }
        }
        return reports;
    }

    private static string? GateSide(SdeLite sde, RouteWatch.Leg leg, long gate)
        => !sde.GateDestinations.TryGetValue(gate, out var to) ? null
            : to == leg.Prev ? "arrival" : to == leg.Next ? "exit" : null;

    public async Task RunAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), _time, stop);
            Step();
        }
    }

    /// <summary>One look: follow a jump, then check the gates ahead.</summary>
    internal void Step()
    {
        var config = _settings.Current;
        var fix = _pilot.Now;
        var now = Now;
        lock (_routeGate)
            FollowMoves(now, config.Enabled && fix.Sde is not null);
        if (!config.Enabled || fix.Sde is not { } sde) return;
        if (Watch.Current is not { Following: true } route || !config.Killfeed) return;
        var legs = Watch.Ahead(3);
        if (legs.Count == 0) return;

        var threats = _killfeed.Threats;
        var camps = threats.Camps(now);
        foreach (var camp in camps.Where(c => c.SystemId == fix.SystemId))
            if (DepartureLeg(camp, route, sde) is { } departure && NextGateDelivery(camp, departure, sde, fix) is { } warning)
                WarnCamp(camp, departure, sde, warning);
        var kills = threats.Recent(now - TimeSpan.FromMinutes(20));
        foreach (var leg in legs)
        {
            bool OnPath(long gate) => GateSide(sde, leg, gate) is not null;
            var system = sde.Systems.GetValueOrDefault(leg.System)?.Name ?? leg.System.ToString();
            var ahead = leg.Jumps switch { 1 => "one jump", 2 => "two jumps", _ => "three jumps" };
            // Warned once when first seen ahead, and again just before the jump into it
            var stage = leg.Jumps == 1 ? "next" : "ahead";

            var legCamps = camps.Where(c => c.SystemId == leg.System && c.Probability >= 0.5 && OnPath(c.GateId)).ToList();
            foreach (var camp in legCamps)
                WarnCamp(camp, leg, sde, NextGateDelivery(camp, leg, sde, fix));

            var gateKills = kills.Where(k => k.SystemId == leg.System && !k.Pod && k.GateId is { } g && OnPath(g))
                .GroupBy(k => k.GateId!.Value);
            foreach (var onGate in gateKills)
            {
                if (legCamps.Any(c => c.GateId == onGate.Key)) continue;
                var last = onGate.Last();
                var gate = _killfeed.GateName(last.GateId!.Value);
                var side = GateSide(sde, leg, onGate.Key);
                var minutes = Math.Max(0, (int)Math.Round((now - last.Time).TotalMinutes));
                var p = camps.FirstOrDefault(c => c.GateId == last.GateId)?.Probability;
                _alerts.Raise(1, "intel",
                    $"Gate kill on {gate} in {system}, {ahead} ahead on your route: {last.Victim} {minutes} minutes ago by {last.Attackers.Count} pilots (your {side} gate).",
                    $"Gate kill on {gate} in {system}, {ahead} ahead.",
                    key: $"route-kill:{last.GateId}:{stage}", cooldown: TimeSpan.FromMinutes(15),
                    facts: new AlertFacts("route.gate_kill_ahead", p, leg.System, gate,
                        new { gate_id = last.GateId, jumps = leg.Jumps, side, kills = onGate.Count(), minutes_ago = minutes, route = Watch.Current?.Source }));
            }
        }
    }

    private void FollowMoves(DateTime now, bool enabled)
    {
        while (_moves.TryRead(out var move))
            if (enabled && Watch.Moved(move.To, Plan, move.At ?? now) is not RouteWatch.Change.None)
                _hazardFeature?.Want(Watch.Ahead(10).Select(l => l.System));
        if (enabled && _pilot.Now.ZarzakhLock is { } gate && Watch.RestrictZarzakhDeparture(gate.ExitSystem, Plan))
            _hazardFeature?.Want(Watch.Ahead(10).Select(l => l.System));
    }

    private bool WarnCampOnRoute(ThreatField.Camp camp)
    {
        var config = _settings.Current;
        if (!config.Enabled || !config.Killfeed) return false;
        lock (_routeGate)
        {
            FollowMoves(Now, enabled: true);
            var fix = _pilot.Now;
            if (Watch.Current is not { Following: true } route || route.Here != fix.SystemId || fix.Sde is not { } sde
                || !sde.GateDestinations.TryGetValue(camp.GateId, out var to))
                return false;
            var leg = DepartureLeg(camp, route, sde) ?? Watch.Ahead(3).Find(l => l.System == camp.SystemId && (to == l.Prev || to == l.Next));
            if (leg is null) return false;
            var delivery = NextGateDelivery(camp, leg, sde, fix);
            return (leg.Jumps > 0 || delivery is not null) && WarnCamp(camp, leg, sde, delivery);
        }
    }

    private static RouteWatch.Leg? DepartureLeg(ThreatField.Camp camp, RouteWatch.State route, SdeLite sde)
        => route.JumpsLeft > 0 && camp.SystemId == route.Here && sde.GateDestinations.TryGetValue(camp.GateId, out var to)
            && to == route.Systems[route.Index + 1] ? new(0, 0, route.Here, to) : null;

    private AlertDelivery? NextGateDelivery(ThreatField.Camp camp, RouteWatch.Leg leg, SdeLite sde, PilotFix fix)
    {
        var now = Now;
        var end = camp.LastKill.AddMinutes(5);
        if (camp.Probability < 0.7 || camp.LastKill > now || end <= now || fix.Who is not { } pilot
            || Watch.Current is not { Following: true, JumpsLeft: > 0 } route || route.Here != fix.SystemId)
            return null;

        var next = route.Systems[route.Index + 1];
        var side = GateSide(sde, leg, camp.GateId);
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

    private bool WarnCamp(ThreatField.Camp camp, RouteWatch.Leg leg, SdeLite sde, AlertDelivery? delivery)
    {
        var gate = _killfeed.GateName(camp.GateId);
        var system = sde.Systems.GetValueOrDefault(leg.System)?.Name ?? leg.System.ToString();
        var side = GateSide(sde, leg, camp.GateId);
        var ahead = leg.Jumps switch { 0 => "before the jump", 1 => "one jump ahead", 2 => "two jumps ahead", _ => "three jumps ahead" };
        var stage = leg.Jumps <= 1 ? "next" : "ahead";
        var warning = delivery?.Stage == 2 ? "Smartbombs" : camp.Probability >= 0.7 ? "Camp likely" : "Possible camp";
        return _alerts.Raise(camp.Probability >= 0.7 && leg.Jumps <= 2 ? 2 : 1, "intel",
            $"Camp {(camp.Probability >= 0.7 ? "likely" : "possible")} on {gate} in {system}, {ahead} on your route (your {side} gate): {camp.Reasons}.",
            $"{warning} on {gate} in {system}, {ahead}.",
            key: $"route-camp:{camp.GateId}:{stage}", cooldown: TimeSpan.FromMinutes(20),
            facts: new AlertFacts("route.camp_ahead", camp.Probability, leg.System, gate,
                new { gate_id = camp.GateId, jumps = leg.Jumps, side, kills = camp.Kills, pods = camp.Pods, pilots = camp.Pilots,
                    smartbombs = camp.Smartbombs, route = Watch.Current?.Source }), delivery: delivery) is not null;
    }
}
