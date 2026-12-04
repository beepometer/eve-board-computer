using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;
using EveBoardComputer.Computer;
using ContractMatch = EveBoardComputer.Computer.ContractWatchFeature.ContractMatch;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    private WatchersFeature.TradingInboxPilot[] InboxTradingChecks()
    {
        if (!_computer.IsDemo) return _computer.Feature<WatchersFeature>()?.TradingChecks() ?? [];
        if (_computer.Config is not { Enabled: true, Watchers: true }) return [];
        var now = new DateTimeOffset(_computer.UtcNow);
        WatchersFeature.TradingInboxPilot[] checks =
        [
            new(1, "Demo Pilot", now.UtcDateTime.AddMinutes(-2), "ready",
                [new(1, "Demo Pilot", 1, "Large Skill Injector", "Jita IV - Moon 4", "Undercut", 921_500_000, 919_900_000,
                    now.AddMinutes(-4), now.AddDays(1), now.AddMinutes(-2), now.AddMinutes(-2), now.AddMinutes(3), "ready")]),
            new(2, "Demo Trader", now.UtcDateTime.AddMinutes(-7), "ready",
                [new(2, "Demo Trader", 6, "Nanite Repair Paste", "Jita IV - Moon 4", "Outbid", 38_500, 38_510,
                    now.AddMinutes(-12), now.AddDays(2), now.AddMinutes(-7), now.AddMinutes(-7), now.AddMinutes(3), "ready")])
        ];
        return _demoSingleOrder ? [checks[1]] : checks;
    }

    private WatchersFeature.PilotDeadlines[] InboxDeadlines(DateTime now)
    {
        if (!_computer.IsDemo) return _computer.Feature<WatchersFeature>()?.Deadlines() ?? [];
        if (_computer.Config is not { Enabled: true, Watchers: true }) return [];
        WatchersFeature.Deadline[] idle = _demoFullInbox
            ? [new("extractor_idle", now.AddMinutes(-8), Count: 2, Subject: "Siseide III")] : [];
        WatchersFeature.DeadlineCheck[] industry = _demoFullInbox
            ? [new("Industry", now, now, "ready", [new("jobs_ready", Count: 2)])] : [];
        return
        [
            new(1, "Demo Pilot", [new("Skills", now, now, "ready", [new("training", now.AddHours(6))]),
                new("PI", now, now, "ready", [new("extractor", now.AddMinutes(32), Subject: "Siseide IV"), .. idle])]),
            new(2, "Demo Trader", [.. industry,
                new("Contracts", now, now, "ready", [new("contract_due", now.AddMinutes(48), Subject: "Jita delivery")]),
                new("War notices", now, now, "ready", [new("war_starts", now.AddMinutes(17), Subject: "#1472")]),
                new("Skills", now, now.AddMinutes(-42), "stale", []),
                new("PI", default, null, "permission_required", [])])
        ];
    }

    private ContractWatchFeature.PilotMatches[] InboxContractMatches(DateTime now)
    {
        if (!_computer.IsDemo) return _computer.Feature<ContractWatchFeature>()?.Matches() ?? [];
        if (!_demoFullInbox || _computer.Config is not { Enabled: true, Watchers: true }) return [];
        return
        [
            new(1, "Demo Pilot", now.AddMinutes(-10), "ready",
                [Demo<ContractMatch>("contract")]),
            new(2, "Demo Trader", null, "partial",
                [Demo<ContractMatch>("contract-partial")])
        ];
    }

    private void RefreshInboxCoverage(FlowLayoutPanel into, ref string previous)
    {
        var now = _computer.UtcNow;
        var config = _computer.Config;
        var active = _computer.Summary.Active;
        var deadlines = InboxDeadlines(now);
        var orders = InboxTradingChecks();
        var matches = InboxContractMatches(now);
        var hasPilots = Characters().Count > 0;
        var minute = now.Ticks / TimeSpan.TicksPerMinute;
        var key = _computer.IsDemo ? $"demo:{config.Enabled}:{config.Watchers}:{minute}"
            : JsonSerializer.Serialize(new { deadlines, orders, matches, active, config.Enabled, config.Watchers, hasPilots, minute });
        if (key == previous) return;
        previous = key;
        var focused = into.ContainsFocus ? FindFocusedRow(into)?.Name : null;
        into.SuspendLayout();
        foreach (Control child in into.Controls.Cast<Control>().ToArray()) child.Dispose();
        var deadlineCard = InboxSection("Deadlines");
        into.Controls.Add(deadlineCard);
        var checks = deadlines.SelectMany(g => g.Checks).ToArray();
        if (!active)
            deadlineCard.Controls.Add(Caption("PC inactive"));
        else if (!hasPilots)
            deadlineCard.Controls.Add(Caption("No pilots"));
        else if (!config.Enabled)
            Recovery("Resume board", c => c.Enabled = true);
        else if (!config.Watchers)
            Recovery("Enable checks", c => c.Watchers = true);
        else if (checks.Length == 0)
            deadlineCard.Controls.Add(Caption("Awaiting checks"));
        else
        {
            var rows = DeadlineRows(deadlines, now);
            foreach (var (pilot, item, state) in rows)
            {
                var meta = string.Join(" · ", new[] { pilot, item.Subject,
                    item.At is { } at ? $"{EveTime.Stamp(at)} UTC" : null }.OfType<string>());
                deadlineCard.Controls.Add(InboxRow(DeadlineLabel(item, state == "ready"), meta,
                    item.At is { } due ? EveTime.RelativeDeadline(due, now) : null,
                    item.PlanetId is not null && state != "ready" ? InboxCheck(state, null, now).Status : null));
            }
            foreach (var group in deadlines)
            {
                var incomplete = group.Checks.Where(c => c.State != "ready").ToArray();
                if (incomplete.Length == 0) continue;
                if (incomplete.All(c => c.State == "pending") && incomplete.Length == group.Checks.Count)
                {
                    deadlineCard.Controls.Add(InboxPilot(group.Pilot, "pending", null, now));
                    continue;
                }
                deadlineCard.Controls.Add(InboxPilot(group.Pilot, "ready", null, now));
                foreach (var check in incomplete)
                {
                    var (status, time) = InboxCheck(check.State, check.LastSuccess, now);
                    deadlineCard.Controls.Add(InboxRow(check.Source, time: time, status: status));
                }
            }
            if (checks.Any(check => check.State == "permission_required"))
                deadlineCard.Controls.Add(Action("Data access", () => ShowSetting("Characters")));
            if (rows.Length == 0 && checks.All(c => c.State == "ready"))
                deadlineCard.Controls.Add(InboxRow("No deadlines", color: Theme.Dim));
        }

        if (orders.Length > 0)
        {
            var card = InboxSection("Order exceptions");
            foreach (var group in orders)
            {
                card.Controls.Add(InboxPilot(group.Pilot, group.State, group.LastSuccess, now, "Partial check"));
                foreach (var order in group.Items)
                {
                    var (status, _) = InboxCheck(order.Coverage, null, now, "Partial book");
                    var meta = order.Coverage == "ready" ? order.RivalPrice is { } rival
                        ? $"{order.Station} · {Price(order.Price)} / {Price(rival)} ISK"
                        : $"{order.Station} · {Price(order.Price)} ISK"
                        : order.Station;
                    card.Controls.Add(InboxRow(order.Item, meta, EveTime.Age(order.At.UtcDateTime, now),
                        status ?? new(order.Status, Theme.Bad), open: () => OpenOrderException(order))
                        .Also(row => row.Name = $"inbox-order-{group.PilotId}-{order.OrderId}"));
                }
                if (group.Items.Length == 0 && group.State == "ready")
                    card.Controls.Add(InboxRow("No exceptions", color: Theme.Dim));
            }
            into.Controls.Add(card);
        }

        if (matches.Length > 0)
        {
            var card = InboxSection("Watch matches");
            foreach (var group in matches)
            {
                var evidence = group.SnapshotAt is { } at ? $"Snapshot {EveTime.Age(at, now)}" : group.Coverage;
                card.Controls.Add(InboxPilot(group.Pilot, group.State, group.LastSuccess, now, "Partial scan", evidence));
                foreach (var item in group.Items)
                    card.Controls.Add(InboxRow(item.Name, $"{Price(item.Price)} · {item.Location}", $"Expires {InboxTime(item.Expires)}",
                        open: () => ShowContract(item)).Also(row => row.Name = $"inbox-contract-{group.PilotId}-{item.ContractId}"));
                if (group.Items.Length == 0 && group.State == "ready")
                    card.Controls.Add(InboxRow("No matches", color: Theme.Dim));
            }
            into.Controls.Add(card);
        }
        if (!_updating)
        {
            foreach (Control child in into.Controls) child.Scale(new SizeF(S, S));
            Theme.Apply(into);
        }
        into.ResumeLayout();
        if (focused is not null) into.Controls.Find(focused, true).FirstOrDefault()?.Focus();

        void Recovery(string label, Action<ComputerConfig> change)
        {
            deadlineCard.Controls.Add(Action(label, () =>
            {
                if (Set(change)) RefreshView();
            }, primary: true));
        }
    }

    private static (string Pilot, WatchersFeature.Deadline Item, string State)[] DeadlineRows(
        IEnumerable<WatchersFeature.PilotDeadlines> groups, DateTime now)
        => groups.SelectMany(g => g.Checks.SelectMany(c => c.Items.Select(item =>
                (Pilot: g.Pilot, Item: item, c.State))))
            .OrderBy(row => row.Item.At is null ? 2 : row.Item.At < now ? 1 : 0)
            .ThenBy(row => row.Item.At).ToArray();

    private static Control? FindFocusedRow(Control parent)
    {
        while (!parent.Focused && parent.Controls.Cast<Control>().FirstOrDefault(c => c.ContainsFocus) is { } child)
            parent = child;
        return parent.Focused ? parent : null;
    }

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

    private Control InboxPilot(string pilot, string state, DateTime? checkedAt, DateTime now, string partial = "Partial", string? evidence = null)
    {
        var (status, time) = InboxCheck(state, checkedAt, now, partial);
        return InboxRow(pilot, evidence, time: time, status: status, color: Theme.Gold, separator: false)
            .Also(row => row.Margin = new Padding(0, 4, 0, 0));
    }

    private static (InboxBadge? Status, string? Time) InboxCheck(string state, DateTime? checkedAt, DateTime now,
        string partial = "Partial") => state switch
    {
        "ready" => (null, checkedAt is { } checkedTime ? EveTime.Clock(checkedTime) : null),
        "stale" => (new("Stale", Theme.Warn), checkedAt is { } at ? EveTime.Age(at, now) : null),
        "partial" => (new(partial, Theme.Warn), null),
        "permission_required" => (new("Permission required", Theme.Warn), null),
        "unavailable" => (new("Unavailable", Theme.Warn), null),
        _ => (new("Pending", Theme.Dim), null)
    };

    private string InboxCheckLabel(string state, DateTime? checkedAt, string partial)
    {
        var (status, time) = InboxCheck(state, checkedAt, _computer.UtcNow, partial);
        if (status is null) return time ?? "—";
        return time is null ? status.Text : $"{status.Text} · {time}";
    }

    private static string? InboxTime(DateTime? time) => time is { } at ? EveTime.Stamp(at) : null;
}
