using EveBoardComputer.Computer;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Desktop;

internal sealed record BoardLine(string Text, string? Detail = null, string? Meta = null, string? Tone = null);
internal sealed record StatusCard(string Name, string Destination, BoardLine[] Lines);
internal sealed record ShipProjection(string? Warning, string? Evidence, string Position, string Ship, string Location,
    StatusCard[] Cards)
{
    internal static string ShipPosition(PilotFix fix, DateTime now, bool active, bool matches, bool? demoDocked = null)
        => !active ? "Inactive" : !matches ? "Locating…" : demoDocked is { } demo
            ? demo ? "Docked" : "In space"
            : !fix.Online ? "Offline" : fix.ConfirmedDocked(now) ? "Docked"
            : fix.HasCurrentPosition(now) && fix.Docked == false ? "In space" : "Position unknown";

    internal static string DeadlineLabel(WatchersFeature.Deadline item, bool complete) => item.Kind switch
    {
        "training" => "Training ends",
        "queue_empty" => "Skill queue empty",
        "training_paused" => "Training paused",
        "jobs_ready" => complete && item.Count is { } n ? $"{n:N0} {(n == 1 ? "job" : "jobs")} ready" : "Jobs ready",
        "job_ready" => "Industry job ready",
        "job_due" => "Industry job due",
        "jobs_paused" => "Jobs paused",
        "extractor" => "Extractor expires",
        "extractor_idle" => item.Count is > 1 ? $"{item.Count:N0} extractors idle" : "Extractor idle",
        "contract_expires" => "Contract expires",
        "contract_due" => "Courier due",
        "courier_overdue" => "Courier overdue",
        "war_starts" => "War starts",
        "war_ends" => "War ends",
        "war_active" => "War active",
        _ => item.Kind
    };

    internal static ShipProjection Build(DateTime now, DateTime? muted, Alert? alert, string position, string? hull,
        string? system, double? security, bool online, RouteFeature.WatchedRoute? watch, RouteFeature.RouteNotice? warning,
        ComputerConfig config, WatchersFeature.PilotDeadlines[] deadlines, WatchersFeature.TradingInboxPilot[] orders,
        TrustFeature.EncounterSummary? fight)
    {
        var cards = new List<StatusCard>();
        if (watch is not null && watch.State != "arrived")
        {
            var auto = config is { AutoReroute: true, Enabled: true, Killfeed: true } &&
                watch is { State: "watching", WatchOnly: false, AutoRerouteStopped: false };
            var steps = RouteFeature.NextCrossings(watch, warning).Select(g => g.State switch
            {
                "camp" when g.Report?.Kills is not > 0 => new BoardLine(g.System, "Camp reported", Tone: "warn"),
                "camp" or "kill" => new(g.System, "Kills reported", Tone: "warn"),
                "no_kills" => new(g.System, "No kills"),
                _ => new(g.System, "No coverage")
            });
            cards.Add(new("Route", "Route", [new(watch.Destination, watch.JumpsLeft is { } j
                ? $"{j} {(j == 1 ? "jump" : "jumps")} left" : watch.State, auto ? "Auto reroute on" : "Auto reroute off"), .. steps]));
        }
        var upcoming = deadlines.SelectMany(g => g.Checks.SelectMany(c => c.Items
            .Where(item => item.At >= now).Select(item => (g.Pilot, Item: item, c.State))))
            .OrderBy(row => row.Item.At).Take(3).Select(row => new BoardLine(DeadlineLabel(row.Item, row.State == "ready"),
                EveTime.RelativeDeadline(row.Item.At!.Value, now), row.State == "ready" ? row.Pilot : $"{row.Pilot} · {row.State}")).ToArray();
        if (upcoming.Length > 0) cards.Add(new("Deadlines", "Timers", upcoming));
        var exceptions = orders.Where(g => g.Items.Length > 0).Select(g =>
        {
            var counts = g.Items.GroupBy(i => i.Status).Select(group => $"{group.Count()} {group.Key.ToLowerInvariant()}");
            var state = g.Items.All(o => o.Coverage == "stale") ? "stale"
                : g.State == "ready" && g.Items.Any(o => o.Coverage != "ready") ? "partial" : g.State;
            return new BoardLine(g.Pilot, string.Join(" · ", counts), state == "ready" ? null : state,
                state == "ready" ? "bad" : "warn");
        }).ToArray();
        if (exceptions.Length > 0) cards.Add(new("Orders", "Trading", exceptions));
        if (fight is not null) cards.Add(new("Fight", "Fights", [new($"{fight.Ship ?? "—"} · {fight.System ?? "—"}",
            fight.Outcome, $"{EveTime.Stamp(fight.At)} UTC", fight.Outcome == "Ship lost" ? "bad" : null)]));
        var cue = muted is null ? alert?.Delivery : null;
        return new(muted is { } until ? $"Muted until {EveTime.Clock(until)} UTC" : cue?.Title,
            cue is null ? null : alert?.RuleId == RouteFeature.AutopilotWaiting ? alert.Text
                : string.Join(" · ", new[] { cue.Pilot, cue.Source, cue.Place, EveTime.Age(cue.Observed, now) }.OfType<string>()),
            position, hull ?? "—", system is null ? "—" : string.Join(" · ", new[] { system,
                security is { } sec ? Galaxy.DisplaySecurity(sec) : null, online ? null : "Last known" }.OfType<string>()), cards.ToArray());
    }
}
