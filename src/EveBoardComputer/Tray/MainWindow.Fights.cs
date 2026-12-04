using System.Drawing;
using System.Windows.Forms;
using EveBoardComputer.Computer;
using EveBoardComputer.Services.Abyss;
using EveBoardComputer.Tools;
using EveBoardComputer.WebUi;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    private const string LastAbyssRunLabel = "Last Abyss run (alpha)";
    private string? _reviewId;
    private bool _showAbyssRun;
    private bool _demoFightOverflow;

    internal void ShowLastAbyssRun()
    {
        if (!AbyssEnabled) return;
        _showAbyssRun = true;
        ShowPage("Fights");
    }

    private Control AbyssRunPage()
    {
        var page = Page();
        page.Controls.Add(Row(Action("‹ Fights", () => ShowFight(_reviewId))));
        page.Controls.Add(Heading(LastAbyssRunLabel, utc: true));
        var pilot = Followed(Characters());
        var run = _computer.IsDemo ? Demo<AbyssRunReview>("abyss-run")
            : pilot is null ? null : _abyssHistory?.LastRun(pilot.CharacterId);
        var card = Column(card: true);
        page.Controls.Add(card);
        if (run is null)
        {
            card.Controls.Add(Caption("No recorded run"));
            return page;
        }

        card.Controls.Add(Caption(EveTime.Stamp(run.ObservedAt)));
        var outcome = run.Outcome switch
        {
            "end_unobserved" => "End unobserved",
            _ => char.ToUpperInvariant(run.Outcome[0]) + run.Outcome[1..]
        };
        var weather = run.Weather is { Length: > 0 } name ? char.ToUpperInvariant(name[0]) + name[1..] : null;
        var label = string.Join(" · ", new[] { run.Tier is { } tier ? $"T{tier}" : null, weather, outcome }.OfType<string>());
        card.Controls.Add(Section(label));
        if (run.ElapsedS is { } elapsed)
            card.Controls.Add(Caption($"Elapsed · {TimeSpan.FromSeconds(elapsed).ToString(@"m\:ss")}", color: Theme.Text));
        foreach (var room in run.Rooms)
        {
            var duration = room.ElapsedS is { } seconds ? TimeSpan.FromSeconds(seconds).ToString(@"m\:ss") : "—";
            card.Controls.Add(Caption($"{(room.Room is { } number ? $"Room {number}" : "Room observed")} · {duration}", color: Theme.Text));
        }
        return page;
    }

    internal void OpenFights() => ShowFight(null);
    internal void ShowPartialReviewDemo() => ShowFight("fight-partial");

    internal void ShowFightScrollDemo()
    {
        _demoFightOverflow = true;
        ShowFight(null);
        _demoFightOverflow = false;
    }

    private void ShowFight(string? id)
    {
        _reviewId = id;
        _showAbyssRun = false;
        ShowPage("Fights");
    }

    private FightReview[] DemoFightReviews() =>
    [
        Demo<FightReview>("fight"),
        WebUiDemo.Detail<FightReview>("fight-partial", _computer.UtcNow.AddMinutes(-18)) with { System = "Vard" },
        Demo<FightReview>("loss")
    ];

    private TrustFeature.EncounterSummary[] FightEncounters(IEnumerable<FightReview> demos)
        => _computer.IsDemo ? demos.Select(f => new TrustFeature.EncounterSummary(f.Id, f.PilotId, f.Pilot,
            f.Ship, f.System, f.At, f.Outcome)).OrderByDescending(f => f.At).ToArray()
            : _computer.Feature<TrustFeature>()?.Encounters() ?? [];

    private Control FightsPage()
    {
        var page = Page();
        var heading = Row(Heading("Fights", utc: true));
        if (AbyssEnabled)
            heading.Controls.Add(Action(LastAbyssRunLabel, ShowLastAbyssRun).Also(b => b.Margin = new Padding(16, 1, 0, 0)));
        page.Controls.Add(heading);
        var trust = _computer.Feature<TrustFeature>();
        var characters = Characters();
        var demos = _computer.IsDemo ? DemoFightReviews() : [];
        if (_computer.IsDemo && _demoFightOverflow)
        {
            var encounter = demos[^1];
            demos = [.. demos,
                encounter with { Id = "fight-dal", System = "Dal", At = encounter.At.AddHours(-1) },
                encounter with { Id = "fight-siseide", System = "Siseide", At = encounter.At.AddHours(-2) }];
        }
        FightReview? Load(string id) => _computer.IsDemo ? demos.FirstOrDefault(f => f.Id == id) : trust?.Review(id);
        string PilotName(long? id, string? name) => name ?? characters.FirstOrDefault(c => c.CharacterId == id)?.Name ?? "—";

        var encounters = ReadOnlyGrid(rowHeight: 25);
        encounters.AccessibleName = "Encounters";
        encounters.Dock = DockStyle.None;
        encounters.Width = PageWidth;
        encounters.Margin = new Padding(0, 0, 0, 10);
        encounters.ScrollBars = ScrollBars.Vertical;
        encounters.DefaultCellStyle.ForeColor = encounters.DefaultCellStyle.SelectionForeColor = Theme.Text;
        encounters.DefaultCellStyle.Font = Theme.Body;
        encounters.DefaultCellStyle.Padding = new Padding(Px(6), 0, Px(6), 0);
        AddGridColumn(encounters, "Time", 110);
        AddGridColumn(encounters, "Pilot", 126);
        AddGridColumn(encounters, "Ship", 124);
        AddGridColumn(encounters, "System", 124);
        AddGridColumn(encounters, "Outcome", 128);
        var details = Column();
        page.Controls.AddRange([encounters, details]);

        var board = _computer.Feature<AssistantBoard>();
        var previous = Array.Empty<TrustFeature.EncounterSummary>();
        var rebuilding = false;
        if (_reviewId is { } requested && Load(requested) is { } linked) _reviewId = linked.Id;
        TrustFeature.EncounterSummary? rendered = null;
        string? renderedId = null;
        Action? refreshDebrief = null;
        var initialized = false;
        encounters.SelectionChanged += (_, _) =>
        {
            if (rebuilding || encounters.SelectedRows.Count == 0
                || encounters.SelectedRows[0].Tag is not TrustFeature.EncounterSummary row) return;
            _reviewId = row.Id;
            RenderDetails(row.Id, row);
        };
        _refreshPage = Update;
        return page;

        void Update()
        {
            var rows = FightEncounters(demos);
            var visibleRows = Math.Min(rows.Length, 3);
            encounters.Height = encounters.ColumnHeadersHeight + encounters.RowTemplate.Height * visibleRows;
            if (initialized && rows.SequenceEqual(previous))
            {
                var selected = _reviewId ?? rows.FirstOrDefault()?.Id;
                RenderDetails(selected, rows.FirstOrDefault(row => row.Id == selected));
                return;
            }
            initialized = true;
            previous = rows;
            var id = _reviewId ?? rows.FirstOrDefault()?.Id;
            encounters.Visible = rows.Length > 0;
            rebuilding = true;
            encounters.SuspendLayout();
            try
            {
                encounters.Rows.Clear();
                DataGridViewRow? selected = null;
                foreach (var row in rows)
                {
                    var item = AddGridRow(encounters, EveTime.Stamp(row.At), PilotName(row.PilotId, row.Pilot),
                        row.Ship ?? "—", row.System ?? "—", row.Outcome);
                    item.Tag = row;
                    if (row.Outcome == "Ship lost")
                        item.Cells[4].Style.ForeColor = item.Cells[4].Style.SelectionForeColor = Theme.Bad;
                    if (row.Id == id) selected = item;
                }
                encounters.CurrentCell = selected?.Cells[0];
                encounters.ClearSelection();
                if (selected is not null) selected.Selected = true;
            }
            finally
            {
                encounters.ResumeLayout();
                rebuilding = false;
            }
            RenderDetails(id, rows.FirstOrDefault(row => row.Id == id));
        }

        void RenderDetails(string? id, TrustFeature.EncounterSummary? row)
        {
            if (renderedId == id && rendered == row && details.Controls.Count > 0)
            {
                refreshDebrief?.Invoke();
                return;
            }
            refreshDebrief = null;
            renderedId = id;
            rendered = row;
            details.SuspendLayout();
            foreach (Control child in details.Controls.Cast<Control>().ToArray()) child.Dispose();
            if (id is not null && Load(id) is { } fight)
                refreshDebrief = AddFightDetails(details, fight with { Pilot = PilotName(fight.PilotId, fight.Pilot) }, board);
            else
                details.Controls.Add(Column(card: true).Also(card => card.Controls.Add(Caption(id is null ? "No encounters" : "Encounter unavailable"))));
            foreach (Control child in details.Controls)
            {
                child.Scale(new SizeF(S, S));
                Theme.Apply(child);
            }
            details.ResumeLayout();
        }
    }

    private Action AddFightDetails(FlowLayoutPanel details, FightReview fight, AssistantBoard? board)
    {
        var card = Column(card: true);
        details.Controls.Add(card);
        var firstContact = fight.Evidence?.Start ?? fight.Start;
        var source = fight.KillmailOnly ? "Killmail only" : "Combat log";
        var stamp = EveTime.PreciseStamp(firstContact ?? fight.At);
        var evidenceSource = Caption(string.Join(" · ", new[] { source, stamp, fight.Attackers }.OfType<string>()), 380, Theme.Text);
        evidenceSource.Margin = new Padding(0, 10, 15, 0);
        var killmail = long.TryParse(fight.KillmailId, out var mail) && mail > 0
            ? Action("zKillboard", () => Open($"https://zkillboard.com/kill/{mail}/")) : null;
        var report = ShareReport.Fight(fight);
        var fields = FightShareFields.None;
        card.Controls.Add(ShareActions(report, link: killmail, changeFields: value => fields = value, source: evidenceSource));

        if (fight.Evidence is { } graph) details.Controls.Add(EvidenceGraph(fight, graph));
        if (fight.Timeline.Count > 0)
        {
            var timeline = Column(card: true);
            timeline.Controls.Add(Section("Timeline"));
            foreach (var moment in fight.Timeline)
            {
                var evidence = Column();
                evidence.Controls.Add(Caption(moment.Text, 470, Theme.Text));
                if (moment.Outcome is not null and not "fact")
                    evidence.Controls.Add(Caption(string.Join(" · ", new[] { moment.Outcome, moment.Evidence }.OfType<string>()), 470));
                timeline.Controls.Add(Row(Caption(FightMoment(firstContact, moment.At), 82)
                    .Also(l => l.MinimumSize = new Size(82, 0)), evidence));
            }
            details.Controls.Add(timeline);
        }
        var refreshDebrief = AddDebriefSlot(details, fight, board, () => fields);
        if (fight.Estimate is not null || fight.Counterfactual is not null || fight.Change is not null || fight.Duels.Count > 0)
        {
            var estimates = Column(card: true);
            estimates.Controls.Add(Section("Estimates"));
            if (fight.Estimate is { } e)
            {
                var metrics = new[] { e.Tank, e.IncomingDps is { } incoming ? $"{incoming:N0} incoming DPS" : null,
                    e.OutgoingDps is { } outgoing ? $"{outgoing:N0} outgoing DPS" : null,
                    e.TimeToHull is { } hull ? $"{hull:N0} s to hull" : null }.OfType<string>();
                if (metrics.Any()) AddMetrics(metrics.Prepend(FightMoment(firstContact, e.At)));
                AddMetrics(new[] { e.GrazedPercent is { } grazed ? $"{grazed}% weak hits" : null,
                    e.MissedPercent is { } missed ? $"{missed}% missed" : null,
                    e.Application == "tracking" ? "Tracking limited" : e.RangeKm is { } km ? $"~{km:0.#} km ({e.Application})" : null }.OfType<string>());
                AddMetrics(new[] { e.CapEmptySeconds is { } cap ? $"{cap:0} s to empty" : null,
                    e.NeutralizedGj is { } neuted ? $"{neuted:N0} GJ neutralized" : null }.OfType<string>());
                AddMetrics(new[] { e.NpcCounts, e.NpcDamage }.OfType<string>());

                void AddMetrics(IEnumerable<string> values)
                {
                    var text = string.Join(" · ", values);
                    if (text.Length > 0) estimates.Controls.Add(Caption(text, 470, Theme.Text));
                }
            }
            if (fight.Counterfactual is { } estimate)
                estimates.Controls.Add(Caption(estimate.StartsWith("Estimate: ", StringComparison.Ordinal) ? estimate[10..] : estimate, color: Theme.Text));
            foreach (var duel in fight.Duels)
                estimates.Controls.Add(Caption(duel.Said, color: Theme.Text));
            if (fight.Change is { } change) estimates.Controls.Add(Caption(change, color: Theme.Text));
            details.Controls.Add(estimates);
        }
        return refreshDebrief;
    }

    private static string FightMoment(DateTime? start, DateTime at) => start is { } first
        ? EveTime.ElapsedSeconds(first, at) : EveTime.Clock(at);

    private Action AddDebriefSlot(FlowLayoutPanel details, FightReview fight, AssistantBoard? board,
        Func<FightShareFields> fields)
    {
        var slot = Column(card: true);
        var title = Section("Debrief");
        var meta = Caption("");
        var conclusion = Caption("", color: Theme.Text);
        var demoShare = Guid.NewGuid();
        var ask = AskActions(() =>
        {
            var selected = fields();
            var id = _computer.Feature<TrustFeature>()?.CreateFightShare(fight, selected) ?? demoShare;
            return AssistantQuestions.Fight(id).Text(ShareReport.Fight(fight), selected);
        }, "Copy question for a debrief");
        slot.Controls.AddRange([title, meta, conclusion, ask]);
        details.Controls.Add(slot);
        (bool Connected, long Revision)? last = null;
        Update();
        return Update;

        void Update()
        {
            var key = (HasAssistant(), board?.Revision ?? 0);
            if (key == last) return;
            last = key;
            var show = key.Item1 && fight.PilotId is > 0;
            slot.Visible = show;
            if (!show) return;
            BoardResultView? saved = null;
            if (_computer.IsDemo)
            {
                if (DemoAssistant == AssistantDemo.Saved && fight.Id == Demo<FightReview>("fight").Id)
                    saved = new(Demo<BoardResult>("assistant-debrief"), "current");
            }
            else
                saved = board?.FightResults(fight).FirstOrDefault();
            meta.Text = saved is null ? "" : string.Join(" · ", new[]
            {
                saved.Result.Actor, EveTime.Stamp(saved.Result.SavedAt.UtcDateTime), saved.Label
            }.OfType<string>());
            conclusion.Text = saved?.Result.Draft.Conclusion ?? "";
            meta.Visible = conclusion.Visible = saved is not null;
            ask.Visible = saved is null;
        }
    }

    private Control ShareActions(ShareReport share, Control? ask = null, Control? link = null,
        Action<FightShareFields>? changeFields = null, Control? source = null)
    {
        var block = Column();
        var options = Column();
        options.Visible = false;
        var toggle = ActionButton("Share");
        toggle.Name = "share";
        toggle.Click += (_, _) =>
        {
            options.Visible = !options.Visible;
            toggle.Text = options.Visible ? "Close" : "Share";
        };
        var tools = Row();
        if (source is not null) tools.Controls.Add(source);
        tools.Controls.Add(toggle);
        if (ask is not null) tools.Controls.Add(ask);
        if (link is not null) tools.Controls.Add(link);
        block.Controls.Add(tools);
        var pilot = SummaryField("Pilot", share.Pilot);
        var ship = SummaryField("Ship", share.Ship);
        var location = SummaryField("Location", share.Location);
        foreach (var field in new[] { pilot, ship, location })
            field.CheckedChanged += (_, _) => changeFields?.Invoke(
                (pilot.Checked ? FightShareFields.Pilot : 0) | (ship.Checked ? FightShareFields.Ship : 0)
                | (location.Checked ? FightShareFields.Location : 0));
        options.Controls.Add(Row(Caption("Include").Also(l => l.Margin = new Padding(0, 7, 10, 0)), pilot, ship, location));
        options.Controls.Add(Action("Copy summary",
            () => CopyAssistantText(share.Text(pilot.Checked, ship.Checked, location.Checked))));
        block.Controls.Add(options);
        return block;

        static CheckBox SummaryField(string label, string? value) => new()
        {
            Text = label, Enabled = value is not null, AutoSize = true, Margin = new Padding(0, 5, 10, 4)
        };

    }
}
