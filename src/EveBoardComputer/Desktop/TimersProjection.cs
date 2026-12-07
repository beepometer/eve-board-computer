using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.Sde;
using ContractMatch = EveBoardComputer.Computer.ContractWatchFeature.ContractMatch;

namespace EveBoardComputer.Desktop;

internal enum TimerStatusTone { Dim, Warn, Bad }
internal sealed record TimerBadge(string Text, TimerStatusTone Tone);
internal sealed record TimerRow(string Title, string? Meta = null, string? Time = null, TimerBadge? Status = null, bool Pilot = false,
    (long Pilot, long Order)? Order = null, ContractMatch? Match = null, Alert? Alert = null);

internal sealed record TimersProjection(string? State, string? Recovery, bool DataAccess,
    TimerRow[] Deadlines, TimerRow[] Orders, TimerRow[] Matches)
{
    internal static TimersProjection Build(DateTime now, bool active, bool hasPilots, bool enabled, bool checksEnabled,
        WatchersFeature.PilotDeadlines[] deadlines, WatchersFeature.TradingInboxPilot[] orders,
        ContractWatchFeature.PilotMatches[] matches)
    {
        var checks = deadlines.SelectMany(p => p.Checks).ToArray();
        var state = !active ? "PC inactive" : !hasPilots ? "No pilots"
            : enabled && checksEnabled && checks.Length == 0 ? "Awaiting checks" : null;
        var recovery = state is not null ? null : !enabled ? "Resume board" : !checksEnabled ? "Enable checks" : null;
        var showChecks = state is null && recovery is null;
        var due = new List<TimerRow>();
        if (showChecks)
        {
            var items = deadlines.SelectMany(g => g.Checks.SelectMany(c => c.Items.Select(item => (g.Pilot, Item: item, c.State))))
                .OrderBy(row => row.Item.At is null ? 2 : row.Item.At < now ? 1 : 0).ThenBy(row => row.Item.At);
            foreach (var (pilot, item, coverage) in items)
            {
                var meta = Join([pilot, item.Subject, item.At is { } at ? $"{EveTime.Stamp(at)} UTC" : null]);
                var time = item.At is { } deadline ? EveTime.RelativeDeadline(deadline, now) : null;
                var badge = item.PlanetId is not null && coverage != "ready" ? Coverage(coverage, null, now).Status : null;
                due.Add(new(ShipProjection.DeadlineLabel(item, coverage == "ready"), meta, time, badge));
            }
            foreach (var group in deadlines)
            {
                var incomplete = group.Checks.Where(c => c.State != "ready").ToArray();
                if (incomplete.Length == 0) continue;
                if (incomplete.Length == group.Checks.Count && incomplete.All(c => c.State == "pending"))
                {
                    due.Add(Pilot(group.Pilot, "pending", null, now));
                    continue;
                }
                due.Add(Pilot(group.Pilot, "ready", null, now));
                foreach (var check in incomplete)
                {
                    var (badge, time) = Coverage(check.State, check.LastSuccess, now);
                    due.Add(new(check.Source, Time: time, Status: badge));
                }
            }
            if (due.Count == 0) due.Add(new("No deadlines"));
        }

        var market = new List<TimerRow>();
        var contracts = new List<TimerRow>();
        if (enabled && checksEnabled)
        {
            foreach (var group in orders)
            {
                market.Add(Pilot(group.Pilot, group.State, group.LastSuccess, now, "Partial check"));
                foreach (var order in group.Items)
                {
                    var (status, _) = Coverage(order.Coverage, null, now, "Partial book");
                    var meta = order.Coverage == "ready" ? order.RivalPrice is { } rival
                        ? $"{order.Station} · {order.Price:N2} / {rival:N2} ISK"
                        : $"{order.Station} · {order.Price:N2} ISK" : order.Station;
                    market.Add(new(order.Item, meta, EveTime.Age(order.At.UtcDateTime, now),
                        status ?? new(order.Status, TimerStatusTone.Bad), Order: (order.PilotId, order.OrderId)));
                }
                if (group.Items.Length == 0 && group.State == "ready") market.Add(new("No exceptions"));
            }
            foreach (var group in matches)
            {
                var evidence = group.SnapshotAt is { } at ? $"Snapshot {EveTime.Age(at, now)}" : group.Coverage;
                contracts.Add(Pilot(group.Pilot, group.State, group.LastSuccess, now, "Partial scan", evidence));
                foreach (var match in group.Items)
                    contracts.Add(new(match.Name, $"{Price(match.Price)} · {match.Location}",
                        $"Expires {EveTime.Stamp(match.Expires)}", Match: match));
                if (group.Items.Length == 0 && group.State == "ready") contracts.Add(new("No matches"));
            }
        }
        return new(state, recovery, showChecks && checks.Any(check => check.State == "permission_required"),
            due.ToArray(), market.ToArray(), contracts.ToArray());
    }

    private static TimerRow Pilot(string name, string state, DateTime? at, DateTime now, string partial = "Partial", string? meta = null)
    {
        var (status, time) = Coverage(state, at, now, partial);
        return new(name, meta, time, status, Pilot: true);
    }

    private static (TimerBadge? Status, string? Time) Coverage(string state, DateTime? at, DateTime now,
        string partial = "Partial") => state switch
    {
        "ready" => (null, at is { } checkedAt ? EveTime.Clock(checkedAt) : null),
        "stale" => (new("Stale", TimerStatusTone.Warn), at is { } checkedAt ? EveTime.Age(checkedAt, now) : null),
        "partial" => (new(partial, TimerStatusTone.Warn), null),
        "permission_required" => (new("Permission required", TimerStatusTone.Warn), null),
        "unavailable" => (new("Unavailable", TimerStatusTone.Warn), null),
        _ => (new("Pending", TimerStatusTone.Dim), null)
    };

    internal static TimerRow[] History(IEnumerable<Alert> alerts) => alerts.OrderByDescending(a => a.Time).Take(100)
        .Select(a => new TimerRow(a.Delivery?.Title ?? TrustFeature.InboxText(a), a.Delivery?.Pilot, EveTime.Stamp(a.Time),
            new(EventKind(a), a.Priority >= 2 ? TimerStatusTone.Warn : TimerStatusTone.Dim), Alert: a)).ToArray();

    internal static string EventKind(Alert alert) => alert.Kind switch
    {
        "market" when alert.RuleId is "contract.first" or "contract.find" => "Contract watch",
        "skills" => "Skills",
        "intel" or "kill" => "Intel",
        "combat" => "Combat",
        "debrief" => "Fight review",
        "" => "Event",
        _ => char.ToUpperInvariant(alert.Kind[0]) + alert.Kind[1..]
    };

    internal static (long Pilot, long Order)? TradingTarget(Alert alert)
        => alert.RuleId is "market.outbid" or "market.undercut" && alert.Payload is { ValueKind: JsonValueKind.Object } payload
            && payload.TryGetProperty("pilot_id", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var pilot)
            && payload.TryGetProperty("order_id", out var o) && o.ValueKind == JsonValueKind.Number && o.TryGetInt64(out var order)
            ? (pilot, order) : null;

    internal static Uri? KillLink(Alert alert) => alert.Kind == "kill" && Uri.TryCreate(alert.Url, UriKind.Absolute, out var kill)
        && kill.Scheme == Uri.UriSchemeHttps && kill.Host == "zkillboard.com" ? kill : null;

    internal static string Price(double value) => $"{Format.Isk(value)} ISK";
    internal static string Join(IEnumerable<string?> values) => string.Join(" · ", values.OfType<string>());
}

