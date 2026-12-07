using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using EveBoardComputer.Sde;
using ZkillAttacker = EveBoardComputer.Models.ZkillAttacker;
using Station = EveBoardComputer.Models.Station;
using UniverseName = EveBoardComputer.Models.UniverseName;

namespace EveBoardComputer.Services;

internal static class RouteService
{
    internal sealed record Destination(long Id, long? SystemId, string Name, bool Via = false);
    internal sealed record Diversion(List<long> Path, List<Destination> Waypoints, int ExtraJumps,
        Galaxy.SecurityCounts PreviousSecurity, Galaxy.SecurityCounts Security)
    {
        internal bool WithinSecurityLimit => Security.FitsWithin(PreviousSecurity);
    }

    internal static string DetourLength(int extraJumps, bool includeUnit = true)
    {
        if (extraJumps == 0) return "same length";
        var delta = $"{extraJumps:+0;-0}";
        return includeUnit ? $"{delta} {(extraJumps is -1 or 1 ? "jump" : "jumps")}" : delta;
    }

    internal sealed record Stop(string Name, double Security, bool Checked, DateTime? Observed = null, bool Pending = false);
    private sealed record Observation(bool Complete, DateTime? Cutoff, List<ThreatField.Kill> Kills, List<long> Untimed);
    private const int SystemCheckLimit = 20;
    private const int DetourCandidateLimit = 20;
    private static readonly Observation Missing = new(false, null, [], []);
    private static readonly ConditionalWeakTable<SdeLite, Dictionary<(long From, long To, long? Exit, Galaxy.RoutePreference Preference), List<long>?>> Paths = new();
    internal sealed record Option(List<long> Path, List<Stop> Stops, List<GateReport> Reports, bool Complete)
    {
        internal Option? Detour { get; init; }
        internal int? DetourExtraJumps { get; init; }
        internal GateReport? Worst => Reports.FirstOrDefault();
        internal DateTime? OldestCheck => Stops.Min(stop => stop.Observed);
        internal Galaxy.SecurityCounts Security => Stops.Skip(1).Aggregate(new Galaxy.SecurityCounts(),
            (counts, stop) => counts.Enter(stop.Security));
    }

    internal sealed record Preview(long? CharacterId, Destination Target, Option Shortest, Option Safer, bool Checking = false)
    {
        internal Option For(Galaxy.RoutePreference preference) => preference == Galaxy.RoutePreference.Shortest ? Shortest : Safer;
    }

    internal static Galaxy.RoutePreference Preference(ComputerConfig config, long? pilotId)
        => pilotId is { } id && config.ShortestRoutePilots.Contains(id) ? Galaxy.RoutePreference.Shortest : Galaxy.RoutePreference.Safer;
    internal sealed record WatchFailure(
        [property: JsonPropertyName("watching")] bool Watching,
        [property: JsonPropertyName("outcome")] string Outcome,
        [property: JsonPropertyName("note")] string Note);

    internal static async Task<Destination> ResolveAsync(string input, SdeLite? sde, SearchService search,
        bool requireSystem, CancellationToken ct, CharacterDataService? me = null, StoredCharacter? who = null)
    {
        var text = input.Trim();
        if (sde is not null && sde.SystemByName.TryGetValue(text, out var system))
            return new Destination(system, system, sde.Systems[system].Name);

        var hit = (await search.ResolveExactAsync(sde, [text], ct, placesFirst: true)).Values
            .FirstOrDefault(v => v.Category is "solar_system" or "station" or "id");
        if (hit.Id <= 0)
        {
            if (me is null || who is null || text.Length < 3)
                throw new ToolUserException("Unknown destination.");
            (hit, text) = await SearchDestinationAsync(me, who, text, ct);
        }
        if (sde is not null && sde.Systems.TryGetValue(hit.Id, out var row))
            return new Destination(hit.Id, hit.Id, row.Name);
        if (hit.Id >= SearchService.FirstPlayerItemId)
        {
            var structure = await ResolveStructureAsync(hit.Id, null, sde, search, ct, me, who);
            if (requireSystem && structure.SystemId is null)
                throw new ToolUserException("Destination system unknown.");
            return structure;
        }

        var station = FindStation(me?.Universe, hit.Id);
        var stationSystem = station?.SystemId is > 0 ? station.SystemId : sde?.StationSystem.GetValueOrDefault(hit.Id);
        if (stationSystem == 0) stationSystem = null;
        var name = station?.Name ?? (hit.Category == "id" ? null : text);
        var publicName = DisplayName(name) is null && (!requireSystem || sde is null || stationSystem is not null)
            ? await PublicPlaceAsync(search, hit.Id, ct) : null;
        if (hit.Category == "solar_system" || publicName?.Category == "solar_system")
            return new(hit.Id, hit.Id, DestinationLabel(hit.Id, hit.Id, publicName?.Name ?? name, sde));
        if (requireSystem && stationSystem is null) throw new ToolUserException("Enter a system or NPC station.");
        return new(hit.Id, stationSystem, DestinationLabel(hit.Id, stationSystem, publicName?.Name ?? name, sde));
    }

