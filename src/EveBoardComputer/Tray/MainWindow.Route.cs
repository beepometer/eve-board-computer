using System.Drawing;
using System.Windows.Forms;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    private string? _routeOrigin;
    private string _routeDestination = "";
    private RouteService.Preview? _routeResult;
    private RouteService.Preview? _routeConfirmation;
    private bool _routeSaving;
    private bool _routeUseDetour;
    private (long CharacterId, string Destination, string Issue)? _routeWarning;
    private RouteFeature.WatchedRoute? _demoRoute;

    private bool _routeMission;

    private void ShowRoute()
    {
        _routeMission = false;
        ShowPage("Route");
    }

    private void ShowMission()
    {
        _routeMission = true;
        ShowPage("Route");
    }

    private RouteFeature.WatchedRoute? WatchedRoute(long characterId)
    {
        if (_computer.IsDemo) return _demoRoute;
        try { return _computer.ForCharacter(characterId, fix => _computer.Feature<RouteFeature>()?.View(fix)); }
        catch (EngineCharacterMismatchException) { return null; }
    }

    private static string WatchLabel(string state) => state switch
    {
        "watching" => "Watching",
        "off_route" => "Off route",
        "paused" => "Watch paused",
        "pending" => "Awaiting position",
        "arrived" => "Arrived",
        _ => "Watch unavailable"
    };

    private bool _checkRouteOnOpen;

    private Control RoutePage(RouteService.Preview? progressPreview)
    {
        var page = Page();
        var haul = _haulTrip;
        Action? updateHaul = null;
        RouteFeature.WatchedRoute? armed = null;
        var checkOnOpen = _checkRouteOnOpen;
        _checkRouteOnOpen = false;
        page.Controls.Add(Row(Heading("Route"), Action("Mission", ShowMission)
            .Also(b => b.Margin = new Padding(16, 1, 0, 0))));
        var pilot = Followed(Characters());
        var liveFix = _computer.FollowedPilot;
        var from = pilot is not null && liveFix.Who?.CharacterId == pilot.CharacterId ? liveFix.SystemName : null;
        if (pilot is not null) page.Controls.Add(RerouteCards(pilot.CharacterId));
        var launch = Column(card: true);
        var origin = Input("Origin", _routeOrigin ?? from, 340);
        var destination = Input("Destination", _routeDestination, 340);
        var check = ActionButton("Check", width: 96, primary: true);
        var checkingRoute = progressPreview is not null;
        foreach (var input in new[] { origin, destination })
        {
            input.PlaceholderText = "";
            input.BackColor = Theme.Back;
            input.ForeColor = Theme.Text;
        }
        if (haul is null)
        {
            launch.Controls.Add(Row(Field("Origin"), origin));
            launch.Controls.Add(Row(Field("Destination"), destination, check));
            if (pilot is null) launch.Controls.Add(Action("Follow pilot", LoginAsync));
        }
        else
        {
            Control pilotControl = pilot is null ? Action("Follow pilot", LoginAsync) : Field(pilot.Name, 170);
            launch.Controls.Add(Row(Action("‹ Haul", BackToHaul), pilotControl, check));
        }
        page.Controls.Add(launch);
        if (pilot is not null) page.Controls.Add(AssistantWatchCards(pilot.CharacterId));
        Control? haulCard = null;
        if (haul is not null)
        {
            var preview = progressPreview ?? _routeResult ?? _haulWatchedPreview;
            if (preview?.CharacterId is { } owner && owner != pilot?.CharacterId) preview = null;
            page.Controls.Add(haulCard = BuildHaulCard(haul, preview, _routeUseDetour));
        }

        var watch = Column(card: true);
        var watchTitle = RouteTitle("");
        var watchState = Caption("");
        var watchPath = Caption("");
        var attribution = Caption("");
        var liveEvidence = Column();
        var stopWatch = ActionButton("Stop watch");
        watch.Controls.AddRange([watchTitle, watchState, attribution, watchPath, liveEvidence, stopWatch]);
        page.Controls.Add(watch);

        Button? arm = null;
        Button? set = null;
        var routeHint = Caption("", color: Theme.Warn);
        var previewReports = new List<GateEvidenceRow>();
        var previewCoverage = new List<(Label Label, RouteService.Option Option)>();
        var liveReports = new List<GateEvidenceRow>();
        RouteService.Option? selected = null;
        Control? results = null;
        if ((progressPreview ?? _routeResult) is { } result && (result.CharacterId is null || result.CharacterId == pilot?.CharacterId))
            page.Controls.Add(results = PreviewCard(result));
        BindAction(check, CheckAsync);
        BindAction(stopWatch, StopAsync);

        origin.TextChanged += (_, _) => Edited();
        destination.TextChanged += (_, _) => Edited();
        foreach (var input in new[] { origin, destination })
            input.KeyDown += (_, e) =>
            {
                if (e.KeyCode != Keys.Enter || !check.Enabled) return;
                e.SuppressKeyPress = true;
                check.PerformClick();
            };
        _refreshPage += Update;
        if (checkOnOpen)
            page.HandleCreated += (_, _) => page.BeginInvoke(() =>
            {
                if (!page.IsDisposed && !_computer.IsDemo) check.PerformClick();
            });

        void Edited()
        {
            _routeOrigin = origin.Text.Trim();
            _routeDestination = destination.Text.Trim();
            _routeUseDetour = false;
            _routeResult = _routeConfirmation = null;
            if (results is not null) results.Visible = false;
            Feedback(null);
            Update();
        }

        PilotFix? CurrentFix()
        {
            var fix = _computer.FollowedPilot;
            return pilot is not null && fix.Who?.CharacterId == pilot.CharacterId ? fix : null;
        }

        string? Blocked(RouteService.Option option)
        {
            if (_computer.IsDemo) return null;
            if (!_computer.Summary.Active) return "Engine inactive";
            var fix = CurrentFix();
            if (fix is null) return "Locating pilot…";
            if (!fix.Online) return "Pilot offline";
            if (fix.SystemId != option.Path[0]) return "Pilot outside origin";
            if (fix.ZarzakhLock is { } gate && option.Path.Count > 1 && option.Path[1] != gate.ExitSystem)
                return "Zarzakh exit changed";
            return null;
        }

        void Update()
        {
            var current = CurrentFix();
            if (haul is null && _routeOrigin is null && origin.TextLength == 0 && current?.SystemName is { } known)
                origin.Text = known;
            origin.ReadOnly = destination.ReadOnly = checkingRoute || _routeSaving;
            check.Text = checkingRoute ? "Checking…" : "Check";
            check.Enabled = !checkingRoute && !_routeSaving && (haul is not null || destination.Text.Trim().Length > 0
                && (origin.Text.Trim().Length > 0 || current?.SystemId > 0));
            if (selected is { } option && (progressPreview ?? _routeResult) is not null)
            {
                var why = pilot is null || option.Path.Count < 2 ? null : Blocked(option);
                if (arm is not null) arm.Enabled = why is null && !_routeSaving && !checkingRoute;
                if (set is not null) set.Enabled = why is null && !_routeSaving && !checkingRoute;
                routeHint.Text = why ?? "";
                routeHint.Visible = why is not null;
            }
            foreach (var (label, coveredOption) in previewCoverage) label.Text = RouteCoverageLabel(coveredOption, _computer.UtcNow);
            foreach (var row in previewReports) row.RefreshAge(_computer.UtcNow);

            armed = pilot is null ? null : WatchedRoute(pilot.CharacterId);
            if (armed?.State == "off_route") _haulWatchedPreview = null;
            updateHaul?.Invoke();
            var warning = _routeWarning is { } issue && issue.CharacterId == pilot?.CharacterId ? issue : ((long, string, string)?)null;
            watch.Visible = armed is not null || warning is not null;
            watchTitle.Text = warning?.Item2 ?? armed?.Destination ?? "";
            var state = warning is not null ? "unavailable" : armed?.State;
            var reports = armed?.Reports ?? [];
            var feed = _computer.Feature<KillfeedFeature>()?.PhoneCoverage();
            watchState.Text = state is null ? "" : string.Join(" · ", new[]
            {
                armed?.SetBy is not null ? null : armed?.WatchOnly == true ? "Watch only" : "Destination set",
                state == "watching" && armed?.WatchOnly == true ? null : WatchLabel(state), warning?.Item3 ?? armed?.Issue,
                armed?.AutoRerouteStopped == true ? "Auto reroute stopped" : null,
                state == "watching" && feed?.State == "gap" && reports.All(r => r.Coverage != "Feed gap") ? "Feed gap" : null
            }.OfType<string>().Distinct());
            watchState.ForeColor = state is "watching" or "arrived" ? Theme.Good : Theme.Warn;
            attribution.Visible = warning is null && armed?.SetBy is not null;
            attribution.Text = armed?.SetBy is { } actor ? $"Set by {actor}" : "";
            watchPath.Text = armed is { State: "watching", Ahead.Count: > 0 }
                ? string.Join(" → ", armed.Ahead) : "";
            watchPath.Visible = watchPath.Text.Length > 0;
            stopWatch.Visible = armed is not null;
            stopWatch.Enabled = !_routeSaving;

            if (!liveReports.Select(row => row.Report).SequenceEqual(reports))
            {
                foreach (var row in liveReports) row.Control.Dispose();
                liveReports.Clear();
                foreach (var report in reports)
                {
                    var row = new GateEvidenceRow(report, _computer.UtcNow, showCoverage: true);
                    row.Control.Scale(new SizeF(S, S));
                    Theme.Apply(row.Control);
                    liveEvidence.Controls.Add(row.Control);
                    liveReports.Add(row);
                }
            }
            foreach (var row in liveReports) row.RefreshAge(_computer.UtcNow);
        }

        async Task CheckAsync()
        {
            var fix = CurrentFix() ?? PilotFix.Unknown;
            var cachedMap = fix.Sde ?? _computer.FollowedPilot.Sde;
            var from = origin.Text.Trim();
            var to = destination.Text.Trim();
            if (haul is null)
            {
                _routeOrigin = from;
                _routeDestination = to;
            }
            checkingRoute = true;
            Update();
            if (results is not null) results.Visible = false;
            Feedback(null);
            using var checkLifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            void CancelCheck(object? sender, EventArgs e) => checkLifetime.Cancel();
            page.Disposed += CancelCheck;
            try
            {
                var progress = new Progress<RouteService.Preview>(preview =>
                {
                    if (!checkingRoute || page.IsDisposed) return;
                    progressPreview = preview;
                    PaintPreview(preview);
                });
                var preview = await Task.Run(async () =>
                {
                    var ct = checkLifetime.Token;
                    var sde = cachedMap ?? await _services.GetRequiredService<SdeService>().GetAsync(ct);
                    return await RouteService.CheckAsync(fix, from, to, sde, _services.GetRequiredService<SearchService>(),
                        _services.GetRequiredService<ZkillClient>(), _services.GetRequiredService<GameplayService>(), ct,
                        haul is null ? null : (haul.Origin, haul.Destination), progress);
                }, checkLifetime.Token);
                if (!page.IsDisposed)
                {
                    progressPreview = null;
                    _routeUseDetour = false;
                    _routeConfirmation = null;
                    _routeResult = preview;
                    PaintPreview(preview);
                }
            }
            catch (OperationCanceledException) when (checkLifetime.IsCancellationRequested) { }
            catch (Exception ex) when (ToolRunner.Describe(ex) is not null)
            {
                if (!page.IsDisposed)
                {
                    _routeResult = _routeConfirmation = null;
                    _routeUseDetour = false;
                    if (results is not null) results.Visible = false;
                    Feedback(ex is ToolUserException or NotFoundException ? ex.Message : "Route check unavailable", Theme.Bad);
                }
            }
            finally
            {
                progressPreview = null;
                page.Disposed -= CancelCheck;
                checkingRoute = false;
                if (!page.IsDisposed) Update();
            }
        }

        Control BuildHaulCard(HaulTrip trip, RouteService.Preview? preview, bool useDetour)
            => HaulRouteCard(trip, preview, useDetour,
                () => preview is not null && (progressPreview == preview || _routeResult == preview || _haulWatchedPreview == preview
                    && armed is { State: "watching" } && armed.Destination == preview.Target.Name), out updateHaul);

        void PaintPreview(RouteService.Preview preview)
        {
            page.SuspendLayout();
            try
            {
                results?.Dispose();
                previewReports.Clear();
                previewCoverage.Clear();
                arm = set = null;
                // The hint belongs to the previous card and is recreated with each update.
                routeHint = Caption("", color: Theme.Warn);
                results = PreviewCard(preview);
                results.Scale(new SizeF(S, S));
                Theme.Apply(results);
                page.Controls.Add(results);
                if (haul is not null && haulCard is not null)
                {
                    var index = page.Controls.GetChildIndex(haulCard);
                    haulCard.Dispose();
                    haulCard = BuildHaulCard(haul, preview, false);
                    haulCard.Scale(new SizeF(S, S));
                    Theme.Apply(haulCard);
                    page.Controls.Add(haulCard);
                    page.Controls.SetChildIndex(haulCard, index);
                }
            }
            finally
            {
                page.ResumeLayout();
            }
            Update();
        }

        Label Coverage(RouteService.Option option, Label label)
        {
            label.Text = RouteCoverageLabel(option, _computer.UtcNow);
            previewCoverage.Add((label, option));
            return label;
        }

        static string Jumps(RouteService.Option option) => $"{option.Path.Count - 1:N0} {(option.Path.Count == 2 ? "jump" : "jumps")}";

        Control PreviewCard(RouteService.Preview route)
        {
            var results = Column(card: true);
            var option = selected = _routeUseDetour && route.Detour is { } detour ? detour : route.Shortest;
            if (haul is null) results.Controls.Add(RouteTitle($"{option.Stops[0].Name} → {route.Target.Name}"));
            if (route.Detour is { } alternative)
            {
                results.Controls.Add(Row(Field("Route", 110), Field("Distance", 104), Field("Worst observed gate", 185), Field("Coverage", 166)));
                results.Controls.Add(Compare("Shortest", route.Shortest, false, Jumps(route.Shortest)));
                results.Controls.Add(Compare("Detour", alternative, true,
                    $"{Jumps(alternative)} (+{alternative.Path.Count - route.Shortest.Path.Count:N0})"));
            }
            else
            {
                results.Controls.Add(Caption($"Shortest · {Jumps(option)}"));
                if (option.Path.Count > 1)
                    results.Controls.Add(route.Checking
                        ? Caption($"Kills · {option.Stops.Count(s => s.Checked):N0}/{option.Stops.Count:N0} systems checked")
                        : Coverage(option, Caption("")));
            }
            foreach (var report in option.Reports)
            {
                if (haul is not null && report == option.Worst) continue;
                var row = new GateEvidenceRow(report, _computer.UtcNow);
                previewReports.Add(row);
                results.Controls.Add(row.Control);
            }
            if (option.Path.Count > 1 && option.Reports.Count == 0 && option.Complete && !route.Checking && route.Detour is null)
                results.Controls.Add(Caption("0 observed gate kills"));

            if (pilot is not null && option.Path.Count > 1)
            {
                if (_routeConfirmation == route && !_routeUseDetour)
                {
                    results.Controls.Add(Section("Replace waypoints"));
                    results.Controls.Add(Caption($"{pilot.Name} · {route.Target.Name}", color: Theme.Text));
                    results.Controls.Add(Row(set = Action("Replace & watch", () => ArmAsync(route, option, true), primary: true),
                        Action("Cancel", () => { _routeConfirmation = null; ShowPage("Route"); })));
                }
                else
                {
                    arm = Action("Watch only", () => ArmAsync(route, option, false), primary: true);
                    if (haul is not null) arm.Name = "haul-watch";
                    results.Controls.Add(_routeUseDetour ? Row(arm) : Row(arm, set = Action("Set destination & watch",
                        () => { _routeConfirmation = route; ShowPage("Route"); })));
                }
                results.Controls.Add(routeHint);
            }

            if (option.Stops.Count > 1)
                results.Controls.Add(Row(Field("System", 210), Field("Security", 70)));
            foreach (var stop in option.Stops.Skip(1))
                results.Controls.Add(Row(
                    Field(stop.Name, 210).Also(l => l.ForeColor = Theme.Text),
                    Field(stop.Security.ToString("0.0"), 70),
                    Field(stop.Pending ? "Checking…" : stop.Checked ? "" : stop.Observed is null ? "Unavailable" : "Partial", 170)));
            return results;

            Control Compare(string label, RouteService.Option path, bool detour, string distance)
            {
                var choice = Action(label, () =>
                {
                    _routeUseDetour = detour;
                    _routeConfirmation = null;
                    ShowPage("Route");
                }, 110, primary: _routeUseDetour == detour);
                choice.AccessibleName = _routeUseDetour == detour ? $"{label}, selected" : label;
                var worstGate = path.Worst is { } gate ? $"{gate.System} / {GateName(gate)} · {GateKind(gate.Kind)}"
                    : path.Complete ? "0 observed gate kills" : "—";
                var gateLabel = Caption(worstGate, 185, path.Worst is null ? Theme.Dim : Theme.Warn);
                gateLabel.MinimumSize = new Size(185, 0);
                gateLabel.Margin = new Padding(0, 8, 8, 4);
                return Row(choice, Field(distance, 104), gateLabel, Coverage(path, Field("", 166)));
            }
        }

        async Task ArmAsync(RouteService.Preview preview, RouteService.Option option, bool write)
        {
            if (checkingRoute || _routeSaving || _routeResult != preview || write && _routeConfirmation != preview
                || Blocked(option) is not null || pilot is null) return;
            if (_computer.IsDemo)
            {
                if (haul is not null && !write) ShowHaulWatchDemo(preview, option);
                return;
            }
            _routeSaving = true;
            _routeWarning = null;
            Update();
            var accepted = false;
            try
            {
                if (write && !await GrantAsync(pilot, CharacterDataService.WaypointScope)) return;
                if (page.IsDisposed || Blocked(option) is not null || Followed(Characters())?.CharacterId != pilot.CharacterId)
                {
                    if (!page.IsDisposed) Feedback(Blocked(option) ?? "Followed pilot changed", Theme.Warn);
                    return;
                }
                Feedback(write ? "Setting destination…" : "Starting watch…");
                var engine = _services.GetRequiredService<IBoardComputerView>();
                var outcome = write
                    ? await RouteService.SetAndWatchAsync(_services.GetRequiredService<CharacterDataService>(),
                        engine, pilot.CharacterId, preview.Target, _lifetime.Token, path: option.Path)
                    : await RouteService.WatchAsync(engine, pilot.CharacterId, preview.Target, option.Path, _lifetime.Token);
                if (page.IsDisposed && (haul is not null || _haulTrip is not null)) return;
                if (outcome is RouteService.WatchFailure error)
                    _routeWarning = (pilot.CharacterId, preview.Target.Name, error.Note);
                if (haul is not null) _haulWatchedPreview = preview;
                _routeResult = _routeConfirmation = null;
                _routeOrigin = null;
                accepted = true;
            }
            catch (Exception ex) when (ToolRunner.Describe(ex) is not null)
            {
                if (!page.IsDisposed)
                    Feedback(ex switch
                    {
                        EngineCharacterMismatchException => "Followed pilot changed",
                        EngineOutcomeUncertainException => "Watch unconfirmed",
                        EsiApiException { StatusCode: 0 or >= 500 } or TaskCanceledException when write => "Waypoint unconfirmed",
                        _ => write ? "Waypoint failed" : "Watch unavailable"
                    }, Theme.Bad);
            }
            finally
            {
                _routeSaving = false;
                if (accepted && !IsDisposed && _page == "Route") ShowPage("Route");
                else if (!page.IsDisposed) Update();
            }
        }

        async Task StopAsync()
        {
            if (_computer.IsDemo || pilot is null || _routeSaving) return;
            try
            {
                await _services.GetRequiredService<IBoardComputerView>()
                    .RouteAsync(new RouteRequest(0, Clear: true), _lifetime.Token, pilot.CharacterId);
                _routeWarning = null;
                if (!page.IsDisposed) Update();
            }
            catch (Exception ex) when (ToolRunner.Describe(ex) is not null)
            {
                if (!page.IsDisposed) Feedback("Watch stop unconfirmed", Theme.Warn);
            }
        }

        return page;
    }

    private static Label RouteTitle(string text) => Section(text).Also(l => l.MaximumSize = new Size(PageWidth - 40, 0));

    private static string GateKind(string kind) => kind switch
    {
        "likely_camp" => "Likely camp",
        "possible_camp" => "Possible camp",
        "intel_report" => "Hostiles reported",
        "intel_clear" => "Clear report",
        "crossing" => "Crossed",
        _ => "Gate kill"
    };

    private static string GateName(GateReport report) => report.Gate.StartsWith("the ", StringComparison.Ordinal)
        ? report.Gate[4..] : report.Gate;

    private sealed class GateEvidenceRow
    {
        internal GateReport Report { get; }
        internal Control Control { get; }
        private readonly Label _meta = Caption("");
        private readonly Label _driver = Caption("", color: Theme.Text);

        internal GateEvidenceRow(GateReport report, DateTime now, bool showCoverage = false)
        {
            Report = report;
            var tone = report.Kind switch
            {
                "likely_camp" => Theme.Bad,
                "crossing" or "intel_clear" => Theme.Dim,
                _ => Theme.Warn
            };
            var group = Column();
            group.Margin = new Padding(0, 9, 0, 5);
            var title = Theme.Label($"{report.System} / {GateName(report)}", Theme.Heading);
            title.MaximumSize = new Size(380, 0);
            title.Margin = new Padding(0, 0, 8, 0);
            var heading = Row(title, Theme.Badge(GateKind(report.Kind), tone));
            if (showCoverage || report.Coverage == "Partial")
                heading.Controls.Add(Theme.Badge(report.Coverage, report.Coverage == "Feed gap" ? Theme.Warn : Theme.Dim));
            group.Controls.AddRange([heading, _meta, _driver]);
            _meta.Margin = new Padding(0, 2, 0, 2);
            _driver.Margin = Padding.Empty;
            _driver.Font = Theme.Small;

            var times = new ToolTip();
            group.Disposed += (_, _) => times.Dispose();
            var eventTime = report.At is { } at ? EveTime.Stamp(at) : "—";
            var observed = report.Observed is { } seen ? EveTime.Stamp(seen) : "—";
            times.SetToolTip(_meta, $"UTC\nEvent   {eventTime}\nObserved   {observed}");
            Control = group;
            RefreshAge(now);
        }

        internal void RefreshAge(DateTime now)
        {
            var r = Report;
            _meta.Text = $"{(r.Side == "arrival" ? "Arrival" : "Departure")} · {r.Source} · "
                + (r.At is { } at ? EveTime.Age(at, now) : "Undated");
            _driver.Text = string.Join(" · ", new[]
            {
                r.Evidence.Length == 0 ? null : r.Source == "zKill" ? r.Evidence.Replace(" observed kill", " kill") : r.Evidence,
                r.Elsewhere is { } system && r.ElsewhereAt is { } elsewhere ? $"Attacker kill in {system} ({EveTime.Age(elsewhere, now)})" : null,
                r.QuietMinutes is { } minutes ? $"{minutes:N0} min without reports" : null
            }.OfType<string>());
            _driver.Visible = _driver.Text.Length > 0;
        }
    }

    internal static string RouteCoverageLabel(RouteService.Option option, DateTime now)
    {
        if (option.OldestCheck is not { } oldest) return "Kills unavailable";
        var age = EveTime.Age(oldest, now);
        return option.Complete ? $"Oldest check · {age}" : $"Partial · oldest check {age}";
    }

    internal void ShowRouteDemo(string state = "preview", string? setBy = null, string? assistantWatch = null)
    {
        ClearHaulRoute();
        _routeMission = false;
        _demoFirstRun = state == "public";
        _routeOrigin = "Amamake";
        _routeDestination = "Rens";
        _routeResult = _routeConfirmation = null;
        _routeUseDetour = state == "detour";
        _demoRoute = null;
        ShowAssistantWatchDemo(assistantWatch);
        RouteService.Preview? progress = null;
        var now = DateTime.UtcNow;
        var coverage = now.AddSeconds(-20);
        var camp = new GateReport("Auga", "the Amamake gate", 1, "arrival", "likely_camp",
            now.AddMinutes(-12), now.AddMinutes(-10), "zKill", GateReport.KillWindow,
            "7 observed kills · 22 min span · same attackers · interdictor", "Vard", now.AddMinutes(-5), 12);
        if (state is "preview" or "confirm" or "public" or "detour" or "checking")
        {
            var complete = state != "checking";
            var shortest = new RouteService.Option([30002544, 30002537, 30002510],
                [new("Amamake", 0.4, true, state == "public" ? coverage.AddMinutes(-4) : coverage),
                    new("Auga", 0.4, true, coverage), new("Rens", 0.9, complete, complete ? coverage : null, Pending: !complete)], [camp], complete);
            var detour = new RouteService.Option([30002544, 30002546, 30002505, 30002510],
                [new("Amamake", 0.4, true, coverage), new("Osoggur", 0.5, true, coverage),
                    new("Lustrevik", 0.9, true, coverage), new("Rens", 0.9, true, coverage)],
                [], true);
            var preview = new RouteService.Preview(state == "public" ? null : 1, new(30002510, 30002510, "Rens"), shortest,
                state is "preview" or "detour" ? detour : null, Checking: !complete);
            if (complete) _routeResult = preview;
            else progress = preview;
            if (state == "confirm") _routeConfirmation = _routeResult;
        }
        else
        {
            _demoRoute = new("Rens", state, state == "watching" ? 2 : null,
                state == "watching" ? ["Auga", "Rens"] : [],
                state == "watching" ? [camp with { Coverage = "Feed gap", QuietMinutes = null },
                    new("Auga", "Rens gate", 1, "departure", "intel_report", now.AddMinutes(-3), now.AddMinutes(-2),
                        "Ink Intel", "Partial", "Rens gate in Auga +3 hostiles"),
                    new("Amamake", "Vard gate", 0, "arrival", "crossing", now.AddMinutes(-1), now.AddSeconds(-58),
                        "Own log", "Position only", "")] : [],
                state == "unavailable" ? "No stargate route" : null, state != "unavailable" && setBy is null)
            {
                SetBy = setBy
            };
        }
        ShowPage("Route", progress);
        _demoFirstRun = false;
    }
}
