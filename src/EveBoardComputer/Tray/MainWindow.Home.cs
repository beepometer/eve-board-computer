using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Logs;
using EveBoardComputer.Esi;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    private bool _demoFirstRun;
    private bool _demoDataFailed;
    private DateTime _nextLogProbe;
    private long? _logPilot;
    private Task<(EveLogService.GameLogState State, DateTime? LastWrite)>? _logProbe;
    private (EveLogService.GameLogState State, DateTime? LastWrite) _logState;
    private Task? _dataRetry;
    private bool _history;
    private Alert? _inboxEvent;
    private string? _routeOrigin;
    private string _routeDestination = "";
    private RouteService.Preview? _routeResult;
    private RouteService.Preview? _routeConfirmation;
    private bool _routeSaving;
    private (long CharacterId, string Destination, string Issue)? _routeWarning;
    private RouteFeature.WatchedRoute? _demoRoute;

    internal void ShowFirstRunDemo(bool failed)
    {
        _demoFirstRun = true;
        _demoDataFailed = failed;
        ShowPage("Home");
    }

    internal void ShowConnectedDemo()
    {
        _demoFirstRun = false;
        ShowPage("Home");
    }

    private Control HomePage()
    {
        var page = Page();
        var characters = Characters();
        var pilot = Followed(characters);
        page.Controls.Add(Heading(pilot is null ? "Get started" : "Home"));

        if (pilot is not null)
        {
            var profile = Column(card: true);
            var name = Theme.Label(pilot.Name, Theme.Title).Also(l => l.Margin = new Padding(0, 2, 0, 4));
            var location = Caption("Locating pilot…");
            if (characters.Count == 1)
                profile.Controls.Add(name);
            else
            {
                var picker = new ComboBox
                {
                    DropDownStyle = ComboBoxStyle.DropDownList, Width = 245,
                    AccessibleName = "Followed pilot", Margin = new Padding(0, 8, 0, 4),
                    DisplayMember = nameof(StoredCharacter.Name), DataSource = characters.ToArray()
                };
                picker.SelectedItem = pilot;
                picker.SelectionChangeCommitted += (_, _) =>
                {
                    if (picker.SelectedItem is StoredCharacter selected && Set(c => c.Character = selected.Name))
                    {
                        _routeResult = _routeConfirmation = null;
                        _routeOrigin = null;
                        _routeDestination = "";
                        _computer.Feature<PositionFeature>()?.CheckOnlineSoon();
                        ShowPage("Home");
                    }
                    else picker.SelectedItem = pilot;
                };
                profile.Controls.Add(picker);
            }
            profile.Controls.Add(location);
            _refreshPage += () =>
            {
                var summary = _computer.Summary;
                var matches = string.Equals(summary.Character, pilot.Name, StringComparison.OrdinalIgnoreCase);
                location.Text = !summary.Active ? "Inactive instance"
                    : !matches ? "Locating pilot…"
                    : summary.System is { } system ? (summary.Online ? system : $"{system} · Last known")
                    : summary.Online ? "Online" : "Offline";
            };
            page.Controls.Add(profile);
        }

        var readiness = Column(card: true);
        if (pilot is null) readiness.Controls.Add(Row(Field("EVE account"), Action("Connect EVE", LoginAsync, primary: true)));
        var dataStatus = Caption("Checking…").Also(l => l.Margin = new Padding(0, 12, 14, 0));
        var retry = Action("Retry", RetryDataAsync);
        var meter = new ProgressBar { Width = 245, Height = 7, Margin = new Padding(122, 0, 0, 8), MarqueeAnimationSpeed = 30 };
        readiness.Controls.Add(Row(Field("Static data"), dataStatus, retry));
        readiness.Controls.Add(meter);
        var logStatus = Caption("Waiting for EVE").Also(l => l.Margin = new Padding(0, 12, 14, 0));
        if (pilot is not null) readiness.Controls.Add(Row(Field("Combat logs"), logStatus));
        page.Controls.Add(readiness);

        Button? route = null;
        if (pilot is not null)
        {
            var warning = Column(card: true);
            var cue = Section("No active warning");
            var evidence = Caption("", color: Theme.Dim);
            var warningAction = Action("View event", () =>
            {
                if (TopWarning(pilot) is { } current) ShowInboxEvent(current);
            });
            warning.Controls.AddRange([cue, evidence, warningAction]);
            page.Controls.Add(warning);
            route = Action("Check route", () => ShowPage("Route"), primary: true);
            page.Controls.Add(Row(route, Action("Inbox", () => ShowInbox()), Action("Review last fight", ReviewLastFight)));

            _refreshPage += () =>
            {
                var alert = TopWarning(pilot);
                cue.Text = alert switch
                {
                    { RuleId: "route.camp_ahead" or "threat.camp", Subject: { } gate } => $"Likely camp · {gate}",
                    { RuleId: "fight.player" } => "Player contact",
                    { RuleId: "fight.tackle" } => "Warp tackle attempt",
                    _ => "No active warning"
                };
                cue.ForeColor = alert is null ? Theme.Dim : Theme.Warn;
                evidence.Text = alert is null ? "" : WarningEvidence(alert);
                evidence.Visible = warningAction.Visible = alert is not null;
            };
        }

        _refreshPage += () =>
        {
            var demoDownload = _computer.IsDemo && _demoFirstRun && !_demoDataFailed;
            var progress = demoDownload ? "Downloading · 42%" : _setup.Progress;
            var percent = demoDownload ? 42 : _setup.DownloadPercent;
            var failed = _computer.IsDemo ? _demoFirstRun && _demoDataFailed : _setup.DownloadProblem is not null;
            var sdeReady = _computer.IsDemo ? !_demoFirstRun : _setup.SdeInstalled;
            var allDataReady = sdeReady && (_computer.IsDemo || _setup.StaticsInstalled);
            var starting = !_computer.IsDemo && !_computer.WhenActive.IsCompleted;
            dataStatus.Text = percent is { } percentDone && progress is not null ? $"Downloading · {percentDone}%"
                : progress ?? (failed ? "Download failed" : allDataReady ? "Ready" : starting ? "Starting…" : "Waiting for download");
            dataStatus.ForeColor = progress is not null ? Theme.Cyan : failed ? Theme.Bad : allDataReady ? Theme.Good : Theme.Dim;
            retry.Visible = progress is null && failed;
            meter.Visible = progress is not null;
            if (progress is not null)
            {
                meter.Style = percent is null ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
                if (percent is { } value) meter.Value = value;
            }
            if (route is not null) route.Enabled = sdeReady;

            if (pilot is null) return;
            RefreshLogState(pilot);
            var (state, lastWrite) = _logState;
            logStatus.Text = state switch
            {
                EveLogService.GameLogState.Detected => $"Detected · {Age(lastWrite!.Value)}",
                EveLogService.GameLogState.Unreadable => "Unreadable",
                _ => "Waiting for EVE"
            };
            logStatus.ForeColor = state switch
            {
                EveLogService.GameLogState.Detected => Theme.Good,
                EveLogService.GameLogState.Unreadable => Theme.Warn,
                _ => Theme.Dim
            };
        };
        return page;
    }

    private void RefreshLogState(StoredCharacter pilot)
    {
        if (_computer.IsDemo)
        {
            _logState = (EveLogService.GameLogState.Detected, DateTime.UtcNow.AddSeconds(-14));
            return;
        }

        if (_logPilot != pilot.CharacterId)
        {
            _logPilot = pilot.CharacterId;
            _logProbe = null;
            _logState = default;
            _nextLogProbe = DateTime.MinValue;
        }
        if (_logProbe is { IsCompleted: true } completed)
        {
            _logState = completed.IsCompletedSuccessfully ? completed.Result : (EveLogService.GameLogState.Unreadable, null);
            _logProbe = null;
        }
        if (_logProbe is not null || DateTime.UtcNow < _nextLogProbe) return;
        _nextLogProbe = DateTime.UtcNow.AddSeconds(12);
        _logProbe = Task.Run(() => _logs.GameLogReadiness(pilot.CharacterId, pilot.Name));
    }

    private Task RetryDataAsync()
    {
        if (_computer.IsDemo) return Task.CompletedTask;
        return _dataRetry is { IsCompleted: false } ? _dataRetry : (_dataRetry = RetryAsync());

        async Task RetryAsync()
        {
            if (!_computer.Summary.Active)
            {
                Feedback("Open the active instance", Theme.Warn);
                return;
            }
            try { await Task.Run(() => _setup.EnsureRequiredAsync(_lifetime.Token), _lifetime.Token); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or TimeoutException or OperationCanceledException)
            {
                // DataSetup retains the failure for the inline Retry state and diagnostics.
            }
            if (!IsDisposed) _refreshPage?.Invoke();
        }
    }

    private Alert? TopWarning(StoredCharacter pilot)
    {
        if (_computer.IsDemo) return DemoCamp();
        var fix = _computer.ForCharacter(null, value => value);
        if (fix.Who?.CharacterId != pilot.CharacterId || !fix.Online) return null;
        var watched = WatchedRoute(pilot.CharacterId);
        var ahead = watched?.Reports.Where(r => r.Jumps <= 1 && r.Kind == "likely_camp").Select(r => r.Gate).ToHashSet();
        var now = DateTime.UtcNow;
        return _computer.Recent(80, now.AddMinutes(-10))
            .Where(a => a.CharacterId == pilot.CharacterId && a.Priority >= 2 && (a.RuleId switch
            {
                "fight.player" or "fight.tackle" => a.Time >= now.AddSeconds(-20),
                "route.camp_ahead" => a.Subject is not null && ahead?.Contains(a.Subject) == true,
                "threat.camp" => a.SystemId == fix.SystemId,
                _ => false
            }))
            .OrderByDescending(a => a.RuleId is "fight.player" or "fight.tackle")
            .ThenByDescending(a => a.Time)
            .FirstOrDefault();
    }

    private static Alert DemoCamp() => new(DateTime.UtcNow.AddMinutes(-2), 2, "intel",
        "Three ship losses at the Amamake gate in Auga.", RuleId: "route.camp_ahead", SystemId: 30002537, Subject: "Amamake gate",
        Payload: JsonSerializer.SerializeToElement(new { kills = 3, jumps = 1 }));

    private string WarningEvidence(Alert alert)
    {
        var age = Age(alert.Payload is { ValueKind: JsonValueKind.Object } evidence
            && evidence.TryGetProperty("last_kill", out var stamp) && stamp.TryGetDateTime(out var lastKill)
            ? lastKill : alert.Time);
        if (alert.RuleId is "route.camp_ahead" or "threat.camp")
        {
            var system = _computer.IsDemo ? "Auga" : alert.SystemId is { } id
                ? _computer.ForCharacter(null, pilot => pilot.Sde?.Systems.GetValueOrDefault(id)?.Name) : null;
            if (system is not null) return $"{system} · {age}";
        }
        return $"{alert.Subject ?? alert.Text} · {age}";
    }

    internal static string Age(DateTime time)
    {
        var age = DateTime.UtcNow - time;
        return age.TotalMinutes < 1 ? "just now"
            : age.TotalHours < 1 ? $"{(int)age.TotalMinutes} min ago"
            : time.ToLocalTime().ToString(age.TotalDays < 1 ? "HH:mm" : "MMM d, HH:mm");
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

    private Control RoutePage()
    {
        var page = Page();
        page.Controls.Add(Heading("Check route"));
        var pilot = Followed(Characters());
        if (pilot is null)
        {
            page.Controls.Add(Action("Connect EVE", LoginAsync, primary: true));
            return page;
        }
        var liveFix = _computer.FollowedPilot;
        var from = liveFix.Who?.CharacterId == pilot.CharacterId ? liveFix.SystemName : null;
        var launch = Column(card: true);
        launch.Controls.Add(Section(pilot.Name));
        var origin = Input("Origin", _routeOrigin ?? (_computer.IsDemo ? "Amamake" : from), 206);
        var destination = Input("Destination", _routeDestination, 360);
        var watch = Column(card: true);
        var watchTitle = RouteTitle("");
        var watchState = Caption("");
        var watchPath = Caption("");
        var watchEvidence = Caption("", color: Theme.Warn);
        watch.Controls.AddRange([watchTitle, watchState, watchPath, watchEvidence]);
        Button? set = null;
        var routeHint = Caption("", color: Theme.Warn);
        var previewReports = new List<(Label Label, GateReport Report)>();
        Button check = null!;
        check = Action("Check", CheckAsync, primary: true);
        launch.Controls.Add(Row(Field("Origin"), origin));
        launch.Controls.Add(Row(Field("Destination"), destination, check));
        page.Controls.Add(launch);
        page.Controls.Add(watch);

        Control? results = null;
        if (_routeResult is { } result && result.CharacterId == pilot.CharacterId)
            page.Controls.Add(results = PreviewCard(result));

        origin.TextChanged += (_, _) => Edited();
        destination.TextChanged += (_, _) => Edited();
        destination.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && check.Enabled)
            {
                e.SuppressKeyPress = true;
                check.PerformClick();
            }
        };
        _refreshPage = Update;

        void Edited()
        {
            _routeOrigin = origin.Text.Trim();
            _routeDestination = destination.Text.Trim();
            _routeResult = _routeConfirmation = null;
            if (results is not null) results.Visible = false;
            Feedback(null);
            Update();
        }

        PilotFix? CurrentFix()
        {
            var fix = _computer.FollowedPilot;
            return fix.Who?.CharacterId == pilot.CharacterId ? fix : null;
        }

        string? Blocked(RouteService.Preview preview)
        {
            if (_computer.IsDemo) return null;
            if (!_computer.Summary.Active) return "Open the active instance";
            var fix = CurrentFix();
            if (fix is null) return "Followed pilot changed";
            if (!fix.Online) return "Pilot offline";
            if (fix.SystemId != preview.Path[0]) return "Origin differs from pilot location";
            if (!fix.Who!.Scopes.Contains(CharacterDataService.WaypointScope)) return "Reconnect EVE for waypoint access";
            return null;
        }

        void Update()
        {
            var current = CurrentFix();
            if (_routeOrigin is null && origin.TextLength == 0 && current?.SystemName is { } known)
                origin.Text = known;
            check.Enabled = origin.Enabled && !_routeSaving && destination.Text.Trim().Length > 0
                && (origin.Text.Trim().Length > 0 || current?.SystemId > 0);
            if (set is not null && _routeResult is { } preview)
            {
                var why = Blocked(preview);
                set.Enabled = why is null && !_routeSaving;
                routeHint.Text = why ?? "";
                routeHint.Visible = why is not null;
            }
            foreach (var (label, evidence) in previewReports) label.Text = GateText(evidence);

            var armed = WatchedRoute(pilot.CharacterId);
            var warning = _routeWarning is { } issue && issue.CharacterId == pilot.CharacterId ? issue : ((long, string, string)?)null;
            watch.Visible = armed is not null || warning is not null;
            watchTitle.Text = warning?.Item2 ?? armed?.Destination ?? "";
            var state = warning is not null ? "unavailable" : armed?.State;
            var feed = _computer.Feature<KillfeedFeature>()?.PhoneCoverage();
            watchState.Text = state is null ? "" : string.Join(" · ", new[]
            {
                state is "unavailable" or "pending" or "paused" ? "Destination set" : null,
                WatchLabel(state), warning?.Item3 ?? armed?.Issue,
                state == "watching" && !_computer.IsDemo && feed?.State == "gap" ? "Killfeed gap" : null
            }.OfType<string>().Distinct());
            watchState.ForeColor = state is "watching" or "arrived" ? Theme.Good : Theme.Warn;
            watchPath.Text = armed is { State: "watching", Ahead.Count: > 0 }
                ? string.Join(" → ", armed.Ahead) : "";
            watchPath.Visible = watchPath.Text.Length > 0;
            watchEvidence.Text = armed?.Reports.FirstOrDefault() is { } report ? GateText(report) : "";
            watchEvidence.Visible = watchEvidence.Text.Length > 0;
        }

        async Task CheckAsync()
        {
            var fix = CurrentFix();
            if (fix is null)
            {
                Feedback("Locating pilot…", Theme.Warn);
                return;
            }
            _routeOrigin = origin.Text.Trim();
            _routeDestination = destination.Text.Trim();
            var from = _routeOrigin;
            var to = _routeDestination;
            origin.Enabled = destination.Enabled = check.Enabled = false;
            Feedback("Checking route…");
            try
            {
                var preview = await Task.Run(async () =>
                {
                    var ct = _lifetime.Token;
                    var sde = await _services.GetRequiredService<SdeService>().GetAsync(ct);
                    return await RouteService.CheckAsync(fix, from, to, sde, _services.GetRequiredService<SearchService>(),
                        _services.GetRequiredService<ZkillClient>(), _services.GetRequiredService<GameplayService>(), ct);
                }, _lifetime.Token);
                if (page.IsDisposed) return;
                if (CurrentFix() is null)
                {
                    Feedback("Followed pilot changed", Theme.Warn);
                    return;
                }
                _routeResult = preview;
                ShowPage("Route");
            }
            catch (Exception ex) when (ToolRunner.Describe(ex) is not null)
            {
                if (!page.IsDisposed) Feedback(ex is ToolUserException ? ex.Message : "Route check unavailable", Theme.Bad);
            }
            finally
            {
                if (!page.IsDisposed)
                {
                    origin.Enabled = destination.Enabled = true;
                    Update();
                }
            }
        }

        Control PreviewCard(RouteService.Preview route)
        {
            var results = Column(card: true);
            results.Controls.Add(RouteTitle($"{route.Stops[0].Name} → {route.Target.Name}"));
            results.Controls.Add(Caption($"{route.Path.Count - 1} {((route.Path.Count == 2) ? "jump" : "jumps")} · Shorter route · {(route.Complete ? "Last hour" : "Partial killfeed")}"));
            foreach (var report in route.Reports)
            {
                var label = Caption(GateText(report), color: Theme.Warn);
                previewReports.Add((label, report));
                results.Controls.Add(label);
            }
            if (route.Path.Count > 1 && route.Reports.Count == 0 && route.Complete)
                results.Controls.Add(Caption("No gate reports"));

            if (_routeConfirmation == route)
            {
                results.Controls.Add(Section("Replace waypoints"));
                results.Controls.Add(Caption($"{route.Pilot} → {route.Target.Name}", color: Theme.Text));
                results.Controls.Add(Row(set = Action("Replace & watch", () => ConfirmAsync(route), primary: true),
                    Action("Cancel", () => { _routeConfirmation = null; ShowPage("Route"); })));
            }
            else
            {
                set = Action("Set destination & watch", () => { _routeConfirmation = route; ShowPage("Route"); }, primary: true);
                results.Controls.Add(set);
            }
            results.Controls.Add(routeHint);
            foreach (var stop in route.Stops.Skip(1))
                results.Controls.Add(stop.Checked
                    ? Row(Field(stop.Name, 210), Field(stop.Security.ToString("0.0"), 58))
                    : Row(Field(stop.Name, 210), Field(stop.Security.ToString("0.0"), 58), Field("Partial coverage", 170)));
            return results;
        }

        async Task ConfirmAsync(RouteService.Preview preview)
        {
            if (_routeSaving || _routeConfirmation != preview || Blocked(preview) is not null) return;
            if (_computer.IsDemo) return;
            if (Followed(Characters())?.CharacterId != preview.CharacterId)
            {
                Feedback("Followed pilot changed", Theme.Warn);
                return;
            }
            _routeSaving = true;
            _routeWarning = null;
            origin.Enabled = destination.Enabled = false;
            Update();
            Feedback("Setting destination…");
            var accepted = false;
            try
            {
                var outcome = await RouteService.SetAndWatchAsync(_services.GetRequiredService<CharacterDataService>(),
                    _services.GetRequiredService<IBoardComputerView>(), preview.CharacterId, preview.Target, _lifetime.Token, path: preview.Path);
                if (outcome is RouteService.WatchFailure error)
                    _routeWarning = (preview.CharacterId, preview.Target.Name, error.Outcome == "uncertain" ? "Watch unconfirmed" : error.Note);
                _routeResult = _routeConfirmation = null;
                _routeOrigin = null;
                accepted = true;
            }
            catch (Exception ex) when (ToolRunner.Describe(ex) is not null)
            {
                if (!page.IsDisposed)
                    Feedback(ex switch
                    {
                        NotLoggedInException => "Reconnect EVE for waypoint access",
                        EsiApiException { StatusCode: 0 or >= 500 } or TaskCanceledException => "Waypoint unconfirmed",
                        _ => "Waypoint failed"
                    }, Theme.Bad);
            }
            finally
            {
                _routeSaving = false;
                if (accepted && !IsDisposed && _page == "Route") ShowPage("Route");
                else if (!page.IsDisposed)
                {
                    origin.Enabled = destination.Enabled = true;
                    Update();
                }
            }
        }

        return page;
    }

    private static Label RouteTitle(string text) => Section(text).Also(l => l.MaximumSize = new Size(PageWidth - 40, 0));

    private static string GateText(GateReport report)
    {
        var kind = report.Kind switch
        {
            "likely_camp" => "Likely camp",
            "possible_camp" => "Possible camp",
            "repeated_kills" => "Repeated kills",
            _ => "Gate kill"
        };
        var distance = report.Jumps == 0 ? "Here" : $"{report.Jumps} {(report.Jumps == 1 ? "jump" : "jumps")}";
        var gate = report.Gate.StartsWith("the ", StringComparison.Ordinal) ? report.Gate[4..] : report.Gate;
        return $"{kind} · {report.System}, {gate} · {report.Side} · {distance} · {(report.At is { } at ? Age(at) : "Time unavailable")}";
    }

    internal void ShowRouteDemo(string state = "preview")
    {
        _routeDestination = "Rens";
        _routeResult = _routeConfirmation = null;
        _demoRoute = null;
        var camp = new GateReport("Auga", "the Amamake gate", 1, "arrival", "repeated_kills", DateTime.UtcNow.AddMinutes(-4));
        if (state is "preview" or "confirm")
        {
            _routeResult = new RouteService.Preview(1, "Demo Pilot", new(30002510, 30002510, "Rens"),
                [30002544, 30002537, 30002510],
                [new("Amamake", 0.4, true), new("Auga", 0.4, true), new("Rens", 0.9, false)], [camp], false);
            if (state == "confirm") _routeConfirmation = _routeResult;
        }
        else
        {
            _demoRoute = new("Rens", state, state == "watching" ? 2 : null,
                state == "watching" ? ["Auga", "Rens"] : [],
                state == "watching" ? [camp with { Kind = "likely_camp" }] : [],
                state == "unavailable" ? "No stargate route" : null);
        }
        ShowPage("Route");
    }

    internal void ShowInbox(bool history = false)
    {
        _history = history;
        _inboxEvent = null;
        ShowPage("Inbox");
    }

    private void ShowInboxEvent(Alert item)
    {
        _inboxEvent = item;
        ShowPage("Inbox");
    }

    private Control InboxPage()
    {
        var page = Page();
        page.Controls.Add(Heading("Inbox"));
        page.Controls.Add(Row(Action("Recent", () => ShowInbox(), primary: !_history && _inboxEvent is null),
            Action("History", () => ShowInbox(history: true), primary: _history && _inboxEvent is null)));
        var events = Column();
        page.Controls.Add(events);
        Alert? latest = null;
        var initialized = false;
        RefreshEvents();
        if (_inboxEvent is null) _refreshPage = RefreshEvents;
        return page;

        void RefreshEvents()
        {
            IEnumerable<Alert> source = _computer.Recent(100);
            if (_computer.IsDemo) source = source.Append(DemoCamp());
            var shown = _inboxEvent is { } selected ? [selected] : source.Reverse()
                .Where(a => _history || a.Priority > 0).Take(_history ? 40 : 20).ToArray();
            var first = shown.FirstOrDefault();
            if (initialized && (first == latest || _computer.IsDemo)) return;
            initialized = true;
            latest = first;
            events.SuspendLayout();
            foreach (Control child in events.Controls.Cast<Control>().ToArray()) child.Dispose();
            if (shown.Length == 0) events.Controls.Add(Caption("No events"));

            foreach (var alert in shown)
            {
                var card = Column(card: true);
                var label = alert.Kind switch
                {
                    "market" when alert.RuleId is "contract.first" or "contract.find" => "Contract watch",
                    "skills" => "Skills",
                    "intel" or "kill" => "Intel",
                    "combat" => "Combat",
                    "debrief" => "Fight review",
                    _ => char.ToUpperInvariant(alert.Kind[0]) + alert.Kind[1..]
                };
                var color = alert.Priority >= 2 ? Theme.Warn : Theme.Dim;
                card.Controls.Add(Caption($"{label}  ·  {alert.Time.ToLocalTime():MMM d, HH:mm}", color: color));
                card.Controls.Add(Caption(alert.Text, color: Theme.Text));
                if (AlertActionFor(alert) is { } action)
                    card.Controls.Add(Action(action.Label, () => OpenAlert(alert)));
                if (alert.RuleId == "debrief.fight")
                    card.Controls.Add(Action("Review fight", () => ShowReviewEvent(alert)));
                events.Controls.Add(card);
            }
            if (!_updating)
            {
                events.Scale(new SizeF(S, S));
                Theme.Apply(events);
            }
            events.ResumeLayout();
        }
    }

    internal async Task AnalyzeClipboardAsync()
    {
        if (_clipboard is null) return;
        var result = _clipboard.AnalyzeClipboardAsync();
        ShowInbox(history: true);
        Feedback("Analyzing clipboard…");
        var error = await result;
        if (IsDisposed) return;
        if (_page == "Inbox" && _inboxEvent is null && _history)
        {
            _refreshPage?.Invoke();
            Feedback(error, Theme.Warn);
        }
    }

    internal void OpenEvent(Alert alert) => ShowInboxEvent(alert);

    private Debrief? _reviewEvent;

    internal void ReviewLastFight()
    {
        _reviewEvent = null;
        ShowPage("Review");
    }

    private void ShowReviewEvent(Alert alert)
    {
        if (alert.Payload is { ValueKind: JsonValueKind.Object } payload && payload.TryGetProperty("id", out var id)
            && id.ValueKind == JsonValueKind.String && id.GetString() is { } key
            && _computer.Feature<TrustFeature>()?.Debriefs.Find(key) is { } fight)
        {
            _reviewEvent = fight;
            ShowPage("Review");
        }
        else Feedback("Fight record unavailable", Theme.Warn);
    }

    private Control ReviewPage()
    {
        var page = Page();
        page.Controls.Add(Heading(_reviewEvent is null ? "Last fight" : "Fight review"));
        var pilot = Followed(Characters());
        var fight = _reviewEvent ?? (_computer.IsDemo ? DemoFight() : _computer.Feature<TrustFeature>()?.Debriefs.All()
            .Where(d => pilot is null || d.Encounter?.CharacterId == pilot.CharacterId)
            .MaxBy(d => d.End));
        var card = Column(card: true);
        page.Controls.Add(card);
        if (fight is null)
        {
            card.Controls.Add(Caption("No recorded fights"));
            return page;
        }

        var character = Characters().FirstOrDefault(p => p.CharacterId == fight.Encounter?.CharacterId)?.Name;
        var title = string.Join(" · ", new[] { fight.Ship, fight.System }.OfType<string>());
        card.Controls.Add(Section(title.Length == 0 ? "Combat log" : title));
        card.Controls.Add(Caption(string.Join(" · ", new[] { character, fight.Start.ToLocalTime().ToString("MMM d, HH:mm"),
            DebriefBuilder.Duration(fight.Duration) }.OfType<string>())));
        var outcome = fight.Lost ? "Ship lost" : fight.Ending;
        card.Controls.Add(Row(Field("Outcome"), Caption(outcome, color: fight.Lost ? Theme.Bad : Theme.Text)
            .Also(l => l.Margin = new Padding(0, 12, 0, 0))));
        card.Controls.Add(Row(Field("Damage taken"), Field(fight.DamageIn.ToString("N0"), 105),
            Field("Damage dealt"), Field(fight.DamageOut.ToString("N0"), 105)));
        if (fight.ClosestCall is { } estimate)
            card.Controls.Add(Row(Field("Tank estimate"), Caption(estimate, 480).Also(l => l.Margin = new Padding(0, 12, 0, 0))));

        if (fight.Calls.Count > 0)
        {
            var timeline = Column(card: true);
            timeline.Controls.Add(Section("Timeline"));
            foreach (var call in fight.Calls.OrderBy(c => c.At))
                timeline.Controls.Add(Row(Field(call.At.ToLocalTime().ToString("HH:mm:ss"), 78),
                    Caption(call.Said, 500, Theme.Text).Also(l => l.Margin = new Padding(0, 12, 0, 4))));
            page.Controls.Add(timeline);
        }
        return page;
    }

    private static Debrief DemoFight()
    {
        var start = DateTime.UtcNow.AddMinutes(-18);
        return new Debrief("demo", start, start.AddSeconds(43), "Confessor", "Amamake", 1840, 1260, 0.31, "Armor about 48%",
            start.AddSeconds(35), "Warped out", true, start.AddSeconds(43),
            [new(start.AddSeconds(5), "fight.player", "Player contact · Svipul", "fact", null),
             new(start.AddSeconds(13), "fight.tackle", "Warp scramble attempt · Hostile Pilot", "fact", null)], []);
    }
}