    internal static async Task<Destination> ResolveStructureAsync(long id, long? systemId, SdeLite? sde, SearchService search,
        CancellationToken ct, CharacterDataService? me, StoredCharacter? who)
    {
        string? name = null;
        if (me is not null && who is not null)
        {
            var structure = await CharacterDataService.TryReadAsync(() => me.GetStructureAsync(who, id, ct), ct);
            name = DisplayName(structure?.Name);
            if (structure?.SystemId is > 0)
                systemId = structure.SystemId;
            // A denied structure lookup supplies no system. The pilot's location only helps when docked there.
            if (systemId is null && who.Scopes.Contains(CharacterDataService.LocationScope))
            {
                var location = await CharacterDataService.TryReadAsync(() => me.GetAsync<CharLocation>(who, "location", ct), ct);
                if (location?.StructureId == id && location.SolarSystemId > 0)
                    systemId = location.SolarSystemId;
            }
        }
        if (name is null && systemId is { } system && sde?.Systems.ContainsKey(system) != true
            && await PublicPlaceAsync(search, system, ct) is { Category: "solar_system" } place
            && DisplayName(place.Name) is { } systemName)
            name = $"{systemName} structure";
        return new(id, systemId, DestinationLabel(id, systemId, name, sde));
    }

    private static async Task<UniverseName?> PublicPlaceAsync(SearchService search, long id, CancellationToken ct)
    {
        var names = await CharacterDataService.TryReadAsync(() => search.LookupPublicNamesAsync([id], ct), ct);
        return names?.Entries.GetValueOrDefault(id) is { Category: "station" or "solar_system" } place ? place : null;
    }

    private static Station? FindStation(UniverseService? universe, long id)
    {
        try { return universe?.GetStation(id); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or JsonException
                                   || SdeService.IsInvalidArchive(ex)) { return null; }
    }

    internal static string? DisplayName(string? name)
        => string.IsNullOrWhiteSpace(name) || long.TryParse(name, out _) ? null : name;

    internal static string DestinationLabel(long id, long? systemId, string? name, SdeLite? sde, UniverseService? universe = null)
    {
        if (DisplayName(name) is { } label) return label;
        if (sde?.Systems.ContainsKey(id) == true) systemId = id;
        var system = systemId is { } solarSystem ? DisplayName(sde?.Systems.GetValueOrDefault(solarSystem)?.Name) : null;
        if (id >= SearchService.FirstPlayerItemId)
            return system is null ? "Structure" : $"{system} structure";
        if (systemId == id)
            return system ?? "System";
        if (DisplayName(FindStation(universe, id)?.Name) is { } station)
            return station;
        return system is null ? "Destination" : $"{system} station";
    }

