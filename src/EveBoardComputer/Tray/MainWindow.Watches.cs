using System.Drawing;
using System.Windows.Forms;
using EveBoardComputer.Computer;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    private WatchRuleView[] _demoWatches = [];

    private void ShowAssistantWatchDemo(string? state)
    {
        _demoWatches = state is not null && Demo<WatchRuleView>("assistant-watch") is { } rule
            ? [rule with { State = state, LastMatch = state == "proposed" ? null : rule.LastMatch }] : [];
    }

    private Control AssistantWatchCards(long pilotId)
    {
        var cards = Column();
        cards.Visible = false;
        WatchRuleView[] drawn = [];
        _refreshPage += () =>
        {
            var rules = _computer.IsDemo ? _demoWatches : _computer.Summary.Active
                ? _computer.Feature<AssistantWatches>()?.Views(pilotId) ?? [] : [];
            if (drawn.SequenceEqual(rules)) return;
            drawn = rules;
            cards.SuspendLayout();
            foreach (var previous in cards.Controls.Cast<Control>().ToArray()) previous.Dispose();
            foreach (var rule in rules) cards.Controls.Add(Card(rule));
            cards.Visible = rules.Length > 0;
            cards.ResumeLayout();
        };
        return cards;

        Control Card(WatchRuleView rule)
        {
            var card = Column(card: true);
            var status = rule.State switch
            {
                "proposed" => "Proposed", "armed" => "Armed", "paused" => "Paused", _ => "Waiting"
            };
            var tone = rule.State == "armed" ? Theme.Good : rule.State == "proposed" ? Theme.Cyan : Theme.Warn;
            var delivery = rule.Delivery switch { "both" => "Desktop + Phone", "phone" => "Phone", _ => "Desktop" };
            var title = Section($"Fresh camp · ≤ {AssistantWatches.JumpLabel(rule.MaxJumps)}");
            card.Controls.Add(Row(title, Caption(status, color: tone).Also(l => l.Margin = new Padding(12, 6, 0, 0))));
            card.Controls.Add(Caption($"{rule.Pilot} → {rule.Destination} · {rule.Actor}"));
            card.Controls.Add(Caption($"{delivery} · Trip end or {EveTime.Stamp(rule.ExpiresAt)} UTC"));
            if (rule.LastMatch is { } hit)
                card.Controls.Add(Caption($"{hit.Title} · {hit.Place} · {hit.Source} · {EveTime.Stamp(hit.EvidenceAt)} UTC",
                    color: Theme.Text));
            card.Controls.Add(rule.State switch
            {
                "proposed" => Row(Change("Arm", "armed", primary: true), Change("Dismiss", "dismissed")),
                "paused" => Row(Change("Resume", "armed")),
                _ => Row(Change("Pause", "paused"))
            });
            card.Scale(new SizeF(S, S));
            Theme.Apply(card);
            return card;

            Button Change(string label, string next, bool primary = false)
            {
                var button = ActionButton(label, primary: primary);
                button.AccessibleName = $"{label} fresh camp watch within {AssistantWatches.JumpLabel(rule.MaxJumps)} for {rule.Pilot}";
                button.Click += (_, _) =>
                {
                    if (_computer.IsDemo) return;
                    using var owner = _computer.Settings.Ownership.TryEnter();
                    if (owner is null || _computer.Feature<AssistantWatches>() is not { } watches)
                    {
                        Feedback("Watch unavailable", Theme.Warn);
                        return;
                    }
                    try { watches.SetState(pilotId, rule.Id, rule.State == "waiting" ? "armed" : rule.State, next); }
                    catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or TimeoutException)
                    {
                        Feedback("Watch unavailable", Theme.Warn);
                    }
                    _refreshPage?.Invoke();
                };
                return button;
            }
        }
    }
}
