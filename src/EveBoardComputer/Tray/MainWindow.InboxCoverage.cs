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
        var now = new DateTimeOffset(_computer.UtcNow);
        return
        [
            new(1, "Demo Pilot", now.UtcDateTime.AddMinutes(-2), "ready",
                [new(1, "Demo Pilot", 1, "Large Skill Injector", "Jita IV - Moon 4", "Undercut", 921_500_000, 919_900_000,
                    now.AddMinutes(-4), now.AddDays(1), now.AddMinutes(-2), now.AddMinutes(-2), now.AddMinutes(3), "ready")]),
            new(2, "Demo Trader", now.UtcDateTime.AddMinutes(-7), "ready",
                [new(2, "Demo Trader", 6, "Nanite Repair Paste", "Jita IV - Moon 4", "Outbid", 38_500, null,
                    now.AddMinutes(-12), now.AddDays(2), now.AddMinutes(-7), now.AddMinutes(-7), now.AddMinutes(-2), "stale")])
        ];
    }

    private void RefreshInboxCoverage(FlowLayoutPanel into, ref string previous)
    {
        var watchers = _computer.Feature<WatchersFeature>();
        var now = _computer.UtcNow;
        var deadlines = watchers?.Deadlines() ?? [];
        var orders = InboxTradingChecks();
        var matches = _computer.Feature<ContractWatchFeature>()?.Matches() ?? [];
        if (_computer.IsDemo)
        {
            deadlines =
            [
                new(1, "Demo Pilot", [new("Skills", now, now, "ready", [new("training", now.AddHours(6))]),
                    new("PI", now, now, "ready", [new("extractor", now.AddMinutes(32), Subject: "Siseide")])]),
                new(2, "Demo Trader", [new("Industry", now, now, "ready", [new("jobs_ready", Count: 2)]),
                    new("Contracts", now, now, "ready", [new("contract_due", now.AddHours(4), Subject: "Jita delivery")]),
                    new("War notices", now, now, "ready", [new("war_starts", now.AddMinutes(17), Subject: "#1472")]),
                    new("Skills", now, now.AddMinutes(-42), "stale", []),
                    new("PI", default, null, "permission_required", [])])
            ];
            matches =
            [
                new(1, "Demo Pilot", now.AddMinutes(-10), "ready",
                    [Demo<ContractMatch>("contract")]),
                new(2, "Demo Trader", null, "partial",
                    [Demo<ContractMatch>("contract-partial")])
            ];
        }

        var key = _computer.IsDemo ? "demo" : JsonSerializer.Serialize(new { deadlines, orders, matches, Minute = now.Ticks / TimeSpan.TicksPerMinute });
        if (key == previous) return;
        previous = key;
        var focused = into.ContainsFocus ? FindFocusedRow(into)?.Name : null;
        into.SuspendLayout();
        foreach (Control child in into.Controls.Cast<Control>().ToArray()) child.Dispose();
        if (deadlines.Any(g => g.Checks.Count > 0))
        {
            var card = InboxSection("Deadlines");
            foreach (var group in deadlines.Where(g => g.Checks.Count > 0))
            {
                var checks = group.Checks.Where(c => c.State != "ready").ToArray();
                var pending = checks.Length == group.Checks.Count && checks.All(c => c.State == "pending");
                card.Controls.Add(InboxPilot(group.Pilot, pending ? "pending" : "ready", null, now));
                if (pending) continue;
                var items = group.Checks
                    .SelectMany(c => c.Items.Select(item => (Item: item, Complete: c.State == "ready")))
                    .OrderBy(d => d.Item.At).ToArray();
                foreach (var (item, complete) in items)
                    card.Controls.Add(InboxRow(DeadlineLabel(item, complete), item.Subject, InboxTime(item.At)));
                foreach (var check in checks)
                {
                    var (status, time) = InboxCheck(check.State, check.LastSuccess, now);
                    card.Controls.Add(InboxRow(check.Source, time: time, status: status));
                }
                if (checks.Any(check => check.State == "permission_required"))
                    card.Controls.Add(Action("Data access", () => ShowSetting("Characters")));
                if (items.Length == 0 && checks.Length == 0)
                    card.Controls.Add(InboxRow("No deadlines", color: Theme.Dim));
            }
            into.Controls.Add(card);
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
                        status ?? new(order.Status, Theme.Bad), open: () =>
                        {
                            if (_computer.IsDemo) ShowTradingDemo(order.PilotId == 2 ? "alt" : "review");
                            else OpenTradingOrder(group.PilotId, order.OrderId);
                        }).Also(row => row.Name = $"inbox-order-{group.PilotId}-{order.OrderId}"));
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
                card.Controls.Add(InboxPilot(group.Pilot, group.State, group.LastSuccess, now, "Partial scan"));
                foreach (var item in group.Items)
                    card.Controls.Add(InboxRow(item.Name, $"{Price(item.Price)} · {item.Location}", $"Expires {InboxTime(item.Expires)}",
                        open: () => ShowContract(item)).Also(row => row.Name = $"inbox-contract-{group.PilotId}-{item.ContractId}"));
                if (group.Items.Length == 0 && group.State == "ready")
                    card.Controls.Add(InboxRow("No matches", color: Theme.Dim));
            }
            into.Controls.Add(card);
        }
        if (into.Controls.Count == 0)
        {
            var state = Characters().Count == 0 ? "No pilots" : _computer.Config is { Enabled: true, Watchers: true }
                ? "Awaiting checks" : "Checks off";
            into.Controls.Add(InboxSection("Deadlines").Also(c => c.Controls.Add(Caption(state))));
        }
        if (!_updating)
        {
            foreach (Control child in into.Controls) child.Scale(new SizeF(S, S));
            Theme.Apply(into);
        }
        into.ResumeLayout();
        if (focused is not null) into.Controls.Find(focused, true).FirstOrDefault()?.Focus();
    }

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
        "contract_expires" => "Contract expires",
        "contract_due" => "Courier due",
        "courier_overdue" => "Courier overdue",
        "war_starts" => "War starts",
        "war_ends" => "War ends",
        "war_active" => "War active",
        _ => item.Kind
    };

    private Control InboxPilot(string pilot, string state, DateTime? checkedAt, DateTime now, string partial = "Partial")
    {
        var (status, time) = InboxCheck(state, checkedAt, now, partial);
        return InboxRow(pilot, time: time, status: status, color: Theme.Gold, separator: false)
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