    private static async Task<((long Id, string Category) Hit, string Name)> SearchDestinationAsync(
        CharacterDataService me, StoredCharacter who, string text, CancellationToken ct)
    {
        // ESI can return no search results for station names with a planet nickname in parentheses.
        // Search by the leading planet name, then compare against the full station names.
        var paren = text.IndexOf('(');
        var prefix = paren > 0 ? text[..paren].TrimEnd() : text;
        var found = await me.SearchAsync(who, prefix.Length >= 3 ? prefix : text, ["solar_system", "station"], ct);
        var ids = found.Values.SelectMany(ids => ids).Distinct().ToArray();
        var names = await me.LookupNamesAsync(who, ids, ct);
        var matches = (from category in found
                       from id in category.Value.Distinct()
                       let name = names.Name(id)
                       where name is not null
                       let rank = name.Equals(text, StringComparison.OrdinalIgnoreCase) ? 0
                           : name.StartsWith(text, StringComparison.OrdinalIgnoreCase) ? 1
                           : name.Contains(text, StringComparison.OrdinalIgnoreCase) ? 2 : 3
                       orderby rank, name
                       select (Id: id, Category: category.Key, Name: name, Rank: rank)).ToList();
        if (matches.Count == 0)
            throw new ToolUserException("Unknown destination.");

        var best = matches[0];
        var candidates = matches.TakeWhile(match => match.Rank == best.Rank).ToList();
        if (candidates.Count == 1 && (best.Rank == 0 || best.Rank < 3 && ids.Length == matches.Count))
            return ((best.Id, best.Category), best.Name);

        var suggestions = candidates.Take(5).Select(match => $"{match.Name} ({match.Id})");
        throw new ToolUserException($"Did you mean {string.Join(" or ", suggestions)}?");
    }

