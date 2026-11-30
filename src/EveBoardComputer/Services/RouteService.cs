using System.Text.Json;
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
    internal sealed record Option(List<long> Path, List<Stop> Stops, List<GateReport> Reports, bool Complete)
    {
        internal GateReport? Worst => Reports.FirstOrDefault();
    }

    internal sealed record Preview(long? CharacterId, Destination Target, Option Shortest, Option? Detour,
        int? DetourExtraJumps = null);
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
        (TradeHub Origin, TradeHub Destination)? haul = null)
    {
        var from = haul is { } pickup ? sde.StationSystem.GetValueOrDefault(pickup.Origin.StationId)
            : string.IsNullOrWhiteSpace(origin) ? fix.SystemId : sde.TryResolveSystem(origin) ?? 0;
        if (!sde.Systems.ContainsKey(from))
            throw new ToolUserException(haul is null ? "Unknown origin." : "Origin station unavailable.");
        var target = haul is { } dropoff
            ? new Destination(dropoff.Destination.StationId, sde.StationSystem.GetValueOrDefault(dropoff.Destination.StationId),
                dropoff.Destination.Name)
            : await ResolveAsync(destination, sde, search, nameRequired: true, ct);
        if (target.SystemId is not { } targetSystem || !sde.Systems.ContainsKey(targetSystem))
            throw new ToolUserException("Destination station unavailable.");
        var exit = from == fix.SystemId ? fix.ZarzakhLock?.ExitSystem : null;
        var path = Galaxy.Route(sde, from, targetSystem, zarzakhExitSystem: exit)
            ?? throw new ToolUserException("No stargate route.");
        if (path.Count == 1) return new(fix.Who?.CharacterId, target,
            new(path, [new(sde.Systems[from].Name, sde.Systems[from].Security, true)], [], true), null);

        var untimed = new HashSet<(long System, long Gate)>();
        var checks = new Dictionary<long, (bool Complete, DateTime? Observed)>();
        var field = new ThreatField();
        var knownGates = new Dictionary<(long System, long Other), int>();
        var requestsLeft = 20;
        var detailsLeft = 18;
        var throttled = false;

        await ObserveAsync(path);
        var shortest = Build(path);
        Option? detour = null;
        int? detourExtraJumps = null;
        if (Detour(sde, path, knownGates, exit) is { } alternative)
        {
            detourExtraJumps = alternative.Count - path.Count;
            await ObserveAsync(alternative);
            shortest = Build(path);
            var candidate = Build(alternative);
            // Unknown gates cannot establish a better route. Keep the comparison labeled by coverage.
            if (candidate.Complete && Risk(candidate) < Risk(shortest))
                detour = candidate;
        }
        return new(fix.Who?.CharacterId, target, shortest, detour, detourExtraJumps);

        static int Risk(Option option) => option.Worst is { } report
            ? Rank(report.Kind) : 0;

        async Task ObserveAsync(List<long> systems)
        {
            var newSystems = systems.Distinct().Where(id => !checks.ContainsKey(id)).ToList();
            foreach (var system in newSystems)
            {
                checks[system] = (false, null);
                if (requestsLeft-- <= 0 || throttled) continue;
                try
                {
                    var page = await zkill.RecentKillsAsync(system, 3600, ct);
                    var complete = !page.IsPartial;
                    foreach (var kill in page.Kills.Where(k => k.Zkb?.Npc != true).DistinctBy(k => k.KillmailId)
                        .OrderByDescending(k => k.Zkb?.LocationId is { } gate && sde.GateDestinations.ContainsKey(gate)))
                    {
                        if (kill.Zkb?.LocationId is not > 0)
                        {
                            complete = false;
                            continue;
                        }
                        var gateId = sde.GateDestinations.ContainsKey(kill.Zkb.LocationId.Value) ? kill.Zkb.LocationId : null;
                        var at = kill.KillmailTime;
                        var attackers = kill.Attackers.Select(a => GateReport.Attacker(sde, a.CharacterId, a.CorporationId,
                            a.AllianceId, a.ShipTypeId, a.WeaponTypeId)).ToList();
                        long? victimGroup = null;
                        if (gateId is not null && (at == default || attackers.Count == 0)
                            && kill.Zkb.Hash is { Length: 40 } hash && detailsLeft-- > 0)
                        {
                            try
                            {
                                if (await gameplay.GetKillmailAsync(kill.KillmailId, hash, ct) is { } mail
                                    && mail.SolarSystemId == system)
                                {
                                    at = mail.KillmailTime;
                                    victimGroup = GateReport.Type(sde, mail.Victim?.ShipTypeId)?.GroupId;
                                    attackers = (mail.Attackers ?? []).Select(a => GateReport.Attacker(sde, a.CharacterId, a.CorporationId,
                                        a.AllianceId, a.ShipTypeId, a.WeaponTypeId)).ToList();
                                }
                            }
                            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or EsiApiException
                                or JsonException or OperationCanceledException) { }
                        }
                        if (at == default || at > page.Observed)
                        {
                            if (gateId is { } unknownGate)
                            {
                                untimed.Add((system, unknownGate));
                            }
                            continue;
                        }
                        field.Add(new(at, system, gateId, victimGroup ?? 0, "ship",
                            victimGroup == ThreatField.CapsuleGroup, attackers, page.Observed));
                    }
                    checks[system] = (complete, page.Observed);
                }
                catch (ZkillBusyException) { throttled = true; }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException) { }
            }
        }

        Option Build(List<long> systems)
        {
            var camps = field.Camps(DateTime.UtcNow, 60);
            foreach (var camp in camps)
                if (sde.GateDestinations.TryGetValue(camp.GateId, out var other))
                    knownGates[(camp.SystemId, other)] = Math.Max(knownGates.GetValueOrDefault((camp.SystemId, other)),
                        camp.Probability >= 0.7 ? 3 : camp.Probability >= 0.5 ? 2 : 1);

            var reports = new List<GateReport>();
            var stops = new List<Stop>();
            foreach (var leg in RouteWatch.TravelLegs(systems, 0, systems.Count - 1))
            {
                var check = checks[leg.System];
                var undated = untimed.Where(g => g.System == leg.System && leg.Side(sde, g.Gate) is not null).ToList();
                var complete = check.Complete && undated.Count == 0;
                var system = sde.Systems[leg.System];
                stops.Add(new(system.Name, system.Security, complete));
                var onLeg = camps.Where(c => c.SystemId == leg.System && leg.Side(sde, c.GateId) is not null).ToList();
                foreach (var camp in onLeg)
                    reports.Add(GateReport.FromCamp(camp, leg, sde, complete ? "Last hour" : "Partial",
                        complete ? check.Observed : null));
                foreach (var entry in undated.Where(g => onLeg.All(c => c.GateId != g.Gate)))
                    reports.Add(new(system.Name, sde.GateName(entry.Gate)!, leg.Jumps,
                        leg.Side(sde, entry.Gate)!, "gate_kill", null, check.Observed, "zKill", "Partial", "Killmail"));
            }
            return new(systems, stops, reports.OrderByDescending(r => Rank(r.Kind)).ThenBy(r => r.Jumps)
                .ThenByDescending(r => r.At).ToList(), stops.All(stop => stop.Checked));
        }
    }

    private static int Rank(string kind) => kind == "likely_camp" ? 3 : kind == "possible_camp" ? 2 : 1;

    internal static List<long>? Detour(SdeLite sde, IReadOnlyList<long> shortest,
        IReadOnlyDictionary<(long System, long Other), int> gates, long? zarzakhExit)
    {
        var edges = shortest.Zip(shortest.Skip(1)).ToList();
        var worst = edges.Select(edge => Math.Max(gates.GetValueOrDefault(edge), gates.GetValueOrDefault((edge.Second, edge.First))))
            .DefaultIfEmpty().Max();
        if (worst == 0) return null;
        var avoid = gates.Where(g => g.Value >= worst)
            .SelectMany(g => new[] { g.Key, (g.Key.Other, g.Key.System) }).ToHashSet();
        return Galaxy.Route(sde, shortest[0], shortest[^1], zarzakhExitSystem: zarzakhExit, avoidJumps: avoid);
    }

    internal static async Task<object> WatchAsync(IBoardComputerView computer, long characterId, Destination target,
        List<long> path, CancellationToken ct)
        => await computer.RouteAsync(new RouteRequest(target.SystemId!.Value, Systems: path,
            DestinationName: target.Name, WatchOnly: true), ct, characterId);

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
