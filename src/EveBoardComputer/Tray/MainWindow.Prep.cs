using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using EveBoardComputer.WebUi;
using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    private static readonly ScanMemory.Scope DemoScanScope = new(1, 30002544);
    private string _missionName = "";
    private int _missionLevel;
    private bool _missionFilters;
    private string _missionFaction = "";
    private List<string> _missionTitles = [];
    private MissionPlan.Plan? _missionPreview;
    private long? _missionPilot;

    private Control ScansPage()
    {
        var page = Page();
        var context = Caption("");
        var analyze = Action("Analyze clipboard", AnalyzeClipboard, primary: true);
        var cards = Column();
        var listener = Toggle("Watch EVE clipboard", _computer.Config.ClipboardIntel, value => Set(c => c.ClipboardIntel = value));
        listener.Margin = new Padding(12, 12, 0, 0);
        page.Controls.AddRange([Heading("Scans", utc: true), context, Row(analyze, listener), cards]);

        (ScanMemory.Scope? Scope, long Revision, bool Assistant)? snapshot = null;
        _refreshPage = () =>
        {
            var fix = _computer.FollowedPilot;
            var scope = _computer.IsDemo ? DemoScanScope : ScanMemory.Scope.For(fix);
            context.Text = _computer.IsDemo ? "Demo Pilot · Amamake"
                : fix.Who is null ? "No pilot"
                : $"{fix.Who.Name} · {fix.SystemName ?? "Unknown system"}";
            analyze.Enabled = _computer.IsDemo || _clipboard is not null;
            var key = (scope, _computer.Scans.Revision(scope), HasAssistant());
            if (snapshot == key) return;
            snapshot = key;
            cards.SuspendLayout();
            foreach (Control old in cards.Controls.Cast<Control>().ToArray()) old.Dispose();
            var scans = _computer.Scans.Results(scope);
            foreach (var kind in new[] { "Local", "D-scan", "Probe" })
            {
                var card = Column(card: true);
                card.Name = $"scan-{kind}";
                var title = Section(kind);
                card.Controls.Add(title);
                if (scans.FirstOrDefault(s => s.Kind == kind) is { } scan)
                {
                    if (scan.Warning) title.ForeColor = Theme.Warn;
                    var details = new[] { EveTime.Stamp(scan.At), scan.Summary }.OfType<string>();
                    card.Controls.Add(Caption(string.Join(" · ", details)));
                    foreach (var finding in scan.Findings)
                        card.Controls.Add(Caption(finding, color: Theme.Text).Also(l => l.Margin = new Padding(0, 2, 0, 2)));
                    if (scan.HullCounts.Count > 0)
                        card.Controls.Add(Caption(string.Join(" · ", scan.HullCounts), color: Theme.Text));
                    var share = scan.Share();
                    var ask = key.Item3 && scan.Previous is not null
                        ? AskActions(() => AssistantQuestions.Scan(scan).Text(share), "Copy question about these scans") : null;
                    card.Controls.Add(ShareActions(share, ask));
                }
                else card.Controls.Add(Caption("No capture"));
                card.Scale(new SizeF(S, S));
                cards.Controls.Add(card);
            }
            Theme.Apply(cards);
            cards.ResumeLayout();
        };
        return page;
    }

    internal void AnalyzeClipboard()
    {
        if (_page != "Scans") ShowPage("Scans");
        if (_clipboard is null) return;
        Feedback(_clipboard.AnalyzeClipboard(), Theme.Warn);
        _refreshPage?.Invoke();
    }

    private Control MissionPage()
    {
        var page = Page();
        var pilot = Followed(Characters());
        page.Controls.Add(Row(Heading("Mission"), Action("‹ Route", ShowRoute)
            .Also(b => b.Margin = new Padding(16, 1, 0, 0))));
        if (pilot is null)
        {
            page.Controls.Add(Action("Connect EVE", LoginAsync, primary: true));
            return page;
        }

        if (_missionPilot != pilot.CharacterId)
        {
            _missionPilot = pilot.CharacterId;
            _missionName = _missionFaction = "";
            _missionLevel = 0;
            _missionFilters = false;
            _missionTitles = [];
            _missionPreview = null;
        }

        var tracked = _computer.ForCharacter(null, fix => _computer.IsDemo || fix.Who?.CharacterId == pilot.CharacterId
            ? _computer.Fight.TrackedMission() : null);
        if (tracked is not null)
        {
            var card = MissionCard(tracked.Title, tracked.Next);
            var advance = Action("Mark triggered", () => UpdateTracking(advance: true), primary: true);
            advance.Visible = tracked.Next is not null;
            card.Controls.Add(Row(advance, Action("Stop tracking", () => UpdateTracking(advance: false))));
            page.Controls.Add(card);
            return page;
        }

        var service = _services.GetRequiredService<MissionService>();
        var lookup = Column(card: true);
        var name = Input("Mission name", _missionName, 302);
        var faction = Input("Faction (optional)", _missionFaction, 182);
        var level = new ComboBox
        {
            AccessibleName = "Mission level", DropDownStyle = ComboBoxStyle.DropDownList, Width = 112,
            Margin = new Padding(0, 8, 8, 4)
        };
        level.Items.AddRange(["Any level", "Level 1", "Level 2", "Level 3", "Level 4", "Level 5"]);
        level.SelectedIndex = _missionLevel;
        var search = Action("Find", SearchAsync, primary: true);
        search.Enabled = !string.IsNullOrWhiteSpace(name.Text);
        name.TextChanged += (_, _) => search.Enabled = !string.IsNullOrWhiteSpace(name.Text);
        var filters = Row(level, faction);
        filters.Visible = _missionFilters;
        var filterToggle = Toggle("Filters", _missionFilters, show =>
        {
            filters.Visible = _missionFilters = show;
            return true;
        });
        filterToggle.Margin = new Padding(12, 11, 0, 0);
        lookup.Controls.AddRange([Row(name, search, filterToggle), filters]);
        if (_missionPreview is null) page.Controls.Add(lookup);
        else lookup.Dispose();

        if (_missionTitles.Count > 0 && _missionPreview is null)
        {
            var variants = Column(card: true);
            variants.Controls.Add(Section("Variants"));
            var picker = new ComboBox
            {
                AccessibleName = "Mission variant", DropDownStyle = ComboBoxStyle.DropDownList, Width = 560,
                Margin = new Padding(0, 4, 0, 6)
            };
            picker.Items.AddRange(_missionTitles.ToArray());
            var preview = Action("Preview", async () =>
            {
                if (picker.SelectedItem is not string title) return;
                if (await LoadAsync(async ct =>
                {
                    var plan = await service.PreviewAsync(title, _missionLevel, _missionFaction, ct);
                    if (!page.IsDisposed) _missionPreview = plan;
                }))
                    ShowMission();
            });
            preview.Enabled = false;
            picker.SelectedIndexChanged += (_, _) => preview.Enabled = picker.SelectedItem is string;
            if (_computer.IsDemo) picker.SelectedIndex = 0;
            variants.Controls.AddRange([picker, preview]);
            page.Controls.Add(variants);
        }

        if (_missionPreview is { } plan)
        {
            var waves = MissionService.Waves(plan);
            var next = FightState.NextTrigger(waves);
            var preview = MissionCard(plan.Title, next, "No documented trigger");
            var choose = Action("Variants", () => { _missionPreview = null; ShowMission(); });
            var source = Action("EVE University ↗", () => Open(plan.Url));
            var track = Action("Track mission", async () =>
            {
                if (!_computer.Summary.Active)
                {
                    Feedback("Inactive instance", Theme.Warn);
                    return;
                }

                page.Enabled = false;
                var result = await service.TryArmAsync(plan.Title, waves, _lifetime.Token, pilot.CharacterId);
                if (page.IsDisposed) return;
                page.Enabled = true;
                if (result.Armed == true)
                {
                    _missionPreview = null;
                    _missionTitles = [];
                    ShowMission();
                }
                else Feedback(result.Armed is null ? "Check tracking status" : "Tracking unavailable", Theme.Warn);
            }, primary: true);
            track.Visible = next is not null;
            preview.Controls.Add(Row(track, choose, source));
            page.Controls.Add(preview);
        }
        return page;

        async Task SearchAsync()
        {
            _missionName = name.Text.Trim();
            _missionLevel = level.SelectedIndex;
            _missionFaction = faction.Text.Trim();
            if (await LoadAsync(async ct =>
            {
                var titles = await service.FindAsync(_missionName, _missionLevel, _missionFaction, ct);
                if (page.IsDisposed) return;
                _missionTitles = titles;
                _missionPreview = null;
            }))
            {
                ShowMission();
                if (_missionTitles.Count == 0) Feedback("No variants found", Theme.Warn);
            }
        }

        async Task<bool> LoadAsync(Func<CancellationToken, Task> work)
        {
            page.Enabled = false;
            Feedback("Loading…");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                await work(timeout.Token);
                return !page.IsDisposed;
            }
            catch (ArgumentException ex)
            {
                if (!page.IsDisposed) Feedback(ex.Message, Theme.Warn);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
            {
                if (!page.IsDisposed) Feedback("Mission lookup unavailable", Theme.Warn);
            }
            finally
            {
                if (!page.IsDisposed) page.Enabled = true;
            }
            return false;
        }

        void UpdateTracking(bool advance)
        {
            if (tracked is null) return;
            try
            {
                var changed = _computer.ForCharacter(pilot.CharacterId, _ => _computer.Summary.Active &&
                    (advance ? _computer.Fight.AdvanceMission(tracked.Revision) : _computer.Fight.StopMission(tracked.Revision)));
                ShowMission();
                if (!changed) Feedback("Tracking changed", Theme.Warn);
            }
            catch (EngineCharacterMismatchException)
            {
                ShowMission();
                Feedback("Followed pilot changed", Theme.Warn);
            }
        }
    }

    private static FlowLayoutPanel MissionCard(string title, FightState.MissionTrigger? trigger, string empty = "Triggers complete")
    {
        var card = Column(card: true);
        card.Controls.Add(Section(title).Also(l => l.MaximumSize = new Size(PageWidth - 40, 0)));
        if (trigger is null)
        {
            card.Controls.Add(Caption(empty));
            return card;
        }
        card.Controls.Add(Caption(string.Join(" · ", new[] { trigger.Pocket, trigger.Wave }.OfType<string>())));
        card.Controls.Add(Caption(trigger.Trigger, color: Theme.Warn));
        if (trigger.Effect is { } effect) card.Controls.Add(Caption(effect));
        return card;
    }

    private Control FlightMissionCard(long pilotId)
    {
        var card = Column(card: true);
        var title = Caption("");
        var trigger = Section("").Also(l =>
        {
            l.MaximumSize = new Size(PageWidth - 40, 0);
            l.ForeColor = Theme.Warn;
        });
        var detail = Caption("");
        card.Controls.AddRange([title, trigger, detail, Action("Mission", ShowMission)]);
        _refreshPage += () =>
        {
            var tracking = _computer.ForCharacter(null, fix => _computer.IsDemo
                ? _computer.Fight.TrackedMission()
                : fix.Who?.CharacterId == pilotId ? _computer.FlightMission(fix) : null);
            card.Visible = tracking?.Next is not null;
            if (tracking?.Next is not { } next) return;
            title.Text = tracking.Title;
            trigger.Text = next.Trigger;
            detail.Text = string.Join(" · ", new[] { next.Pocket, next.Wave, next.Effect }.OfType<string>());
        };
        return card;
    }

    internal Form CreateScanPreviewDemo()
    {
        var scan = _computer.Scans.Results(DemoScanScope).Single(row => row.Kind == "D-scan");
        return CreateAskPreview(AssistantQuestions.Scan(scan).Text(scan.Share()));
    }

    internal void ShowPrepDemo(string state)
    {
        var now = _computer.UtcNow;
        if (_computer.Scans.Revision(DemoScanScope) == 0)
            foreach (var scan in WebUiDemo.ScanDetails(now)) _computer.Scans.RecordResult(DemoScanScope, scan);
        const string title = "The Blockade (Guristas Pirates) (Level 3)";
        var plan = MissionPlan.Parse(title, """
            === Single Pocket ===
            {{NPCTableHead|Initial Group}}
            {{NPCTableRow|Destroyer|1|Pithior Renegade|trigger=Spawns reinforcement 1}}
            {{NPCTableHead|Reinforcement 1}}
            {{NPCTableRow|Battlecruiser|8-9|Pithatis Assassin/Assaulter/Enforcer/Executor|trigger=Highest bounty spawns reinforcement 2}}
            """);
        _missionPilot = 1;
        _missionName = "The Blockade";
        _missionLevel = 3;
        _missionFaction = "Guristas";
        _missionFilters = state == "filters";
        _missionTitles = [title];
        _missionPreview = state == "preview" ? plan : null;
        _computer.Fight.SetMission(title, state is "tracked" or "flight" ? MissionService.Waves(plan) : null);
        if (state == "scans") ShowPage("Scans");
        else if (state == "flight") ShowConnectedDemo(quiet: true);
        else ShowMission();
    }
}
