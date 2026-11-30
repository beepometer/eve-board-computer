using System.Text.Json.Serialization;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using EveBoardComputer.Sde;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Services;

internal static class RouteService
{
    internal sealed record Destination(long Id, long? SystemId, string Name);
    internal sealed record Stop(string Name, double Security, bool Checked);
    internal sealed record Preview(long CharacterId, string Pilot, Destination Target, List<long> Path,
        List<Stop> Stops, List<GateReport> Reports, bool Complete, int? DetourExtraJumps = null)
    {
        public GateReport? WorstObservedGate => Reports.FirstOrDefault(r => r.At.HasValue);
    }
    internal sealed record WatchFailure(
        [property: JsonPropertyName("watching")] bool Watching,
        [property: JsonPropertyName("outcome")] string Outcome,
        [property: JsonPropertyName("note")] string Note);

    internal static async Task<Destination> ResolveAsync(string input, SdeLite? sde, SearchService search,
        bool nameRequired, CancellationToken ct)
    {
        var text = input.Trim();
        if (sde is not null && sde.SystemByName.TryGetValue(text, out var system))
            return new Destination(system, system, sde.Systems[system].Name);

        var hit = (await ActionTools.ResolveAsync(search, sde, [text], ct, placesFirst: true)).Values
            .FirstOrDefault(v => v.Category is "solar_system" or "station" or "id");
        if (hit.Id <= 0) throw new ToolUserException("Unknown destination.");
        if (sde is not null && sde.Systems.TryGetValue(hit.Id, out var row))
            return new Destination(hit.Id, hit.Id, row.Name);
        if (sde is not null && sde.StationSystem.TryGetValue(hit.Id, out var stationSystem))
        {
            var name = text;
            if (nameRequired && hit.Category == "id")
                name = (await search.TryGetNamesAsync([hit.Id], ct)).GetValueOrDefault(hit.Id, text);
            if (nameRequired && long.TryParse(name, out _))
                throw new ToolUserException("Station name unavailable.");
            return new Destination(hit.Id, stationSystem, name);
        }
        if (nameRequired) throw new ToolUserException("Enter a system or NPC station.");
        return new Destination(hit.Id, null, text);
    }