    internal static async Task<Preview> CheckAsync(PilotFix fix, string origin, string destination, SdeLite sde,
        SearchService search, ZkillClient zkill, GameplayService gameplay, CancellationToken ct,
        (TradeHub Origin, TradeHub Destination)? haul = null, IProgress<Preview>? progress = null,
        Galaxy.RoutePreference preference = Galaxy.RoutePreference.Safer, CharacterDataService? me = null, ThreatField? field = null)
    {
        var from = haul is { } pickup ? sde.StationSystem.GetValueOrDefault(pickup.Origin.StationId)
            : string.IsNullOrWhiteSpace(origin) ? fix.SystemId : sde.TryResolveSystem(origin) ?? 0;
        if (!sde.Systems.ContainsKey(from))
            throw new ToolUserException(haul is null ? "Unknown origin." : "Origin station unavailable.");
        var target = haul is { } dropoff
            ? new Destination(dropoff.Destination.StationId, sde.StationSystem.GetValueOrDefault(dropoff.Destination.StationId),
                dropoff.Destination.Name)
            : await ResolveAsync(destination, sde, search, requireSystem: true, ct, me, fix.Who);
        if (target.SystemId is not { } targetSystem || !sde.Systems.ContainsKey(targetSystem))
            throw new ToolUserException("Destination system unavailable.");
        var exit = from == fix.SystemId ? fix.ZarzakhLock?.ExitSystem : null;
        var shortestPath = Plan(sde, from, targetSystem, exit, Galaxy.RoutePreference.Shortest)
            ?? throw new ToolUserException("No stargate route.");
        if (shortestPath.Count == 1)
        {
            var here = new Option(shortestPath, [new(sde.Systems[from].Name, sde.Systems[from].Security, true)], [], true);
            return new(fix.Who?.CharacterId, target, here, here);
        }
        var saferPath = Plan(sde, from, targetSystem, exit, Galaxy.RoutePreference.Safer)
            ?? throw new ToolUserException("No stargate route.");
        var preferShortest = preference == Galaxy.RoutePreference.Shortest;
        var preferred = preferShortest ? shortestPath : saferPath;
        var alternate = preferShortest ? saferPath : shortestPath;
        var samePath = preferred.SequenceEqual(alternate);

        var checks = new Dictionary<long, Observation>();
        field ??= new ThreatField();
        var requestsLeft = SystemCheckLimit;
        var detailsLeft = 18;
        Publish();
        // Share evidence lookups and keep both paths represented when they exceed the request budget.
        var systems = preferred.Concat(alternate).Distinct().ToList();
        if (systems.Count > SystemCheckLimit)
            systems = preferred.Select((system, hop) => (system, hop)).Concat(alternate.Select((system, hop) => (system, hop)))
                .OrderBy(stop => stop.hop).Select(stop => stop.system).Distinct().ToList();
        await ObserveAsync(systems);
        var first = await FindDetourAsync(preferred);
        var second = samePath ? first : await FindDetourAsync(alternate);
        return new(fix.Who?.CharacterId, target, preferShortest ? first : second, preferShortest ? second : first);

        async Task<Option> FindDetourAsync(List<long> path)
        {
            var baseline = Build(path);
            var attempted = new List<List<long>>();
            int? extraJumps = null;
            while (attempted.Count < DetourCandidateLimit && Detour(sde, path, KnownGates(), exit, attempted) is { } alternative)
            {
                attempted.Add(alternative);
                extraJumps ??= alternative.Count - path.Count;
                if (!baseline.Complete) break;
                if (alternative.Count(system => !checks.ContainsKey(system)) > requestsLeft) continue;
                await ObserveAsync(alternative);
                var candidate = Build(alternative);
                if (Risk(candidate.Reports) < Risk(baseline.Reports) && Comparable(baseline, candidate))
                    return baseline with { Detour = candidate, DetourExtraJumps = alternative.Count - path.Count };
            }
            return baseline with { DetourExtraJumps = extraJumps };
        }

        static int Risk(IEnumerable<GateReport> reports) => reports.Select(report => Rank(report.Kind)).DefaultIfEmpty().Max();

        void Publish() => progress?.Report(new(fix.Who?.CharacterId, target, Build(shortestPath, checking: true),
            Build(saferPath, checking: true), Checking: true));

        async Task ObserveAsync(List<long> systems)
        {
            var unseen = systems.Distinct().Where(id => !checks.ContainsKey(id)).ToList();
            var batch = unseen.Take(requestsLeft).ToArray();
            Random.Shared.Shuffle(batch);
            var pending = batch.Select(ObserveSystemAsync).ToList();
            requestsLeft -= pending.Count;
            while (pending.Count > 0)
            {
                var finished = await Task.WhenAny(pending);
                pending.Remove(finished);
                var (system, observation) = await finished;
                checks[system] = observation;
                Publish();
            }
            foreach (var skipped in unseen)
                checks.TryAdd(skipped, Missing);
        }

        async Task<(long System, Observation Result)> ObserveSystemAsync(long system)
        {
            try
            {
                // The delayed cutoff moves the start of the window back into the preceding hour.
                var minutes = GateReport.KillWindowMinutes + (int)ZkillClient.HistoryDelay.TotalMinutes;
                var page = await zkill.RecentSystemKillsAsync(sde, system, (minutes + 59) / 60 * 3600, ct);
                var cutoff = page.CoverageThrough;
                var from = cutoff.AddMinutes(-GateReport.KillWindowMinutes);
                var complete = !page.IsPartial;
                var kills = new List<ThreatField.Kill>();
                var untimed = new List<long>();
                foreach (var kill in page.Kills.Where(k => !ZkillAttacker.NpcOnly(k.Attackers, k.Zkb)).DistinctBy(k => k.KillmailId))
                {
                    if (OutsideWindow(kill.KillmailTime)) continue;
                    if (kill.Zkb?.LocationId is not > 0)
                    {
                        complete = false;
                        continue;
                    }
                    var gateId = sde.GateDestinations.ContainsKey(kill.Zkb.LocationId.Value) ? kill.Zkb.LocationId : null;
                    var at = kill.KillmailTime;
                    var attackers = GateReport.Attackers(sde, kill.Attackers);
                    var victim = kill.Victim;
                    if (gateId is not null && (at == default || attackers.Count == 0)
                        && kill.Zkb.Hash is { Length: 40 } hash && Interlocked.Decrement(ref detailsLeft) >= 0)
                    {
                        try
                        {
                            if (await gameplay.GetKillmailAsync(kill.KillmailId, hash, ct) is { } mail
                                && mail.SolarSystemId == system)
                            {
                                at = mail.KillmailTime;
                                if (mail.Victim is { } v)
                                    victim = new() { CharacterId = v.CharacterId, CorporationId = v.CorporationId,
                                        AllianceId = v.AllianceId, ShipTypeId = v.ShipTypeId };
                                attackers = (mail.Attackers ?? [])
                                    .Where(a => a.CharacterId > 0 || a.CorporationId >= 98_000_000)
                                    .Select(a => GateReport.Attacker(sde, a.CharacterId, a.CorporationId,
                                        a.AllianceId, a.ShipTypeId, a.WeaponTypeId)).ToList();
                                if (mail.Attackers is { Count: > 0 } && attackers.Count == 0) continue;
                            }
                        }
                        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or EsiApiException
                            or JsonException or OperationCanceledException) { }
                    }
                    if (OutsideWindow(at)) continue;
                    if (at == default || at > page.Observed)
                    {
                        if (gateId is { } unknownGate) untimed.Add(unknownGate);
                        continue;
                    }
                    kills.Add(GateReport.Sighting(sde, kill.KillmailId, at, system, gateId, victim, attackers, kill.Zkb, page.Observed));
                }
                return (system, new(complete, cutoff, kills, untimed));

                bool OutsideWindow(DateTime at) => at != default && (at < from || (at > cutoff && at <= page.Observed));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                ex is ZkillBusyException or HttpRequestException or JsonException or OperationCanceledException)
            {
                return (system, Missing);
            }
        }

