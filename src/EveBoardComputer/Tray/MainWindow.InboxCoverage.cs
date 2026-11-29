using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;
using EveBoardComputer.Computer;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    private static bool IsWatchedInboxEvent(Alert alert) => alert.Kind is "skills" or "industry" or "planets"
        || alert.RuleId is "market.outbid" or "market.undercut" or "contract.first" or "contract.find";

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
                    new("Skills", now, now.AddMinutes(-42), "stale", [])])
            ];
            matches =
            [
                new(1, "Demo Pilot", now.AddMinutes(-10), "ready",
                    [new("Confessor", "Jita", 82_000_000, 14, now.AddDays(1))]),
                new(2, "Demo Trader", null, "partial",
                    [new("Confessor", "Amarr", 95_000_000, null, now.AddDays(2))])
            ];
        }

        var key = _computer.IsDemo ? "demo" : JsonSerializer.Serialize(new { deadlines, orders, matches, Minute = now.Ticks / TimeSpan.TicksPerMinute });
        if (key == previous) return;
        previous = key;
        into.SuspendLayout();
        foreach (Control child in into.Controls.Cast<Control>().ToArray()) child.Dispose();
        if (deadlines.Any(g => g.Checks.Count > 0)) into.Controls.Add(Heading("Deadlines"));
        foreach (var group in deadlines.Where(g => g.Checks.Count > 0))
        {
            var card = Column(card: true);
            card.Controls.Add(Caption(group.Pilot, color: Theme.Gold));
            var checks = group.Checks.Where(c => c.State != "ready").ToArray();
            if (checks.Length == group.Checks.Count && checks.All(c => c.State == "pending"))
                card.Controls.Add(Caption("Pending"));
            else
            {
                var items = group.Checks.SelectMany(c => c.Items).OrderBy(d => d.At).ToArray();
                foreach (var item in items)
                    card.Controls.Add(Caption(string.Join("  ·  ", new[] { DeadlineLabel(item), item.Subject,
                        item.At?.ToString("MMM d, HH:mm 'UTC'") }.OfType<string>()), color: Theme.Text));
                foreach (var check in checks)
                    card.Controls.Add(Caption($"{check.Source}  ·  {InboxCheckLabel(check.State, check.LastSuccess)}", color: Theme.Warn));
                if (items.Length == 0 && checks.Length == 0) card.Controls.Add(Caption("No deadlines"));
            }
            into.Controls.Add(card);
        }

        if (orders.Length > 0)
        {
            into.Controls.Add(Heading("Order exceptions"));
            foreach (var group in orders)
            {
                var card = Column(card: true);
                card.Controls.Add(Caption($"{group.Pilot}  ·  {InboxCheckLabel(group.State, group.LastSuccess, "Partial check")}", color: Theme.Gold));
                foreach (var order in group.Items)
                {
                    var state = order.Coverage == "ready" ? order.Status
                        : InboxCheckLabel(order.Coverage, (order.BookAt ?? order.EvidenceAt).UtcDateTime, "Partial book");
                    card.Controls.Add(Row(Action(order.Item, () =>
                    {
                        if (_computer.IsDemo) ShowTradingDemo(order.PilotId == 2 ? "alt" : "review");
                        else OpenTradingOrder(group.PilotId, order.OrderId);
                    }), Caption(state, color: order.Coverage == "ready" ? Theme.Bad : Theme.Warn)));
                    card.Controls.Add(Caption($"{order.Station}  ·  {Price(order.Price)} / {Price(order.RivalPrice)} ISK  ·  {Age(now - order.At.UtcDateTime)} ago"));
                }
                if (group.Items.Length == 0 && group.State == "ready") card.Controls.Add(Caption("No exceptions"));
                into.Controls.Add(card);
            }
        }

        if (matches.Length > 0)
        {
            into.Controls.Add(Heading("Watch matches"));
            foreach (var group in matches)
            {
                var card = Column(card: true);
                card.Controls.Add(Caption($"{group.Pilot}  ·  {InboxCheckLabel(group.State, group.LastSuccess, "Partial scan")}", color: Theme.Gold));
                foreach (var item in group.Items)
                {
                    var discount = item.DiscountPct is { } pct ? $"{pct:0}% below parts" : "—";
                    card.Controls.Add(Caption($"{item.Name}  ·  {Isk((decimal)item.Price)} ISK  ·  {discount}", color: Theme.Text));
                    card.Controls.Add(Caption($"{item.Location}  ·  {item.Expires:MMM d, HH:mm} UTC"));
                }
                if (group.Items.Length == 0 && group.State == "ready") card.Controls.Add(Caption("No matches"));
                into.Controls.Add(card);
            }
        }
        if (!_updating)
        {
            foreach (Control child in into.Controls) child.Scale(new SizeF(S, S));
            Theme.Apply(into);
        }
        into.ResumeLayout();
    }

    private static string DeadlineLabel(WatchersFeature.Deadline item) => item.Kind switch
    {
        "training" => "Training ends",
        "queue_empty" => "Skill queue empty",
        "training_paused" => "Training paused",
        "jobs_ready" => item.Count is { } n ? $"{n} {(n == 1 ? "job" : "jobs")} ready" : "Jobs ready",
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

    private string InboxCheckLabel(string state, DateTime? checkedAt, string partial = "Partial") => state switch
    {
        "ready" => checkedAt?.ToString("HH:mm 'UTC'") ?? "—",
        "stale" => checkedAt is { } at ? $"Stale · {Age(_computer.UtcNow - at)}" : "Stale",
        "partial" => partial,
        "unavailable" => "Unavailable",
        _ => "Pending"
    };
}