    internal static async Task<Preview> CheckAsync(PilotFix fix, string origin, string destination, SdeLite sde,
        SearchService search, ZkillClient zkill, GameplayService gameplay, CancellationToken ct,
        TradeHub? haulOrigin = null, TradeHub? haulDestination = null)
    {
        var pilot = fix.Who ?? throw new ToolUserException("Select a pilot.");
        var from = haulOrigin is not null ? sde.StationSystem.GetValueOrDefault(haulOrigin.StationId)
            : string.IsNullOrWhiteSpace(origin) ? fix.SystemId : sde.ResolveSystem(origin);
        if (from == 0) throw new ToolUserException(haulOrigin is null ? "Enter an origin." : "Origin station unavailable.");
        var target = haulDestination is null ? await ResolveAsync(destination, sde, search, nameRequired: true, ct)
            : new Destination(haulDestination.StationId, sde.StationSystem.GetValueOrDefault(haulDestination.StationId), haulDestination.Name);
        var exit = from == fix.SystemId ? fix.ZarzakhLock?.ExitSystem : null;
        var path = Galaxy.Route(sde, from, target.SystemId!.Value, zarzakhExitSystem: exit)
            ?? throw new ToolUserException("No stargate route.");
        var coverage = await StrategyTools.CheckRouteKillsAsync(zkill, path, _ => true, 1, ct);
        var checks = coverage.ToDictionary(row => row.Key, row =>
            row.Value.Coverage == "complete" && row.Value.PlayerKills.All(k => k.Zkb?.LocationId is > 0));
        var now = DateTime.UtcNow;
        var reports = new List<GateReport>();
        var loadBudget = 12;
        foreach (var leg in RouteWatch.TravelLegs(path, 0, path.Count - 1))
        {
            var groups = coverage[leg.System].PlayerKills
                .Where(k => k.Zkb?.LocationId is { } gate && leg.Side(sde, gate) is not null)
                .GroupBy(k => k.Zkb!.LocationId!.Value);
            foreach (var gate in groups)
            {
                DateTime? newest = null;
                var recent = 0;
                var missing = false;
                foreach (var kill in gate.DistinctBy(k => k.KillmailId).Take(2))
                {
                    var at = kill.KillmailTime;
                    if (at == default && kill.Zkb?.Hash is { Length: 40 } hash && loadBudget > 0)
                    {
                        loadBudget--;
                        try
                        {
                            if (await gameplay.GetKillmailAsync(kill.KillmailId, hash, ct) is { } mail
                                && mail.SolarSystemId == leg.System)
                                at = mail.KillmailTime;
                        }
                        catch (Exception ex) when (!ct.IsCancellationRequested && ex is EsiApiException or ArgumentException or System.Text.Json.JsonException) { }
                    }
                    if (at == default) missing = true;
                    else if (at >= now.AddHours(-1) && at <= now)
                    {
                        recent++;
                        if (newest is null || at > newest) newest = at;
                    }
                }
                if (missing) checks[leg.System] = false;
                if (newest is not null || missing)
                    reports.Add(new GateReport(sde.Systems[leg.System].Name, sde.GateName(gate.Key)!, leg.Jumps,
                        leg.Side(sde, gate.Key)!, recent > 1 ? "repeated_kills" : "gate_kill", newest));
            }
        }
        var ordered = reports.OrderByDescending(r => r.Kind == "repeated_kills").ThenBy(r => r.Jumps)
            .ThenByDescending(r => r.At).ToList();
        var worst = haulOrigin is not null ? ordered.FirstOrDefault(r => r.At.HasValue) : null;
        return new Preview(pilot.CharacterId, pilot.Name, target, path,
            path.Select(id => new Stop(sde.Systems[id].Name, sde.Systems[id].Security, checks[id])).ToList(),
            ordered, checks.Values.All(complete => complete),
            worst is null ? null : DetourJumps(sde, path, worst, exit));
    }

    internal static int? DetourJumps(SdeLite sde, List<long> path, GateReport gate, long? exit = null)
    {
        // An arrival report concerns the same jump as the exit from the preceding system.
        var index = gate.Side == "arrival" ? gate.Jumps - 1 : gate.Jumps;
        var detour = Galaxy.Route(sde, path[0], path[^1], zarzakhExitSystem: exit,
            avoidGate: (path[index], path[index + 1]));
        return detour is null ? null : detour.Count - path.Count;
    }

    /// <summary>Write the bound pilot's waypoint, then arm the same route in the live engine.</summary>
    internal static async Task<object> SetAndWatchAsync(CharacterDataService me, IBoardComputerView? computer, long characterId,
        Destination target, CancellationToken ct, bool addWaypoint = false, bool first = false, List<long>? path = null)
    {
        await me.SetWaypointAsync(characterId, target.Id, addWaypoint, first, ct);
        if (computer is null) return new WatchFailure(false, "unavailable", "Watch unavailable");
        try
        {
            // Once ESI accepts the waypoint, finish arming even if the caller closes the page.
            return await computer.RouteAsync(new RouteRequest(target.SystemId ?? 0, addWaypoint, first, path,
                DestinationName: target.Name), CancellationToken.None, characterId);
        }
        catch (EngineOutcomeUncertainException ex)
        {
            return new WatchFailure(false, "uncertain", ex.Message);
        }
        catch (EngineCharacterMismatchException)
        {
            return new WatchFailure(false, "unavailable", "Followed pilot changed");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or TimeoutException or IOException)
        {
            return new WatchFailure(false, "unavailable", "Watch unavailable");
        }
    }
}
