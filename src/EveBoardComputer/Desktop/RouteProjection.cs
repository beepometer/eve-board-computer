using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;

namespace EveBoardComputer.Desktop;

internal sealed record RouteProjection(string Title, RouteChoice Shortest, RouteChoice Safer, RouteChoice? Detour,
    RouteChoice Selected, RouteGate[] Evidence, RouteStop[] Stops, string Replace)
{
    internal static RouteService.Option? DetourFor(RouteService.Preview preview, Galaxy.RoutePreference preference)
    {
        var other = preference == Galaxy.RoutePreference.Shortest ? preview.Safer : preview.Shortest;
        return preview.For(preference).Detour is { } detour && !detour.Path.SequenceEqual(other.Path) ? detour : null;
    }

    internal static RouteProjection Build(RouteService.Preview preview, Galaxy.RoutePreference preference, bool detour, DateTime now)
    {
        var bypass = DetourFor(preview, preference);
        var selected = (detour ? bypass : null) ?? preview.For(preference);
        return new($"{selected.Stops[0].Name} → {selected.Stops[^1].Name}",
            Choice("Shortest", preview.Shortest), Choice("Safer", preview.Safer),
            bypass is null ? null : Choice("Detour", bypass),
            Choice(detour && bypass is not null ? "Detour" : preference.ToString(), selected),
            selected.Reports.Select(report => RouteGate.Build(report, now)).ToArray(),
            selected.Stops.Skip(1).Select(RouteStop.Build).ToArray(),
            (selected.Security.Low > 0, selected.Security.Null > 0) switch
            {
                (true, true) => "Replace via low/null-sec",
                (true, false) => "Replace via low-sec",
                (false, true) => "Replace via null-sec",
                _ => "Replace & watch"
            });

        RouteChoice Choice(string name, RouteService.Option option)
        {
            var jumps = option.Path.Count - 1;
            var security = option.Security;
            var evidence = option.Worst is { } gate && !option.Path.SequenceEqual(selected.Path)
                ? new BoardLine($"{gate.System} · {RouteGate.Kind(gate.Kind)}", Tone: "warn")
                : jumps > 0 && option.Reports.Count == 0 && option.Complete && !preview.Checking
                    ? new BoardLine("0 observed gate kills") : null;
            return new(name, JumpLabel(jumps)!, jumps - security.Low - security.Null, security.Low, security.Null,
                jumps > 0 ? Coverage(option, now) : null, evidence);
        }
    }

    internal static string? JumpLabel(int? jumps) => jumps is { } count ? $"{count:N0} {(count == 1 ? "jump" : "jumps")}" : null;

    internal static string Coverage(RouteService.Option option, DateTime now)
    {
        var count = $"{option.Stops.Count(stop => stop.Checked):N0}/{option.Stops.Count:N0} systems checked";
        return option.OldestCheck is { } oldest ? $"{count} · oldest {EveTime.Age(oldest, now)}" : count;
    }
}

internal sealed record RouteChoice(string Name, string Jumps, int High, int Low, int Null, string? Coverage, BoardLine? Evidence);

internal sealed record RouteStop(string System, string Security, string Mark, string Coverage)
{
    internal static RouteStop Build(RouteService.Stop stop)
    {
        var (mark, status) = stop.Pending ? ("…", "Checking") : stop.Checked ? ("✓", "Checked")
            : stop.Observed is null ? ("—", "Unavailable") : ("◐", "Killmail evidence");
        return new(stop.Name, Galaxy.DisplaySecurity(stop.Security), mark, status);
    }
}

internal sealed record RouteGate(string Title, string Badge, string Tone, string Meta, string? Evidence,
    string Times, string? Credit)
{
    internal static string Kind(string kind) => kind switch
    {
        "likely_camp" => "Likely camp",
        "possible_camp" => "Possible camp",
        "intel_report" => "Hostiles reported",
        "crossing" => "Crossed",
        _ => "Gate kill"
    };

    internal static RouteGate Build(GateReport report, DateTime now)
    {
        var gate = report.Gate.StartsWith("the ", StringComparison.Ordinal) ? report.Gate[4..] : report.Gate;
        var meta = $"{(report.Side == "arrival" ? "Arrival" : "Departure")} · {report.Source} · "
            + (report.At is { } at ? EveTime.Age(at, now) : "Undated");
        var evidence = Join(report.Evidence.Length > 0 ? report.Evidence : null,
            report.Elsewhere is { } system && report.ElsewhereAt is { } elsewhere
                ? $"Attacker kill in {system} ({EveTime.Age(elsewhere, now)})" : null);
        return new($"{report.System} / {gate}", Kind(report.Kind),
            report.Kind switch { "likely_camp" => "bad", "crossing" => "dim", _ => "warn" },
            meta, evidence.Length > 0 ? evidence : null,
            $"UTC\nEvent   {Stamp(report.At)}\nObserved   {Stamp(report.Observed)}", report.Attribution?.Credit);
    }

    private static string Stamp(DateTime? at) => at is { } value ? EveTime.Stamp(value) : "—";
    internal static string Join(params string?[] values) => string.Join(" · ", values.OfType<string>().Distinct());
}

