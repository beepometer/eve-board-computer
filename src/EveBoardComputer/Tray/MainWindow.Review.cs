using System.Drawing;
using System.Windows.Forms;
using EveBoardComputer.Computer;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    private string? _reviewId;

    internal void ReviewLastFight() => ShowReview(null);
    internal void ShowPartialReviewDemo() => ShowReview("fight-partial");

    private void ShowReview(string? id)
    {
        _reviewId = id;
        ShowPage("Review");
    }

    private Control ReviewPage()
    {
        var page = Page();
        page.Controls.Add(Row(Action("‹ Inbox", () => ShowInbox(_history))));
        page.Controls.Add(Heading(_reviewId is null ? "Last fight" : "Fight review", utc: true));
        var trust = _computer.Feature<TrustFeature>();
        var pilot = Followed(Characters());
        FightReview? LoadReview() => _computer.IsDemo ? Demo<FightReview>(_reviewId switch
        {
            "loss-131000999" => "loss", "fight-partial" => "fight-partial", _ => "fight"
        })
            : _reviewId is { } id ? trust?.Review(id) : trust?.LatestReview(pilot?.CharacterId);
        var fight = LoadReview();
        var card = Column(card: true);
        page.Controls.Add(card);
        if (fight is null)
        {
            card.Controls.Add(Caption(_reviewId is null ? "No fights" : "Fight unavailable"));
            _refreshPage = () => { if (LoadReview() is not null) ShowPage("Review"); };
            return page;
        }

        card.Controls.Add(Section(string.Join(" · ", new[] { fight.Ship ?? "Unknown ship", fight.System }.OfType<string>())));
        fight = fight with { Pilot = fight.Pilot ?? Characters().FirstOrDefault(c => c.CharacterId == fight.PilotId)?.Name };
        card.Controls.Add(Caption(string.Join(" · ", new[] { fight.Pilot,
            EveTime.Stamp(fight.At), fight.KillmailOnly ? "Killmail only" : "Combat log" }.OfType<string>())));
        card.Controls.Add(Caption(fight.Outcome, color: fight.KillmailId is null ? Theme.Good : Theme.Bad));
        if (fight.Attackers is { } attackers) card.Controls.Add(Caption(attackers, color: Theme.Text));
        var killmail = long.TryParse(fight.KillmailId, out var mail) && mail > 0
            ? Action("zKillboard", () => Open($"https://zkillboard.com/kill/{mail}/")) : null;
        card.Controls.Add(ShareActions(ShareReport.Fight(fight), AssistantQuestions.Fight(fight), killmail));

        if (fight.Evidence is { } graph) page.Controls.Add(EvidenceGraph(fight, graph));

        if (fight.Estimate is not null || fight.Counterfactual is not null || fight.Change is not null || fight.Duels.Count > 0)
        {
            var estimates = Column(card: true);
            estimates.Controls.Add(Section("Estimates"));
            if (fight.Estimate is { } e)
            {
                estimates.Controls.Add(Caption(EveTime.Clock(e.At)));
                var metrics = new[] { e.Tank, e.IncomingDps is { } incoming ? $"{incoming:N0} incoming DPS" : null,
                    e.OutgoingDps is { } outgoing ? $"{outgoing:N0} outgoing DPS" : null,
                    e.TimeToHull is { } hull ? $"{hull:N0} s to hull" : null }.OfType<string>();
                estimates.Controls.Add(Caption(string.Join(" · ", metrics), color: Theme.Text));
            }
            if (fight.Counterfactual is { } estimate)
                estimates.Controls.Add(Caption(estimate.StartsWith("Estimate: ", StringComparison.Ordinal) ? estimate[10..] : estimate, color: Theme.Text));
            foreach (var duel in fight.Duels)
                estimates.Controls.Add(Caption(duel.Said, color: Theme.Text));
            if (fight.Change is { } change) estimates.Controls.Add(Caption(change, color: Theme.Text));
            page.Controls.Add(estimates);
        }

        if (!fight.KillmailOnly && fight.Timeline.Count > 0)
        {
            var timeline = Column(card: true);
            timeline.Controls.Add(Section("Timeline"));
            foreach (var moment in fight.Timeline)
            {
                var evidence = Column();
                evidence.Controls.Add(Caption(moment.Text, 470, Theme.Text));
                if (moment.Outcome is not null and not "fact")
                    evidence.Controls.Add(Caption(string.Join(" · ", new[] { moment.Outcome, moment.Evidence }.OfType<string>()), 470));
                timeline.Controls.Add(Row(Caption(EveTime.Clock(moment.At), 82)
                    .Also(l => l.MinimumSize = new Size(82, 0)), evidence));
            }
            page.Controls.Add(timeline);
        }
        return page;
    }

    private Control ShareActions(ShareReport share, AskQuestion question, Control? link = null)
    {
        var block = Column();
        var fields = Row();
        var pilot = SummaryField("Pilot", share.Pilot);
        var ship = SummaryField("Ship", share.Ship);
        var location = SummaryField("Location", share.Location);
        fields.Controls.AddRange([Caption("Include").Also(l => l.Margin = new Padding(0, 6, 10, 4)), pilot, ship, location]);
        block.Controls.Add(fields);
        string Prompt() => question.Text(share, pilot.Checked, ship.Checked, location.Checked);
        var ask = Action(question.Label, () => Copy(Prompt()));
        var preview = new ToolTip();
        block.Disposed += (_, _) => preview.Dispose();
        void RefreshPreview() => preview.SetToolTip(ask, Prompt());
        foreach (var field in new[] { pilot, ship, location })
            field.CheckedChanged += (_, _) => RefreshPreview();
        RefreshPreview();
        var actions = Row(Action("Copy summary", () => Copy(share.Text(pilot.Checked, ship.Checked, location.Checked))),
            ask);
        if (link is not null) actions.Controls.Add(link);
        block.Controls.Add(actions);
        return block;

        static CheckBox SummaryField(string label, string? value) => new()
        {
            Text = label, Enabled = value is not null, AutoSize = true, Margin = new Padding(0, 5, 10, 4)
        };

        void Copy(string value)
        {
            Clipboard.SetText(value);
            Feedback("Copied", Theme.Good);
        }
    }

}
