using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using EveBoardComputer.Computer;
using EveBoardComputer.Tools;
using EveBoardComputer.WebUi;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal sealed class FightsPage(BoardData data, Window window, Action<Func<Task>> run)
{
    internal StackPanel View { get; } = Page();
    private TrustFeature.EncounterSummary[]? _previous;
    private string? _selected = data.Sample == "fights-partial" ? "fight-partial" : null;
    internal void Refresh()
    {
        var rows = data.Encounters();
        if (data.Sample == "fights-killmail" && _previous is null && _selected is null) _selected = rows.Last().Id;
        if (data.Sample == "fights-scroll" && rows.Length > 0)
        {
            var loss = rows[^1];
            rows = [..rows, loss with { Id = "fight-dal", System = "Dal", At = loss.At.AddHours(-1) },
                loss with { Id = "fight-siseide", System = "Siseide", At = loss.At.AddHours(-2) }];
        }
        if (_previous?.SequenceEqual(rows) == true) return;
        _previous = rows;
        View.Children.Clear();
        View.Children.Add(Heading("Fights", true));
        if (rows.Length == 0) { View.Children.Add(Card(Caption("No encounters"))); return; }
        _selected ??= rows[0].Id;
        const string widths = "110*,126*,124*,124*,128*";
        var header = Cells(widths, new[] { "Time", "Pilot", "Ship", "System", "Outcome" }
            .Select(t => (Control)Label(t, Small, Dim)).ToArray());
        View.Children.Add(new Border { Background = Surface, Height = 32, Padding = new Thickness(10, 0), Child = header });
        var list = Column();
        foreach (var row in rows)
        {
            var button = BoardControls.Action(row.Outcome, () => { _selected = row.Id; _previous = null; Refresh(); }, height: 25);
            button.Content = Cells(widths, Label(EveTime.Stamp(row.At)), Label(row.Pilot ?? "—"), Label(row.Ship ?? "—"),
                Label(row.System ?? "—"), Label(row.Outcome, Body, row.Outcome == "Ship lost" ? Bad : Ink));
            button.Background = row.Id == _selected ? Selected : Back;
            button.Padding = new Thickness(8, 0);
            button.BorderThickness = new Thickness(0, 0, 0, 1);
            button.HorizontalAlignment = HorizontalAlignment.Stretch; button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            list.Children.Add(button);
        }
        View.Children.Add(new ScrollViewer { Content = list, MaxHeight = 75, Margin = new Thickness(0, 0, 0, 10) });
        if (data.Review(_selected) is not { } fight) { View.Children.Add(Card(Caption("Encounter unavailable"))); return; }
        var first = fight.Evidence?.Start ?? fight.Start;
        var source = string.Join(" · ", new[] { fight.KillmailOnly ? "Killmail only" : "Combat log",
            EveTime.PreciseStamp(first ?? fight.At), fight.Attackers }.OfType<string>());
        var options = Column();
        var share = BoardControls.Action("Share", null);
        share.IsEnabled = true;
        share.Click += (_, _) => { options.IsVisible = !options.IsVisible; share.Content = options.IsVisible ? "Close" : "Share"; };
        var report = ShareReport.Fight(fight);
        var pilot = Toggle("Pilot", false, _ => { });
        var ship = Toggle("Ship", false, _ => { });
        var location = Toggle("Location", false, _ => { });
        options.Children.Add(Row(Caption("Include"), pilot, ship, location));
        options.Children.Add(BoardControls.Action("Copy summary", () => run(() => window.Clipboard!.SetTextAsync(
            report.Text(pilot.IsChecked == true, ship.IsChecked == true, location.IsChecked == true)))));
        options.IsVisible = data.Sample == "fights-share";
        if (options.IsVisible) share.Content = "Close";
        var sourceRow = Row(Caption(source, Ink), share);
        if (long.TryParse(fight.KillmailId, out var killmailId) && killmailId > 0)
            sourceRow.Children.Add(BoardControls.Action("zKillboard", () => run(() =>
                window.Launcher.LaunchUriAsync(new Uri($"https://zkillboard.com/kill/{killmailId}/")))));
        sourceRow.Margin = new Thickness(0, 4, 0, 4);
        View.Children.Add(Card(sourceRow, options));
        if (fight.Evidence is { } evidence)
        {
            var plot = DamageProjection.From(fight, evidence);
            var markers = Row();
            foreach (var marker in evidence.Markers.DistinctBy(m => m.Kind).OrderBy(m => DamageGraph.Key(m.Kind).Order))
            {
                var key = DamageGraph.Key(marker.Kind);
                markers.Children.Add(Row(Label(key.Mark, Small, key.Tone), Caption(marker.Label)));
            }
            markers.Margin = new Thickness(0, 4, 0, 3);
            var graph = new DamageGraph(plot) { Height = 116 };
            Avalonia.Automation.AutomationProperties.SetName(graph, "Logged damage by seconds since first contact");
            View.Children.Add(Card(Section("Logged damage"), evidence.Damage.Count == 0
                ? Caption(evidence.HasLogGap ? "Partial log" : "No damage logged")
                : Row(Label("■", Body, Bad), Caption(plot.Incoming), Label("■", Body, Cyan), Caption(plot.Outgoing)), graph, markers));
        }
        if (fight.Timeline.Count > 0)
        {
            var timeline = Column(Section("Timeline"));
            foreach (var moment in fight.Timeline)
            {
                var entry = Column(Caption(moment.Text, Ink));
                if (moment.Outcome is not null and not "fact")
                {
                    var evidenceText = Caption(string.Join(" · ", new[] { moment.Outcome, moment.Evidence }.OfType<string>()));
                    evidenceText.Margin = new Thickness(0, 5, 0, 0);
                    entry.Children.Add(evidenceText);
                }
                var line = Cells("82,*", Caption(first is { } at ? EveTime.ElapsedSeconds(at, moment.At) : EveTime.Clock(moment.At)), entry);
                line.Margin = new Thickness(0, 4, 0, 6);
                timeline.Children.Add(line);
            }
            View.Children.Add(Card(timeline));
        }
        if (data.AssistantConnected && fight.PilotId is > 0)
        {
            var saved = data.Demo ? data.Sample == "fights-debrief" ? WebUiDemo.Detail<BoardResult>("assistant-debrief", data.Now) : null
                : data.Computer.Feature<AssistantBoard>()?.FightResults(fight).FirstOrDefault()?.Result;
            var debrief = Column(Section("Debrief"));
            if (saved is null) debrief.Children.Add(QuestionActions.Create(window, run, () =>
            {
                var fields = (pilot.IsChecked == true ? FightShareFields.Pilot : 0) | (ship.IsChecked == true ? FightShareFields.Ship : 0)
                    | (location.IsChecked == true ? FightShareFields.Location : 0);
                var id = data.Demo ? Guid.Empty : data.Computer.Feature<TrustFeature>()!.CreateFightShare(fight, fields);
                return AssistantQuestions.Fight(id).Text(report, fields);
            }));
            else
            {
                debrief.Children.Add(Caption($"{saved.Actor} · {EveTime.Stamp(saved.SavedAt.UtcDateTime)}"));
                debrief.Children.Add(Caption(saved.Draft.Conclusion, Ink));
            }
            View.Children.Add(Card(debrief));
        }
        if (fight.Estimate is not null || fight.Counterfactual is not null || fight.Change is not null || fight.Duels.Count > 0)
        {
            var estimates = Column(Section("Estimates"));
            if (fight.Estimate is { } est)
            {
                var metrics = new[] { first is { } start ? EveTime.ElapsedSeconds(start, est.At) : EveTime.Clock(est.At),
                    est.Tank, est.IncomingDps is { } inc ? $"{inc:N0} incoming DPS" : null,
                    est.OutgoingDps is { } outgoing ? $"{outgoing:N0} outgoing DPS" : null,
                    est.TimeToHull is { } hull ? $"{hull:N0} s to hull" : null };
                Add(metrics);
                Add([est.GrazedPercent is { } g ? $"{g}% weak hits" : null, est.MissedPercent is { } m ? $"{m}% missed" : null,
                    est.Application == "tracking" ? "Tracking limited" : est.RangeKm is { } km ? $"~{km:0.#} km ({est.Application})" : null]);
                Add([est.CapEmptySeconds is { } cap ? $"{cap:0} s to empty" : null, est.NeutralizedGj is { } gj ? $"{gj:N0} GJ neutralized" : null]);
                Add([est.NpcCounts, est.NpcDamage]);
                void Add(IEnumerable<string?> parts)
                {
                    var text = string.Join(" · ", parts.OfType<string>());
                    if (text.Length == 0) return;
                    var line = Caption(text, Ink); line.MaxWidth = 470; line.HorizontalAlignment = HorizontalAlignment.Left;
                    line.Margin = new Thickness(0, 2, 0, 5); estimates.Children.Add(line);
                }
            }
            if (fight.Counterfactual is { } counter) estimates.Children.Add(Caption(counter.StartsWith("Estimate: ") ? counter[10..] : counter, Ink));
            foreach (var duel in fight.Duels) estimates.Children.Add(Caption(duel.Said, Ink));
            if (fight.Change is { } change) estimates.Children.Add(Caption(change, Ink));
            View.Children.Add(Card(estimates));
        }
    }
}
