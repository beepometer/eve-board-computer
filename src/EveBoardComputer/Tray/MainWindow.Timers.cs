using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;
using EveBoardComputer.Computer;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    private bool _history;
    private bool _demoFullInbox;
    private Alert? _timerEvent;

    internal void ShowTimers(bool history = false, bool fullDemo = false)
    {
        _demoFullInbox = _computer.IsDemo && fullDemo;
        _history = history;
        _timerEvent = null;
        _contract = null;
        ShowPage("Timers");
    }

    private Control TimersPage()
    {
        if (_contract is not null) return ContractPage();
        if (_timerEvent is { } alert) return EventPage(alert);

        var page = Page();
        var due = Column();
        var history = Column();
        var historyKey = Array.Empty<Alert>();
        var coverageKey = "";
        var toggle = Toggle("History", _history, show =>
        {
            _history = show;
            Update();
            return true;
        });
        toggle.Margin = new Padding(24, 10, 0, 0);
        page.Controls.AddRange([Row(Heading("Timers", utc: true), toggle), due, history]);
        _refreshPage = Update;
        Update();
        return page;

        void Update()
        {
            due.Visible = !_history;
            history.Visible = _history;
            if (!_history)
            {
                RefreshInboxCoverage(due, ref coverageKey);
                return;
            }

            IEnumerable<Alert> source = _computer.Recent(AlertJournal.Keep);
            if (_computer.IsDemo) source = source.Append(DemoContractEvent()).Append(Demo<Alert>("loss-event")).Append(DemoCamp());
            var items = source.OrderByDescending(a => a.Time).Take(100).ToArray();
            if (history.Controls.Count > 0 && (_computer.IsDemo || items.SequenceEqual(historyKey))) return;
            historyKey = items;
            var focused = history.ContainsFocus ? FindFocusedRow(history)?.Name : null;
            foreach (Control child in history.Controls.Cast<Control>().ToArray()) child.Dispose();
            var card = Column(card: true);
            if (items.Length == 0) card.Controls.Add(Caption("No events"));
            foreach (var item in items)
            {
                var delivery = item.Delivery;
                card.Controls.Add(InboxRow(delivery?.Title ?? TrustFeature.InboxText(item), delivery?.Pilot,
                    EveTime.Stamp(item.Time), new(InboxEventKind(item), item.Priority >= 2 ? Theme.Warn : Theme.Dim),
                    open: () => OpenEvent(item)).Also(row => row.Name = item.Id?.ToString("N") ?? ""));
            }
            if (!_updating)
            {
                card.Scale(new SizeF(S, S));
                Theme.Apply(card);
            }
            history.Controls.Add(card);
            if (!string.IsNullOrEmpty(focused)) card.Controls.Find(focused, false).FirstOrDefault()?.Focus();
        }
    }

    private Control EventPage(Alert alert)
    {
        var page = Page();
        page.Controls.Add(Action("‹ Timers", () => ShowTimers(_history)));
        page.Controls.Add(Heading("Event", utc: true));
        var card = Column(card: true);
        var delivery = alert.Delivery;
        var time = delivery?.Deadline ?? delivery?.Observed ?? alert.Time;
        card.Controls.Add(Section(delivery?.Title ?? InboxEventKind(alert)));
        card.Controls.Add(Caption(string.Join(" · ", new[] { delivery?.Pilot, delivery?.Place, EveTime.Stamp(time) }.OfType<string>())));
        if (delivery?.Deadline is null)
        {
            var text = (FightCallText.Live(alert.RuleId) ? delivery?.Source : null) ?? TrustFeature.InboxText(alert);
            if (text != delivery?.Title) card.Controls.Add(Caption(text, color: Theme.Text));
        }
        if (AlertActionFor(alert) is { } action)
            card.Controls.Add(Action(action.Label, () => Open(action.Target)));
        if (alert.RuleId?.StartsWith("route.", StringComparison.Ordinal) == true)
            card.Controls.Add(Action("Route", ShowRoute));
        page.Controls.Add(card);
        return page;
    }

    internal void OpenEvent(Alert alert)
    {
        if (TradingTarget(alert) is { } target) OpenTradingOrder(target.Pilot, target.Order);
        else if (ContractWatchFeature.FromAlert(alert) is { } match) ShowContract(match);
        else if (alert.RuleId == "contract.first") ShowTimers();
        else if (TrustFeature.ReviewId(alert) is { } review) ShowFight(review);
        else
        {
            _timerEvent = alert;
            _contract = null;
            ShowPage("Timers");
        }
    }

    private static (long Pilot, long Order)? TradingTarget(Alert alert)
        => alert.RuleId is "market.outbid" or "market.undercut" && alert.Payload is { ValueKind: JsonValueKind.Object } payload
            && payload.TryGetProperty("pilot_id", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var pilot)
            && payload.TryGetProperty("order_id", out var o) && o.ValueKind == JsonValueKind.Number && o.TryGetInt64(out var order)
            ? (pilot, order) : null;
}
