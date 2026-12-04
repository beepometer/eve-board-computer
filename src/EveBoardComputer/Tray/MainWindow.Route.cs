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
    private bool _routePlannerOpen;
    private Galaxy.RoutePreference _publicRoutePreference = Galaxy.RoutePreference.Safer;
    private Galaxy.RoutePreference _demoRoutePreference = Galaxy.RoutePreference.Safer;
    private (long CharacterId, string Destination, string Issue)? _routeWarning;
    private RouteFeature.WatchedRoute? _demoRoute;

    private bool _routeMission;
    private CancellationTokenSource? _routeCheck;
    private RouteService.Preview? _routeProgress;
    private Action<RouteService.Preview?>? _paintRoutePreview;

    private void ShowRoute() => ShowRoute(plan: false);

    private void ShowRoute(bool plan)
    {
        _routeMission = false;
        _routePlannerOpen = plan;
        ShowPage("Route");
    }

    private void ShowMission()
    {
        _routeMission = true;
        ShowPage("Route");
    }

    private RouteFeature.WatchedRoute? WatchedRoute(long characterId)
    {
        if (_computer.IsDemo) return _demoMultibox && characterId == 3
            ? new("Hek", "watching", 4, ["Votice", "Arifsdald", "Hek"], [], null, WatchOnly: false)
                { Checked = [true, true, false] }
            : characterId == 1 ? _demoRoute : null;
        var fix = _computer.PilotFixFor(characterId);
        return fix.Who is null ? null : _computer.Feature<RouteFeature>()?.View(fix);
    }

    internal async Task RunRouteCheckAsync(Func<IProgress<RouteService.Preview>, CancellationToken, Task<RouteService.Preview>> check)
    {
        CancelRouteCheck();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _routeCheck = lifetime;
        _routeConfirmation = null;
        _routeUseDetour = false;
        RefreshView();
        try
        {
            var progress = new Progress<RouteService.Preview>(preview =>
            {
                if (_routeCheck != lifetime) return;
                _routeProgress = preview;
                _paintRoutePreview?.Invoke(preview);
            });
            var preview = await Task.Run(() => check(progress, lifetime.Token), lifetime.Token);
            if (_routeCheck != lifetime) return;
            _routeProgress = null;
            _routeResult = preview;
            _paintRoutePreview?.Invoke(preview);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ToolRunner.Describe(ex) is not null)
        {
            if (_routeCheck != lifetime) return;
            _routeProgress = _routeResult = null;
            _paintRoutePreview?.Invoke(null);
            Feedback(ex is ToolUserException or NotFoundException ? ex.Message : "Route check unavailable", Theme.Bad);
        }
        finally
        {
            if (_routeCheck == lifetime)
            {
                _routeCheck = null;
                RefreshView();
            }
        }
    }

    private void CancelRouteCheck()
    {
        var check = _routeCheck;
        _routeCheck = null;
        _routeProgress = null;
        check?.Cancel();
    }

    private Control AltRouteCard(Auth.StoredCharacter pilot)
    {
        var card = Column(card: true);
        var title = RouteTitle("");
        var state = Caption("");
        var gates = Column();
        var evidence = Column();
        var reports = new List<GateEvidenceRow>();
        var stop = Action("Stop watch", async () =>
        {
            if (_computer.IsDemo) return;
            try
            {
                await _services.GetRequiredService<IBoardComputerView>()
                    .RouteAsync(new RouteRequest(0, Clear: true), _lifetime.Token, pilot.CharacterId);
                _refreshPage?.Invoke();
            }
            catch (Exception ex) when (ToolRunner.Describe(ex) is not null)
            {
                Feedback("Watch stop unconfirmed", Theme.Warn);
            }
        });
        card.Visible = false;
        card.Controls.AddRange([title, state, gates, evidence, stop]);
        _refreshPage += () =>
        {
            if (WatchedRoute(pilot.CharacterId) is not { } watch)
            {
                card.Visible = false;
                return;
            }
            title.Text = $"{watch.Destination} · {pilot.Name}";
            state.Text = string.Join(" · ", new[]
            {
                JumpLabel(watch.JumpsLeft), watch.WatchOnly ? "Watch only" : null,
                WatchLabel(watch.State, watch.WatchOnly),
                StopLabel(watch), watch.AutoRerouteStopped ? "Auto reroute off" : null, watch.Issue
            }.OfType<string>());
            state.ForeColor = watch.State is "watching" or "arrived" ? Theme.Good : Theme.Warn;
            RefreshNextGates(gates, RouteFeature.NextCrossings(watch));
            RefreshGateEvidence(evidence, reports, watch.Reports);
            card.Visible = true;
        };
        return card;
    }

    private static string? StopLabel(RouteFeature.WatchedRoute? watch) => watch is { Stops.Length: > 0 }
        ? $"Autopilot stops · {string.Join(", ", watch.Stops)}" : null;

    private static string? WatchLabel(string state, bool watchOnly) => state switch
    {
        "watching" when watchOnly => null,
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
        var characters = Characters();
        var pilot = Followed(characters);
        var heading = Row(Heading("Route"), Action("Mission", ShowMission)
            .Also(b => b.Margin = new Padding(16, 1, 0, 8)));
        if (haul is not null) heading.Controls.Add(Action("‹ Haul", BackToHaul));
        CheckBox? autoReroute = null, campBrake = null;
        if (pilot is not null)
        {
            autoReroute = Toggle("Auto reroute", _computer.Config.AutoReroute, value =>
            {
                if (!Set(config => config.AutoReroute = value)) return false;
                _refreshPage?.Invoke();
                return true;
            });
            autoReroute.Margin = new Padding(12, 6, 0, 4);
            heading.Controls.Add(autoReroute);
            campBrake = Toggle("Camp brake", _computer.Config.CampBrake, value => Set(config => config.CampBrake = value));
            campBrake.Margin = autoReroute.Margin;
            heading.Controls.Add(campBrake);
        }
        page.Controls.Add(heading);
        var preference = _computer.IsDemo ? _demoRoutePreference : pilot is null ? _publicRoutePreference
            : RouteService.Preference(_computer.Config, pilot.CharacterId);
        var liveFix = _computer.FollowedPilot;
        var from = pilot is not null && liveFix.Who?.CharacterId == pilot.CharacterId ? liveFix.SystemName : null;
        if (pilot is not null) page.Controls.Add(RerouteCards(pilot.CharacterId));
        var launch = Column(card: true);
        var origin = Input("Origin", _routeOrigin ?? from, 340);
        var destination = Input("Destination", _routeDestination, 340);
        var check = ActionButton("Check", width: 96, primary: true);
        bool Checking() => progressPreview is not null || _routeCheck is not null;
        RouteService.Preview? Preview() => progressPreview ?? (_routeCheck is null ? _routeResult : _routeProgress);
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
            if (pilot is null) launch.Controls.Add(Action("Connect EVE", LoginAsync));
        }
        else
        {
            Control pilotControl = pilot is null ? Action("Connect EVE", LoginAsync) : Field(pilot.Name, 170);
            launch.Controls.Add(Row(pilotControl, check));
        }
        page.Controls.Add(launch);
        if (pilot is not null) page.Controls.Add(AssistantWatchCards(pilot.CharacterId));
        Control? haulCard = null;
        if (haul is not null)
        {
            var preview = Preview();
            if (preview?.CharacterId is { } owner && owner != pilot?.CharacterId) preview = null;
            page.Controls.Add(haulCard = BuildHaulCard(haul, preview));
        }

        var watch = Column(card: true);
        var watchTitle = RouteTitle("");
        var watchState = Caption("");
        var watchGates = Column();
        var attribution = Caption("");
        var liveEvidence = Column();
        var stopWatch = ActionButton("Stop watch");
        var plan = Action("Plan route", () =>
        {
            _routePlannerOpen = !_routePlannerOpen;
            if (!_routePlannerOpen) _routeConfirmation = null;
            ShowPage("Route");
        });
        watch.Controls.AddRange([watchTitle, watchState, attribution, watchGates, Row(stopWatch, plan), liveEvidence]);
        page.Controls.Add(watch);
        page.Controls.SetChildIndex(watch, 1);
        foreach (var alt in characters.Where(character => character.CharacterId != pilot?.CharacterId))
        {
            page.Controls.Add(RerouteCards(alt.CharacterId));
            page.Controls.Add(AltRouteCard(alt));
        }

        Button? arm = null;
        Button? set = null;
        var routeHint = Caption("", color: Theme.Warn);
        var previewReports = new List<GateEvidenceRow>();
        var previewCoverage = new List<(Label Label, RouteService.Option Option)>();
        Label? autoRerouteState = null;
        var routeChoices = new List<Button>();
        var liveReports = new List<GateEvidenceRow>();
        RouteService.Option? selected = null;
        Control? results = null;
        if (Preview() is { } result && (result.CharacterId is null || result.CharacterId == pilot?.CharacterId))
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
        _paintRoutePreview = PaintPreview;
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
            if (haul is not null && !haul.MatchesPilot(pilot?.CharacterId)) return $"Follow {haul.PilotName}";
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

        void RefreshToggle(CheckBox? toggle, bool enabled)
        {
            if (toggle is null) return;
            toggle.Enabled = !_routeSaving;
            if (toggle.Checked == enabled) return;
            var updating = _updating;
            _updating = true;
            toggle.Checked = enabled;
            _updating = updating;
        }

        void Update()
        {
            var current = CurrentFix();
            if (haul is null && _routeOrigin is null && origin.TextLength == 0 && current?.SystemName is { } known)
                origin.Text = known;
            var checking = Checking();
            var preview = Preview();
            origin.ReadOnly = destination.ReadOnly = checking || _routeSaving;
            check.Text = checking ? "Checking…" : "Check";
            check.Enabled = !checking && !_routeSaving && (haul is not null || destination.Text.Trim().Length > 0
                && (origin.Text.Trim().Length > 0 || current?.SystemId > 0));
            foreach (var choice in routeChoices) choice.Enabled = !checking && !_routeSaving;
            if (selected is { } option && preview is not null)
            {
                var why = option.Path.Count < 2 || pilot is null && haul is null ? null : Blocked(option);
                if (arm is not null) arm.Enabled = why is null && !_routeSaving && !checking;
                if (set is not null) set.Enabled = why is null && !_routeSaving && !checking;
                routeHint.Text = why ?? "";
                routeHint.Visible = why is not null;
            }
            foreach (var (label, coveredOption) in previewCoverage) label.Text = RouteCoverageLabel(coveredOption, _computer.UtcNow);
            foreach (var row in previewReports) row.RefreshAge(_computer.UtcNow);
            var autoEnabled = _computer.Config.AutoReroute;
            RefreshToggle(autoReroute, autoEnabled);
            RefreshToggle(campBrake, _computer.Config.CampBrake);
            if (autoRerouteState is not null) autoRerouteState.Text = AutoRerouteLabel(autoEnabled);

            armed = pilot is null ? null : WatchedRoute(pilot.CharacterId);
            var hasTrip = armed?.State is "watching" or "paused" or "pending";
            var showPlanner = !hasTrip || _routePlannerOpen || checking;
            launch.Visible = showPlanner;
            if (results is not null) results.Visible = showPlanner && preview is not null;
            plan.Text = showPlanner ? "Hide planner" : "Plan route";
            plan.Visible = hasTrip;
            plan.Enabled = !_routeSaving && !checking;
            if (armed?.State == "off_route") _haulWatchedRoute = null;
            updateHaul?.Invoke();
            var warning = _routeWarning is { } issue && issue.CharacterId == pilot?.CharacterId ? issue : ((long, string, string)?)null;
            watch.Visible = armed is not null || warning is not null;
            watchTitle.Text = string.Join(" · ", new[] { warning?.Item2 ?? armed?.Destination, pilot?.Name }.OfType<string>());
            var state = warning is not null ? "unavailable" : armed?.State;
            var reports = armed?.Reports ?? [];
            watchState.Text = state is null ? "" : string.Join(" · ", new[]
            {
                JumpLabel(armed?.JumpsLeft),
                armed?.WatchOnly == true ? "Watch only" : armed?.SetBy is null && armed is not null ? "Destination set" : null,
                WatchLabel(state, armed?.WatchOnly == true), warning?.Item3 ?? armed?.Issue,
                StopLabel(armed), armed?.AutoRerouteStopped == true ? "Auto reroute off" : null
            }.OfType<string>().Distinct());
            watchState.ForeColor = state is "watching" or "arrived" ? Theme.Good : Theme.Warn;
            attribution.Visible = warning is null && armed?.SetBy is not null;
            attribution.Text = armed?.SetBy is { } actor ? $"Set by {actor}" : "";
            RefreshNextGates(watchGates, armed is { State: "watching" } ? RouteFeature.NextCrossings(armed) : []);
            stopWatch.Visible = armed is not null;
            stopWatch.Enabled = !_routeSaving;

            RefreshGateEvidence(liveEvidence, liveReports, reports);
        }

        async Task CheckAsync()
        {
            _routePlannerOpen = true;
            var fix = CurrentFix() ?? PilotFix.Unknown;
            var cachedMap = fix.Sde ?? _computer.FollowedPilot.Sde;
            if (haul is not null && !haul.MatchesPilot(fix.Who?.CharacterId)) fix = PilotFix.Unknown;
            var from = origin.Text.Trim();
            var to = destination.Text.Trim();
            if (haul is null)
            {
                _routeOrigin = from;
                _routeDestination = to;
            }
            if (results is not null) results.Visible = false;
            Feedback(null);
            await RunRouteCheckAsync(async (progress, ct) =>
            {
                var sde = cachedMap ?? await _services.GetRequiredService<SdeService>().GetAsync(ct);
                return await RouteService.CheckAsync(fix, from, to, sde, _services.GetRequiredService<SearchService>(),
                    _services.GetRequiredService<ZkillClient>(), _services.GetRequiredService<GameplayService>(), ct,
                    haul is null ? null : (haul.Origin, haul.Destination), progress, preference,
                    _services.GetRequiredService<CharacterDataService>(),
                    KillfeedFeature.RouteField(_services.GetRequiredService<HazardPriorStore>(), DateTime.UtcNow));
            });
        }

        Control BuildHaulCard(HaulTrip trip, RouteService.Preview? preview)
        {
            var baseline = preview?.For(preference);
            var watched = preview is null && _haulWatchedRoute is { } saved && saved.Preview.CharacterId == pilot?.CharacterId
                ? saved : ((RouteService.Preview Preview, RouteService.Option Baseline, RouteService.Option Selected)?)null;
            var option = (_routeUseDetour ? baseline?.Detour : null) ?? baseline;
            return HaulRouteCard(trip, baseline ?? watched?.Baseline, option ?? watched?.Selected,
                () => preview is not null && Preview() == preview
                    || watched is { } route && _haulWatchedRoute == route
                    && armed is { State: "watching" } && armed.Destination == route.Preview.Target.Name, out updateHaul);
        }

        void PaintPreview(RouteService.Preview? preview)
        {
            if (preview?.CharacterId is { } owner && owner != pilot?.CharacterId) return;
            page.SuspendLayout();
            try
            {
                results?.Dispose();
                previewReports.Clear();
                previewCoverage.Clear();
                routeChoices.Clear();
                autoRerouteState = null;
                arm = set = null;
                // The hint belongs to the previous card and is recreated with each update.
                routeHint = Caption("", color: Theme.Warn);
                results = preview is null ? null : PreviewCard(preview);
                if (results is not null)
                {
                    results.Scale(new SizeF(S, S));
                    Theme.Apply(results);
                    page.Controls.Add(results);
                }
                if (haul is not null && haulCard is not null)
                {
                    var index = page.Controls.GetChildIndex(haulCard);
                    haulCard.Dispose();
                    haulCard = BuildHaulCard(haul, preview);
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

        Control PreviewCard(RouteService.Preview route)
        {
            var results = Column(card: true);
            var baseline = route.For(preference);
            var other = preference == Galaxy.RoutePreference.Shortest ? route.Safer : route.Shortest;
            var bypass = baseline.Detour is { } detour && !detour.Path.SequenceEqual(other.Path) ? detour : null;
            var usingDetour = _routeUseDetour && bypass is not null;
            var option = selected = usingDetour ? bypass! : baseline;
            if (haul is null) results.Controls.Add(RouteTitle($"{option.Stops[0].Name} → {route.Target.Name}"));
            results.Controls.Add(Row(Compare(Galaxy.RoutePreference.Shortest), Compare(Galaxy.RoutePreference.Safer)));
            if (bypass is not null)
                results.Controls.Add(Row(Choose("Detour", usingDetour, () => SelectRoute(preference, detour: true), 108),
                    Field(JumpLabel(bypass.Path.Count - 1)!, 74), SecurityCounts(bypass).Also(c => c.Margin = new Padding(0, 9, 0, 0))));
            if (bypass is not null) results.Controls.Add(Coverage(bypass, Caption("")));

            foreach (var report in option.Reports)
            {
                if (haul is not null && report == option.Worst) continue;
                var row = new GateEvidenceRow(report, _computer.UtcNow);
                previewReports.Add(row);
                results.Controls.Add(row.Control);
            }
            if (option.Path.Count > 1 && option.Reports.Count == 0 && option.Complete && !route.Checking)
                results.Controls.Add(Caption("0 observed gate kills"));

            if (pilot is not null && option.Path.Count > 1)
            {
                autoRerouteState = Caption(AutoRerouteLabel(_computer.Config.AutoReroute));
                if (_routeConfirmation == route)
                {
                    results.Controls.Add(Section("Replace waypoints"));
                    results.Controls.Add(Caption($"{pilot.Name} · {route.Target.Name}", color: Theme.Text));
                    var selectedRoute = Caption($"{(usingDetour ? "Detour" : preference)} · {JumpLabel(option.Path.Count - 1)}",
                        color: Theme.Text).Also(label => label.Margin = new Padding(0, 2, 12, 5));
                    results.Controls.Add(Row(selectedRoute, SecurityCounts(option)));
                    results.Controls.Add(Row(set = Action(ReplaceLabel(option.Security), () => ArmAsync(route, option, true), primary: true),
                        Action("Cancel", () => { _routeConfirmation = null; ShowPage("Route"); }), autoRerouteState));
                }
                else
                {
                    arm = Action("Watch only", () => ArmAsync(route, option, false), primary: true);
                    if (haul is not null) arm.Name = "haul-watch";
                    set = Action("Set destination & watch", () => { _routeConfirmation = route; ShowPage("Route"); });
                    results.Controls.Add(Row(arm, set, autoRerouteState));
                }
            }
            if (haul is not null || pilot is not null && option.Path.Count > 1) results.Controls.Add(routeHint);

            if (option.Stops.Count > 1)
            {
                var hints = new ToolTip();
                results.Disposed += (_, _) => hints.Dispose();
                results.Controls.Add(Row(StopField("System", 210), StopField("Security", 70), StopField("Coverage", 86)));
                foreach (var stop in option.Stops.Skip(1))
                {
                    var (mark, status) = stop.Pending ? ("…", "Checking") : stop.Checked ? ("✓", "Checked")
                        : stop.Observed is null ? ("—", "Unavailable") : ("◐", "Killmail evidence");
                    var coverageStatus = StopField(mark, 86).Also(l => l.AccessibleName = $"{stop.Name} coverage: {status}");
                    hints.SetToolTip(coverageStatus, status);
                    results.Controls.Add(Row(StopField(stop.Name, 210).Also(l => l.ForeColor = Theme.Text),
                        StopField(Galaxy.DisplaySecurity(stop.Security), 70), coverageStatus));
                }
            }
            return results;

            static Label StopField(string text, int width) => Field(text, width).Also(l => l.Height = 24);

            Control Compare(Galaxy.RoutePreference choice)
            {
                var path = route.For(choice);
                var column = Column();
                column.Margin = new Padding(0, 0, 12, 4);
                var active = choice == preference && !usingDetour;
                column.Controls.Add(Choose(choice.ToString(), active, () => SelectRoute(choice), 268));
                column.Controls.Add(Caption(JumpLabel(path.Path.Count - 1)!, color: active && route.Checking ? Theme.Gold : Theme.Text)
                    .Also(label => label.Font = Theme.Heading));
                column.Controls.Add(SecurityCounts(path));
                if (path.Path.Count > 1)
                    column.Controls.Add(Coverage(path, Caption("", 268)));
                if (path.Worst is { } gate && !path.Path.SequenceEqual(option.Path))
                    column.Controls.Add(Caption($"{gate.System} · {GateKind(gate.Kind)}", 268, Theme.Warn));
                return column;
            }

            Button Choose(string label, bool active, Action pick, int width)
            {
                var button = Action(label, pick, width, primary: active);
                button.Name = $"route-{label.ToLowerInvariant()}";
                button.AccessibleName = active ? $"{label}, selected" : label;
                button.Enabled = !Checking() && !_routeSaving;
                routeChoices.Add(button);
                return button;
            }

            void SelectRoute(Galaxy.RoutePreference choice, bool detour = false)
            {
                if (Checking() || _routeSaving) return;
                if (_computer.IsDemo) _demoRoutePreference = choice;
                else if (pilot is null) _publicRoutePreference = choice;
                else if (choice != preference && !Set(config =>
                {
                    if (choice == Galaxy.RoutePreference.Shortest) config.ShortestRoutePilots.Add(pilot.CharacterId);
                    else config.ShortestRoutePilots.Remove(pilot.CharacterId);
                })) return;
                _routeUseDetour = detour;
                _routeConfirmation = null;
                ShowPage("Route");
            }
        }

        async Task ArmAsync(RouteService.Preview preview, RouteService.Option option, bool write)
        {
            if (Checking() || _routeSaving || _routeResult != preview || write && _routeConfirmation != preview
                || Blocked(option) is not null || pilot is null) return;
            if (_computer.IsDemo)
            {
                if (haul is not null && !write) ShowHaulWatchDemo(preview, preview.For(preference), option);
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
                        engine, pilot.CharacterId, preview.Target, _lifetime.Token, path: option.Path,
                        allowInsecureRoute: option.Security != default)
                    : await RouteService.WatchAsync(engine, pilot.CharacterId, preview.Target, option.Path, _lifetime.Token);
                if (page.IsDisposed && (haul is not null || _haulTrip is not null)) return;
                if (outcome is RouteService.WatchFailure error)
                    _routeWarning = (pilot.CharacterId, preview.Target.Name, error.Note);
                if (haul is not null) _haulWatchedRoute = (preview, preview.For(preference), option);
                _routePlannerOpen = false;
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

    private static string? JumpLabel(int? jumps) => jumps is { } count ? $"{count:N0} {(count == 1 ? "jump" : "jumps")}" : null;

    private static string AutoRerouteLabel(bool enabled) => enabled ? "Auto reroute on" : "Auto reroute off";

    private void RefreshNextGates(Control container, IReadOnlyList<RouteFeature.GateCrossing> ahead)
    {
        if (container.Tag is IReadOnlyList<RouteFeature.GateCrossing> drawn && drawn.SequenceEqual(ahead)) return;
        container.Tag = ahead;
        foreach (Control row in container.Controls.Cast<Control>().ToArray()) row.Dispose();
        for (var i = 0; i < ahead.Count; i++)
        {
            var gate = ahead[i];
            var row = Row(Caption($"{i + 1:00}", 24), Caption(gate.System, color: Theme.Text));
            if (gate.State == "no_kills")
                row.Controls.Add(Caption("NO KILLS", color: Theme.Dim));
            row.Scale(new SizeF(S, S));
            Theme.Apply(row);
            container.Controls.Add(row);
        }
        container.Visible = ahead.Count > 0;
    }

    private static Control SecurityCounts(RouteService.Option option)
    {
        var counts = option.Security;
        return Row(Band(option.Path.Count - 1 - counts.Low - counts.Null, "high-sec", Theme.Good),
            Band(counts.Low, "low-sec", Theme.Warn), Band(counts.Null, "null-sec", Theme.Bad));

        static Label Band(int count, string band, Color color) => Caption($"{count:N0} {band}", color: count == 0 ? Theme.Dim : color)
            .Also(label => label.Margin = new Padding(0, 2, 12, 5));
    }

    private static string ReplaceLabel(Galaxy.SecurityCounts security) => (security.Low > 0, security.Null > 0) switch
    {
        (true, true) => "Replace via low/null-sec",
        (true, false) => "Replace via low-sec",
        (false, true) => "Replace via null-sec",
        _ => "Replace & watch"
    };

    private static string GateKind(string kind) => kind switch
    {
        "likely_camp" => "Likely camp",
        "possible_camp" => "Possible camp",
        "intel_report" => "Hostiles reported",
        "crossing" => "Crossed",
        _ => "Gate kill"
    };

    private static string GateName(GateReport report) => report.Gate.StartsWith("the ", StringComparison.Ordinal)
        ? report.Gate[4..] : report.Gate;

    private void RefreshGateEvidence(Control container, List<GateEvidenceRow> rows, IReadOnlyList<GateReport> reports)
    {
        var now = _computer.UtcNow;
        if (!rows.Select(row => row.Report).SequenceEqual(reports))
        {
            foreach (var row in rows) row.Control.Dispose();
            rows.Clear();
            foreach (var report in reports)
            {
                var row = new GateEvidenceRow(report, now);
                row.Control.Scale(new SizeF(S, S));
                Theme.Apply(row.Control);
                container.Controls.Add(row.Control);
                rows.Add(row);
            }
        }
        foreach (var row in rows) row.RefreshAge(now);
    }

    private sealed class GateEvidenceRow
    {
        internal GateReport Report { get; }
        internal Control Control { get; }
        private readonly Label _meta = Caption("");
        private readonly Label _driver = Caption("", color: Theme.Text);

        internal GateEvidenceRow(GateReport report, DateTime now)
        {
            Report = report;
            var tone = report.Kind switch
            {
                "likely_camp" => Theme.Bad,
                "crossing" => Theme.Dim,
                _ => Theme.Warn
            };
            var group = Column();
            group.Margin = new Padding(0, 9, 0, 5);
            var title = Theme.Label($"{report.System} / {GateName(report)}", Theme.Heading);
            title.MaximumSize = new Size(380, 0);
            title.Margin = new Padding(0, 0, 8, 0);
            var heading = Row(title, Theme.Badge(GateKind(report.Kind), tone));
            group.Controls.AddRange([heading, _meta, _driver]);
            _meta.Margin = new Padding(0, 2, 0, 2);
            _driver.Margin = Padding.Empty;
            _driver.Font = Theme.Small;

            var times = new ToolTip();
            group.Disposed += (_, _) => times.Dispose();
            var eventTime = report.At is { } at ? EveTime.Stamp(at) : "—";
            var observed = report.Observed is { } seen ? EveTime.Stamp(seen) : "—";
            times.SetToolTip(_meta, $"UTC\nEvent   {eventTime}\nObserved   {observed}");
            if (report.Attribution is { } credit) times.SetToolTip(_driver, credit.Credit);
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
                r.Evidence.Length == 0 ? null : r.Evidence,
                r.Elsewhere is { } system && r.ElsewhereAt is { } elsewhere ? $"Attacker kill in {system} ({EveTime.Age(elsewhere, now)})" : null
            }.OfType<string>());
            _driver.Visible = _driver.Text.Length > 0;
        }
    }

    internal static string RouteCoverageLabel(RouteService.Option option, DateTime now)
    {
        var count = $"{option.Stops.Count(stop => stop.Checked):N0}/{option.Stops.Count:N0} systems checked";
        return option.OldestCheck is { } oldest ? $"{count} · oldest {EveTime.Age(oldest, now)}" : count;
    }

    internal void ShowRouteDemo(string state = "preview", string? setBy = null, string? assistantWatch = null)
    {
        ClearHaulRoute();
        _routeMission = false;
        _routePlannerOpen = false;
        _demoFirstRun = state == "public";
        _routeOrigin = "Amamake";
        _routeDestination = "Rens";
        _routeResult = _routeConfirmation = null;
        _routeUseDetour = state is "detour" or "confirm-detour";
        _demoRoutePreference = state is "shortest" or "detour" or "confirm-detour" or "confirm-low-sec"
            ? Galaxy.RoutePreference.Shortest : Galaxy.RoutePreference.Safer;
        _demoRoute = null;
        ShowAssistantWatchDemo(assistantWatch);
        RouteService.Preview? progress = null;
        var now = DateTime.UtcNow;
        var coverage = now.AddSeconds(-20);
        var camp = new GateReport("Auga", "the Amamake gate", 1, "arrival", "likely_camp",
            now.AddMinutes(-12), now.AddMinutes(-10), "Killmails",
            "7 observed kills · 22 min span · same attackers · interdictor", "Vard", now.AddMinutes(-5));
        if (state is "preview" or "shortest" or "confirm" or "confirm-low-sec" or "public" or "detour" or "confirm-detour" or "checking")
        {
            var complete = state != "checking";
            var shortest = DemoOption(
                [(30002537, "Amamake", .44), (30002517, "Gulmorogod", .38), (30002514, "Bosboger", .32), (30002513, "Dammalin", .48)],
                camp with { System = "Gulmorogod" });
            var safer = DemoOption(
                [(30002537, "Amamake", .44), (30002506, "Osoggur", .53), (30002507, "Abudban", .73),
                    (30002512, "Alakgur", .56), (30002513, "Dammalin", .48)]);
            if (_routeUseDetour)
            {
                shortest = DemoOption(
                    [(30002537, "Amamake", .44), (30002538, "Vard", .38), (30002962, "Ezzara", .18), (30002960, "Starkman", .22),
                        (30002959, "Sifilar", .26), (30002958, "Raa", .31), (30002974, "Mehatoor", .66), (30002969, "Eredan", .70)],
                    camp with { System = "Vard" }) with
                {
                    Detour = DemoOption(
                        [(30002537, "Amamake", .44), (30002542, "Auga", .39), (30003068, "Kourmonen", .36), (30003063, "Lamaa", .36),
                            (30002957, "Tzvi", .28), (30002958, "Raa", .31), (30002974, "Mehatoor", .66), (30002969, "Eredan", .70)])
                };
                safer = DemoOption(
                    [(30002537, "Amamake", .44), (30002506, "Osoggur", .53), (30002507, "Abudban", .73), (30002509, "Odatrik", .82),
                        (30000004, "Jark", .82), (30000005, "Sasta", .81), (30000002, "Lashesih", .75), (30002973, "Lisudeh", .76), (30002969, "Eredan", .70)]);
            }
            _routeDestination = safer.Stops[^1].Name;
            var destination = safer.Path[^1];
            var preview = new RouteService.Preview(state == "public" ? null : 1, new(destination, destination, _routeDestination),
                shortest, safer, Checking: !complete);
            if (complete) _routeResult = preview;
            else progress = preview;
            if (state is "confirm" or "confirm-low-sec" or "confirm-detour") _routeConfirmation = _routeResult;

            RouteService.Option DemoOption((long Id, string Name, double Security)[] path, GateReport? report = null)
                => new(path.Select(stop => stop.Id).ToList(), path.Select((stop, index) =>
                {
                    var pending = !complete && index == path.Length - 1;
                    return new RouteService.Stop(stop.Name, stop.Security, !pending, pending ? null : coverage, pending);
                }).ToList(), report is null ? [] : [report], complete);
        }
        else
        {
            _demoRoute = new("Rens", state, state == "watching" ? 2 : null,
                state == "watching" ? ["Auga", "Rens"] : [],
                state == "watching" ? [camp,
                    new("Auga", "Rens gate", 1, "departure", "intel_report", now.AddMinutes(-3), now.AddMinutes(-2),
                        "Ink Intel", "Rens gate in Auga +3 hostiles"),
                    new("Amamake", "Vard gate", 0, "arrival", "crossing", now.AddMinutes(-1), now.AddSeconds(-58),
                        "Own log", "")] : [],
                state == "unavailable" ? "No stargate route" : null, state != "unavailable" && setBy is null)
            {
                SetBy = setBy
            };
        }
        ShowPage("Route", progress);
        _demoFirstRun = false;
    }
}