        List<RouteCamp> Camps(DateTime from, DateTime through)
            => field.Camps(checks.Values.SelectMany(c => c.Kills).Where(k => k.Time >= from && k.Time <= through), through,
                retainEstablished: true).Select(camp => RouteCamp.Assess(camp, through)).ToList();

        List<RouteCamp> ObservedCamps() => checks.Where(c => c.Value.Cutoff is not null)
            .GroupBy(c => c.Value.Cutoff!.Value)
            .SelectMany(group =>
            {
                var systems = group.Select(c => c.Key).ToHashSet();
                return Camps(group.Key.AddMinutes(-GateReport.KillWindowMinutes), group.Key).Where(camp => systems.Contains(camp.Evidence.SystemId));
            }).ToList();

        Dictionary<(long, long), int> KnownGates() => ObservedCamps()
            .Where(camp => sde.GateDestinations.ContainsKey(camp.Evidence.GateId))
            .GroupBy(camp => (camp.Evidence.SystemId, sde.GateDestinations[camp.Evidence.GateId]))
            .ToDictionary(group => group.Key, group => group.Max(camp => camp.Rank));

        bool Comparable(Option baseline, Option candidate)
        {
            if (!baseline.Complete || !candidate.Complete || baseline.OldestCheck is not { } through
                || candidate.OldestCheck is not { } other) return false;
            if (other < through) through = other;
            var latest = baseline.Stops.Concat(candidate.Stops).Max(stop => stop.Observed)!.Value;
            if (latest - through > TimeSpan.FromMinutes(1)) return false;
            var common = Camps(latest.AddMinutes(-GateReport.KillWindowMinutes), through);
            return Risk(Build(candidate.Path, camps: common).Reports) < Risk(Build(baseline.Path, camps: common).Reports);
        }

