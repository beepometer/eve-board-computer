using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using EveBoardComputer.Computer;
using EveBoardComputer.Tools;
using EveBoardComputer.WebUi;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal sealed class FightsPage
{
    private const string Widths = "110*,126*,124*,124*,128*";
    private const string GraphName = "Logged damage by seconds since first contact";
    private readonly BoardData _data;
    private readonly Window _window;
    private readonly Action<Func<Task>> _run;
    private readonly Action<string?> _feedback;
    private readonly CancellationToken _stop;
    private readonly Control _header;
    private readonly WholeRowListBox _encounters = new() { Background = Back, Padding = new(0), BorderThickness = new(0),
        Margin = new Thickness(0, 0, 0, 10) };
    private readonly StackPanel _details = Column();
    private TrustFeature.EncounterSummary[] _observed = [];
    private EncounterRow[]? _rows;
    private string? _selected;
    private (string? Id, TrustFeature.EncounterSummary? Summary, string? Pilot)? _rendered;
    private bool _updating;
    private Action? _refreshDebrief;
    internal StackPanel View { get; }

    internal FightsPage(BoardData data, Window window, Action<Func<Task>> run, Action<string?> feedback,
        CancellationToken stop, string? reviewId)
    {
        _data = data;
        _window = window;
        _run = run;
        _feedback = feedback;
        _stop = stop;
        _selected = reviewId is null ? null : data.Review(reviewId)?.Id ?? reviewId;
        var header = Cells(Widths, new[] { "Time", "Pilot", "Ship", "System", "Outcome" }
            .Select(t => (Control)Cell(t, Small, Dim)).ToArray());
        _header = new Border { Background = Surface, Height = EncounterRow.HeaderHeight, Child = header };
        AutomationProperties.SetName(_encounters, "Encounters");
        var itemStyle = new Style(s => s.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Setter(TemplatedControl.PaddingProperty, new Thickness(0)),
                new Setter(TemplatedControl.MarginProperty, new Thickness(0)),
                new Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch)
            }
        };
        _encounters.Styles.Add(itemStyle);
        _encounters.ItemTemplate = new FuncDataTemplate<EncounterRow>((row, _) => row is null ? null : new Border
        {
            Height = EncounterRow.RowHeight, BorderBrush = Edge, BorderThickness = new Thickness(0, 0, 0, 1),
            Child = Cells(Widths, Cell(row.Time), Cell(row.Pilot), Cell(row.Ship), Cell(row.System),
                Cell(row.Outcome, Body, row.Outcome == "Ship lost" ? Bad : Ink))
        });
        _encounters.SelectionChanged += (_, _) =>
        {
            if (_updating || _encounters.SelectedItem is not EncounterRow row) return;
            _selected = row.Id;
            ShowDetails();
        };
        View = Page(FlightControls.UtcHeading("Fights"), _header, _encounters, _details);
    }

    internal void Refresh()
    {
        _observed = _data.Encounters();
        var rows = _observed.Select(row => EncounterRow.Build(row, _data.Pilots)).ToArray();
        if (_rows?.SequenceEqual(rows) != true)
        {
            var scroll = _encounters.Scroll as ScrollViewer;
            var offset = _rows is null ? null : scroll?.Offset;
            _rows = rows;
            ScrollViewer.SetVerticalScrollBarVisibility(_encounters,
                rows.Length > 3 ? ScrollBarVisibility.Visible : ScrollBarVisibility.Disabled);
            ScrollViewer.SetAllowAutoHide(_encounters, false);
            _header.Margin = new Thickness(0, 0, rows.Length > 3 ? 16 : 0, 0);
            _selected ??= rows.FirstOrDefault()?.Id;
            _header.IsVisible = _encounters.IsVisible = rows.Length > 0;
            _encounters.Height = EncounterRow.VisibleHeight(rows.Length);
            _updating = true;
            try
            {
                _encounters.ItemsSource = rows;
                _encounters.SelectedItem = rows.FirstOrDefault(row => row.Id == _selected);
                if (offset is { } previousOffset && scroll is not null) scroll.Offset = previousOffset;
                else if (_encounters.SelectedItem is { } selected) _encounters.ScrollIntoView(selected);
            }
            finally { _updating = false; }
        }
        ShowDetails();
    }

    private void ShowDetails()
    {
        var row = _observed.FirstOrDefault(r => r.Id == _selected);
        var key = (_selected, row, _rows?.FirstOrDefault(r => r.Id == _selected)?.Pilot);
        if (_rendered == key)
        {
            _refreshDebrief?.Invoke();
            return;
        }
        _rendered = key;
        _refreshDebrief = null;
        _details.Children.Clear();
        if (_selected is null || _data.Review(_selected) is not { } fight)
        {
            _details.Children.Add(Card(Caption(_selected is null ? "No encounters" : "Encounter unavailable")));
            return;
        }
        fight = fight with { Pilot = EncounterRow.PilotName(fight.PilotId, fight.Pilot, _data.Pilots) };
        var review = FightProjection.Build(fight);
        var source = Caption(review.Source, Ink);
        source.MaxWidth = 420;
        source.Margin = new Thickness(3, 0, 9, 0);
        var link = review.Killmail is not { } uri ? null : BoardControls.Action("zKillboard",
            () => _run(() => _window.Launcher.LaunchUriAsync(uri)));
        var share = new ShareActions(_window, _run, _feedback, _stop, ShareReport.Fight(fight),
            _data.Sample == "fights-share", source, link);
        _details.Children.Add(Card(share.View));
        if (fight.Evidence is { } evidence) _details.Children.Add(Evidence(fight, evidence));
        if (review.Timeline.Length > 0) _details.Children.Add(Timeline(review.Timeline));
        AddDebrief(fight, share);
        if (review.Estimates.Length > 0)
        {
            var estimates = Column(Section("Estimates"));
            foreach (var metric in review.Estimates) estimates.Children.Add(Detail(metric, Ink));
            _details.Children.Add(Card(estimates));
        }
    }

    private void AddDebrief(FightReview fight, ShareActions share)
    {
        var board = _data.Computer.Feature<AssistantBoard>();
        var meta = Caption("");
        var conclusion = Caption("", Ink);
        var ask = QuestionActions.Create(_window, _run, () =>
        {
            var fields = share.Fields;
            var id = _data.Demo ? BoardSample.FightQuestionId
                : _data.Computer.Feature<TrustFeature>()!.CreateFightShare(fight, fields);
            return AssistantQuestions.Fight(id).Text(ShareReport.Fight(fight), fields);
        }, "Copy question for a debrief", _feedback, _stop);
        ask.Margin = new Thickness(0, 4, 0, 4);
        meta.Margin = new Thickness(3, 2, 0, 4);
        conclusion.Margin = new Thickness(3, 0, 0, 3);
        var slot = Card(Section("Debrief"), meta, conclusion, ask);
        _details.Children.Add(slot);
        (bool Connected, long Revision)? previous = null;
        _refreshDebrief = Update;
        Update();

        void Update()
        {
            var key = (_data.AssistantConnected, board?.Revision ?? 0);
            if (previous == key) return;
            previous = key;
            slot.IsVisible = key.Item1 && fight.PilotId is > 0;
            if (!slot.IsVisible) return;
            var saved = _data.Demo
                ? _data.Sample == "fights-debrief" && fight.Id == BoardSample.PrimaryEncounterId
                    ? new BoardResultView(WebUiDemo.Detail<BoardResult>("assistant-debrief", _data.Now), "current") : null
                : board?.FightResults(fight).FirstOrDefault();
            meta.IsVisible = conclusion.IsVisible = saved is not null;
            ask.IsVisible = saved is null;
            meta.Text = saved is null ? "" : FightProjection.DebriefMeta(saved);
            conclusion.Text = saved?.Result.Draft.Conclusion;
        }
    }

    private static Control Evidence(FightReview fight, FightEvidence evidence)
    {
        var plot = DamageProjection.From(fight, evidence);
        var markers = Row();
        foreach (var marker in evidence.Markers.DistinctBy(m => m.Kind).OrderBy(m => DamageGraph.Key(m.Kind).Order))
        {
            var key = DamageGraph.Key(marker.Kind);
            markers.Children.Add(Legend(key.Mark, marker.Label, key.Tone));
        }
        markers.Margin = new Thickness(3, 3, 0, 4);
        var graph = new DamageGraph(plot) { Height = 116 };
        AutomationProperties.SetControlTypeOverride(graph, Avalonia.Automation.Peers.AutomationControlType.Image);
        AutomationProperties.SetName(graph, GraphName);
        return Card(Section("Logged damage"), evidence.Damage.Count == 0
            ? Caption(evidence.HasLogGap ? "Partial log" : "No damage logged")
            : Row(Legend("■", plot.Incoming, Bad), Legend("■", plot.Outgoing, Cyan)), graph, markers);
    }

    private static Control Timeline(IEnumerable<FightMomentRow> moments)
    {
        var timeline = Column(Section("Timeline"));
        foreach (var moment in moments)
        {
            var entry = Column(Detail(moment.Text, Ink));
            if (moment.Evidence is { } evidence) entry.Children.Add(Detail(evidence, Dim));
            var time = Caption(moment.Time);
            time.VerticalAlignment = VerticalAlignment.Top;
            time.Margin = new Thickness(3, 2, 0, 0);
            timeline.Children.Add(Cells("82,*", time, entry));
        }
        return Card(timeline);
    }

    private static TextBlock Detail(string text, IBrush tone)
    {
        var line = Caption(text, tone);
        line.Margin = new Thickness(0, 2, 0, 5);
        line.MaxWidth = 470;
        line.HorizontalAlignment = HorizontalAlignment.Left;
        return line;
    }

    private static Control Legend(string symbol, string text, IBrush tone)
    {
        var item = Row(Label(symbol, Small, tone), Caption(text));
        item.Spacing = 5;
        item.Margin = new Thickness(0, 0, 8, 0);
        return item;
    }

    private static Control Cell(string text, double size = Body, IBrush? tone = null)
    {
        var cell = Label(text, size, tone);
        cell.Margin = new Thickness(10, 0, 6, 0);
        cell.TextWrapping = TextWrapping.NoWrap;
        cell.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(cell, text);
        return cell;
    }
}