internal sealed record RouteWatchCard(string Title, string State, bool Healthy, string? Attribution,
    RouteCrossing[] Crossings, RouteGate[] Evidence, Guid? WatchId, bool CanPlan, string? WaypointStop = null, bool Ended = false)
{
    internal static RouteWatchCard? Build(string pilot, RouteFeature.WatchedRoute? watch, RouteWarning? warning,
        bool followed, DateTime now)
    {
        if (watch is null && warning is null) return null;
        var state = warning is null ? watch!.State : "unavailable";
        var blind = warning is null && watch!.CoverageMissing;
        var label = state switch
        {
            "watching" when blind => $"{RouteFeature.NotWatching} · {RouteFeature.NoCoverage}",
            "watching" when watch?.WatchOnly == true => null,
            "watching" => "Watching",
            "off_route" => watch?.Issue is null ? "Off route" : "Watch ended",
            "paused" => "Watch paused",
            "pending" => "Awaiting position",
            "approaching" => "Approaching destination",
            "arrived" => "Arrived",
            _ => "Watch unavailable"
        };
        var title = RouteGate.Join(warning?.Destination ?? watch?.Title, pilot);
        var mode = state == "off_route" && watch?.Issue is not null ? null
            : watch?.WatchOnly == true ? "Watch only" : followed && watch is { SetBy: null } ? "Destination set" : null;
        var stops = watch is { Stops.Length: > 0 } ? $"Autopilot stops · {string.Join(", ", watch.Stops)}" : null;
        var jumps = RouteProjection.JumpLabel(watch?.JumpsLeft);
        var auto = watch?.AutoRerouteStopped == true ? "Auto reroute off" : null;
        var status = followed ? RouteGate.Join(jumps, mode, label, warning?.Issue ?? watch?.Issue, stops, auto)
            : RouteGate.Join(jumps, mode, label, stops, auto, watch?.Issue);
        var crossings = watch is not null && (!followed || watch.State == "watching")
            ? RouteFeature.NextCrossings(watch).Select((gate, index) => new RouteCrossing($"{index + 1:00}",
                gate.System, gate.State == "no_kills")).ToArray() : [];
        return new(title, status, !blind && state is "watching" or "arrived",
            followed && warning is null && watch?.SetBy is { } actor ? $"Set by {actor}" : null,
            crossings, watch?.Reports.Select(report => RouteGate.Build(report, now)).ToArray() ?? [],
            watch?.WatchId, followed && watch?.State is ("watching" or "paused" or "pending" or "approaching"),
            warning is null ? watch?.WaypointStop : null, Ended: state == "off_route" && watch?.Issue is not null);
    }
}

internal sealed record RouteCrossing(string Number, string System, bool NoKills);
internal sealed record RouteWarning(long PilotId, string Destination, string Issue);

internal sealed record RerouteCard(string Title, string Pilot, string? Place, string? Reason, string? Detail,
    string? Credit, long PilotId, Guid? StopId, bool Warning)
{
    internal static IEnumerable<RerouteCard> Build(RouteFeature.RerouteState? state)
    {
        if (state?.Warning is { } warning) yield return Card(warning);
        if (state?.AvoidedCamp is { } camp) yield return Card(camp);
        if (state?.Change is { } change) yield return Card(change);

        static RerouteCard Card(RouteFeature.RouteNotice cue)
        {
            var title = RouteFeature.NoticeTitle(cue);
            return new(title, cue.Pilot, cue.Place, cue.Reason, cue.Detail, cue.Attribution?.Credit,
                cue.PilotId, cue.StopRouteId, title == RouteFeature.CampAhead);
        }
    }
}

internal sealed record RouteWatchRule(string Title, string Status, string Context, string Delivery, string? Match,
    (string Label, string State)[] Actions)
{
    internal static RouteWatchRule Build(WatchRuleView rule)
    {
        var status = rule.State switch { "proposed" => "Proposed", "armed" => "Armed", "paused" => "Paused", _ => "Waiting" };
        var delivery = rule.Delivery switch { "both" => "Desktop + Phone", "phone" => "Phone", _ => "Desktop" };
        return new($"Fresh camp · ≤ {AssistantWatches.JumpLabel(rule.MaxJumps)}", status,
            $"{rule.Pilot} → {rule.Destination} · {rule.Actor}", $"{delivery} · Trip end or {EveTime.Stamp(rule.ExpiresAt)} UTC",
            rule.LastMatch is { } hit ? $"{hit.Title} · {hit.Place} · {hit.Source} · {EveTime.Stamp(hit.EvidenceAt)} UTC" : null,
            rule.State switch
            {
                "proposed" => [("Arm", "armed"), ("Dismiss", "dismissed")],
                "paused" => [("Resume", "armed")],
                _ => [("Pause", "paused")]
            });
    }
}