internal sealed record TimerEventProjection(string Title, string Meta, string? Text, Uri? KillLink, bool Route)
{
    internal static TimerEventProjection Build(Alert alert)
    {
        var delivery = alert.Delivery;
        var time = delivery?.Deadline ?? delivery?.Observed ?? alert.Time;
        var text = delivery?.Deadline is null
            ? (FightCallText.Live(alert.RuleId) || alert.RuleId == RouteFeature.AutopilotWaiting ? delivery?.Source : null)
                ?? TrustFeature.InboxText(alert) : null;
        return new(delivery?.Title ?? TimersProjection.EventKind(alert),
            TimersProjection.Join([delivery?.Pilot, delivery?.Place, EveTime.Stamp(time)]),
            text != delivery?.Title ? text : null, TimersProjection.KillLink(alert),
            alert.RuleId?.StartsWith("route.", StringComparison.Ordinal) == true);
    }
}

internal sealed record ContractProjection(string Title, string Meta, string Location, string Pickup, bool RiskyPickup,
    string PriceLabel, string Price, string? Value, string Comparison, string CheckedLabel, string Checked, string Expires,
    bool Expired, bool CanOpen, string[] Included)
{
    internal static ContractProjection Build(ContractMatch match, string? pilot, DateTime now)
    {
        var expired = match.Expires <= now;
        var pickup = $"{match.PickupRisk} · {Galaxy.DisplaySecurity(match.Security)} sec"
            + (match.Jumps is { } jumps ? $" · {jumps} {(jumps == 1 ? "jump" : "jumps")}" : "");
        var comparison = match.DiscountPct switch
        {
            > 0 => $"{match.DiscountPct:0.#}% below",
            < 0 => $"{-match.DiscountPct:0.#}% above",
            _ => "At estimate"
        };
        return new(match.Name, $"#{match.ContractId} · {pilot ?? "Pilot unavailable"}", match.Location, pickup, match.Security < 0.5,
            match.Buyout ? "Buyout" : "Price", $"{match.Price:N2} ISK",
            match.PartsValue is { } value ? TimersProjection.Price(value) : null, comparison,
            match.SnapshotAt is not null ? "Snapshot" : "Scanned",
            match.SnapshotAt is { } at ? EveTime.Age(at, now) : EveTime.Stamp(match.Checked),
            EveTime.Stamp(match.Expires), expired, !expired && pilot is not null,
            match.Included.Select(line => $"{line.Quantity:N0} × {line.Name}" + (line.UnitValue is null ? " · Unpriced" : "")).ToArray());
    }
}