        Option Build(List<long> systems, bool checking = false, List<RouteCamp>? camps = null)
        {
            camps ??= ObservedCamps();
            var reports = new List<GateReport>();
            var stops = new List<Stop>();
            foreach (var leg in RouteWatch.TravelLegs(systems, 0, systems.Count - 1))
            {
                var available = checks.TryGetValue(leg.System, out var observed);
                var check = observed ?? Missing;
                var undated = check.Untimed.Distinct().Where(gate => leg.Side(sde, gate) is not null).ToList();
                var complete = check.Complete && undated.Count == 0;
                var system = sde.Systems[leg.System];
                stops.Add(new(system.Name, system.Security, complete, check.Cutoff, checking && !available));
                var onLeg = camps.Where(c => c.Evidence.SystemId == leg.System && leg.Side(sde, c.Evidence.GateId) is not null).ToList();
                foreach (var camp in onLeg)
                    reports.Add(GateReport.FromCamp(camp, leg, sde) with { Source = "zKillboard" });
                foreach (var gate in undated.Where(g => onLeg.All(c => c.Evidence.GateId != g)))
                    reports.Add(new(system.Name, sde.GateName(gate)!, leg.Jumps,
                        leg.Side(sde, gate)!, "gate_kill", null, check.Cutoff, "zKillboard", "Killmail"));
            }
            return new(systems, stops, reports.OrderByDescending(r => Rank(r.Kind)).ThenBy(r => r.Jumps)
                .ThenByDescending(r => r.At).ToList(), stops.All(stop => stop.Checked));
        }
    }

    private static List<long>? Plan(SdeLite sde, long from, long to, long? exit, Galaxy.RoutePreference preference)
    {
        var routes = Paths.GetValue(sde, _ => new());
        lock (routes)
        {
            if (!routes.TryGetValue((from, to, exit, preference), out var path))
            {
                if (routes.Count >= 64) routes.Clear();
                routes[(from, to, exit, preference)] = path = Galaxy.Route(sde, from, to, preference, zarzakhExitSystem: exit);
            }
            return path?.ToList();
        }
    }

    private static int Rank(string kind) => kind == "likely_camp" ? 3 : kind == "possible_camp" ? 2 : 1;

    internal static List<long>? Detour(SdeLite sde, IReadOnlyList<long> shortest,
        IReadOnlyDictionary<(long System, long Other), int> gates, long? zarzakhExit,
        IReadOnlyList<List<long>>? attempted = null, IReadOnlySet<(long, long)>? excluded = null,
        Galaxy.SecurityCounts? securityLimit = null, Func<long, bool>? canEnter = null)
    {
        var edges = shortest.Zip(shortest.Skip(1)).ToList();
        var worst = edges.Select(edge => Math.Max(gates.GetValueOrDefault(edge), gates.GetValueOrDefault((edge.Second, edge.First))))
            .DefaultIfEmpty().Max();
        if (worst == 0) return null;
        var avoid = gates.Where(g => g.Value >= worst)
            .SelectMany(g => new[] { g.Key, (g.Key.Other, g.Key.System) }).ToHashSet();
        if (excluded is not null) avoid.UnionWith(excluded);
        var first = Find(shortest[0], zarzakhExit, avoid, securityLimit);
        if (first is null || attempted is not { Count: > 0 } || !attempted.Any(path => path.SequenceEqual(first)))
            return first;

        // Retain each tried prefix and find the shortest untried suffix from it.
        List<long>? best = null;
        foreach (var path in attempted)
        {
            for (var split = 0; split < path.Count - 1; split++)
            {
                var fork = path[split];
                if (split > 0 && avoid.Contains((path[split - 1], fork))) break;
                var prefix = path.Take(split + 1).ToArray();
                var blocked = new HashSet<(long, long)>(avoid);
                foreach (var tried in attempted)
                    if (tried.Count > prefix.Length && tried.Take(prefix.Length).SequenceEqual(prefix))
                        blocked.Add((fork, tried[split + 1]));

                // Prevent a spur from returning through its prefix and forming a loop.
                foreach (var system in prefix.Take(split))
                    foreach (var next in sde.Gates.GetValueOrDefault(system) ?? [])
                        blocked.Add((system, next));

                var remaining = securityLimit is { } limit
                    ? limit - Galaxy.CountSecurity(sde, prefix.Skip(1)) : (Galaxy.SecurityCounts?)null;
                if (Find(fork, split == 0 ? zarzakhExit : null, blocked, remaining) is { } suffix
                    && (best is null || split + suffix.Count < best.Count))
                    best = [.. prefix.Take(split), .. suffix];
            }
        }
        return best;

        List<long>? Find(long origin, long? exit, HashSet<(long, long)> blocked, Galaxy.SecurityCounts? limit)
            => limit is { } counts
                ? Galaxy.RouteWithinSecurity(sde, origin, shortest[^1], exit, blocked, counts, canEnter)
                : Galaxy.Route(sde, origin, shortest[^1], zarzakhExitSystem: exit, avoidJumps: blocked);
    }

    /// <summary>Divert around a crossing while keeping the ordered destinations the pilot set.</summary>
    internal static Diversion? Divert(SdeLite sde, IReadOnlyList<long> path, IReadOnlyList<Destination> waypoints,
        IReadOnlyDictionary<(long System, long Other), int> gates, int crossing, long? zarzakhExit = null,
        HashSet<long>? candidateSystems = null, bool allowNextGate = false, Func<long, bool>? canEnter = null,
        int maxExtraJumps = int.MaxValue)
    {
        var fixedHops = allowNextGate ? 0 : 1;
        if (crossing <= fixedHops || crossing >= path.Count || fixedHops == 1 && path[1] == Galaxy.Zarzakh) return null;

        waypoints = waypoints.Where(point => !point.Via).ToList();
        if (RouteWatch.WaypointIndices(path, waypoints.Select(w => w.SystemId ?? 0).ToArray()) is not { } stops)
            return null;
        var segmentEnd = Array.FindIndex(stops, stop => stop >= crossing);
        if (segmentEnd < 0) return null;
        var start = Math.Max(fixedHops, segmentEnd == 0 ? 0 : stops[segmentEnd - 1]);
        var end = stops[segmentEnd];
        var segment = path.Skip(start).Take(end - start + 1).ToList();
        var excluded = path.Take(start).Concat(waypoints.Select(w => w.SystemId.GetValueOrDefault()))
            .Where(system => !segment.Contains(system)).Distinct()
            .SelectMany(system => (sde.Gates.GetValueOrDefault(system) ?? []).Select(next => (system, next))).ToHashSet();
        var baselineRisk = Risk(path);
        if (baselineRisk == 0) return null;
        var dangerous = (path[crossing - 1], path[crossing]);
        excluded.Add(dangerous);
        excluded.Add((dangerous.Item2, dangerous.Item1));

        var previousSecurity = Galaxy.CountSecurity(sde, path.Skip(1));
        // The prefix and suffix are unchanged. Apply the limit to arrivals in the replaced leg.
        var segmentSecurity = Galaxy.CountSecurity(sde, segment.Skip(1));
        var campInHighSec = Galaxy.IsHighSec(sde, dangerous.Item1) && Galaxy.IsHighSec(sde, dangerous.Item2);
        if (!campInHighSec && segmentSecurity != default && Galaxy.IsHighSec(sde, segment[0])
            && Galaxy.IsHighSec(sde, segment[^1]) && FindDiversion(new Galaxy.SecurityCounts()) is { } highSec
            && highSec.ExtraJumps <= maxExtraJumps)
            return highSec;
        return FindDiversion(segmentSecurity) ?? (canEnter is null ? FindDiversion(securityLimit: null) : null);

        Diversion? FindDiversion(Galaxy.SecurityCounts? securityLimit)
        {
            var attempted = new List<List<long>>();
            while (attempted.Count < DetourCandidateLimit
                && Detour(sde, segment, gates, start == 0 ? zarzakhExit : null, attempted, excluded, securityLimit, canEnter) is { } detour)
            {
                attempted.Add(detour);
                List<long> candidate = [.. path.Take(start), .. detour, .. path.Skip(end + 1)];
                candidateSystems?.UnionWith(detour);
                if (Risk(candidate) >= baselineRisk || candidate.Zip(candidate.Skip(1)).Any(edge =>
                    edge == dangerous || edge == (dangerous.Item2, dangerous.Item1))) continue;

                var offset = candidate.Count - path.Count;
                var required = waypoints.Select((point, i) => (Point: point, Hop: stops[i] <= start ? stops[i] : stops[i] + offset));
                if (PinWaypoints(sde, candidate, required, zarzakhExit) is { } points)
                    return new(candidate, points, offset, previousSecurity, Galaxy.CountSecurity(sde, candidate.Skip(1)));
            }
            return null;
        }

        // A camp on a committed first hop cannot be avoided by a later diversion.
        int Risk(IReadOnlyList<long> systems) => systems.Skip(fixedHops).Zip(systems.Skip(fixedHops + 1))
            .Select(edge => Math.Max(gates.GetValueOrDefault(edge), gates.GetValueOrDefault((edge.Second, edge.First))))
            .DefaultIfEmpty().Max();
    }

    internal static List<Destination>? PinWaypoints(SdeLite sde, List<long> path, IReadOnlyList<Destination> waypoints, long? zarzakhExit)
    {
        var required = waypoints.Where(point => !point.Via).ToList();
        return RouteWatch.WaypointIndices(path, required.Select(point => point.SystemId ?? 0).ToList()) is { } stops
            ? PinWaypoints(sde, path, required.Select((point, i) => (point, stops[i])), zarzakhExit) : null;
    }

    internal static bool WaypointsForcePath(SdeLite sde, IReadOnlyList<long> path, IReadOnlyList<long> destinations, long? zarzakhExit)
    {
        if (!ValidPinPath(sde, path, zarzakhExit) || RouteWatch.WaypointIndices(path, destinations) is not { } stops)
            return false;
        var start = 0;
        foreach (var end in stops)
        {
            if (!Galaxy.ForcedSegments(sde, path, start, end, start == 0 ? zarzakhExit : null)[end - start])
                return false;
            start = end;
        }
        return true;
    }

    private static List<Destination>? PinWaypoints(SdeLite sde, List<long> path,
        IEnumerable<(Destination Point, int Hop)> required, long? zarzakhExit)
    {
        if (!ValidPinPath(sde, path, zarzakhExit)) return null;
        var points = new List<Destination>();
        var start = 0;
        foreach (var (point, end) in required)
        {
            // Minimize the number of legs, keeping every user-set destination.
            var next = new int[end - start];
            var legs = new int[end - start + 1];
            for (var from = end - 1; from >= start; from--)
            {
                var forced = Galaxy.ForcedSegments(sde, path, from, end, from == 0 ? zarzakhExit : null);
                var best = from + 1;
                for (var to = from + 2; to <= end; to++)
                    if (legs[to - start] < legs[best - start] && forced[to - from])
                        best = to;
                next[from - start] = best;
                legs[from - start] = legs[best - start] + 1;
            }
            for (var hop = start; hop < end && next[hop - start] < end;)
            {
                hop = next[hop - start];
                var system = path[hop];
                points.Add(new(system, system, sde.Systems[system].Name, Via: true));
            }
            points.Add(point);
            start = end;
        }
        return start == path.Count - 1 ? points : null;
    }

    private static bool ValidPinPath(SdeLite sde, IReadOnlyList<long> path, long? exit)
        => path.Count > 0 && path.All(sde.Systems.ContainsKey) && !path.Skip(1).SkipLast(1).Contains(Galaxy.Zarzakh)
            && (path.Count == 1 || path[0] != Galaxy.Zarzakh || exit is null || path[1] == exit)
            && path.Zip(path.Skip(1)).All(edge => sde.Gates.GetValueOrDefault(edge.First)?.Contains(edge.Second) == true);

    internal static async Task<object> WatchAsync(IBoardComputerView computer, long characterId, Destination target,
        List<long> path, CancellationToken ct)
        => await computer.RouteAsync(new RouteRequest(target.SystemId!.Value, Systems: path,
            DestinationName: target.Name, WatchOnly: true), ct, characterId);

    /// <summary>Write the bound pilot's waypoint, then arm the same route in the live engine.</summary>
    internal static async Task<object> SetAndWatchAsync(CharacterDataService me, IBoardComputerView? computer, long characterId,
        Destination target, CancellationToken ct, bool addWaypoint = false, bool first = false, List<long>? path = null,
        string actor = "You", WriteSource source = WriteSource.Manual, bool allowInsecureRoute = false,
        bool waypointOnly = false, Guid? expectedGrant = null)
    {
        me.RequireCharacter(characterId);
        if (computer is null) throw new InvalidOperationException("Route engine unavailable.");
        return await computer.RouteAsync(new RouteRequest(target.SystemId ?? 0, addWaypoint, first, path,
            DestinationName: target.Name, WaypointId: target.Id, RequireFollowed: path is not null && source == WriteSource.Manual,
            Actor: actor, AttributionSource: source, AllowInsecureRoute: allowInsecureRoute, WaypointOnly: waypointOnly,
            ExpectedGrant: expectedGrant), ct, characterId);
    }
}
