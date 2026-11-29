using System.Drawing;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Forms;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Logs;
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
    private RouteResult? _routeResult;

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
                        _routeResult = null;
                        _routeOrigin = null;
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
        var ahead = _computer.Feature<RouteFeature>()?.Watch.Ahead(1).FirstOrDefault()?.System;
        var now = DateTime.UtcNow;
        return _computer.Recent(80, now.AddMinutes(-10))
            .Where(a => a.Priority >= 2 && (a.RuleId switch
            {
                "fight.player" or "fight.tackle" => a.Time >= now.AddSeconds(-20),
                "route.camp_ahead" => ahead is not null && a.SystemId == ahead,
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
        var age = Age(alert.Time);
        if (alert.RuleId is "route.camp_ahead" or "threat.camp"
            && alert.Payload is { ValueKind: JsonValueKind.Object } fields
            && fields.TryGetProperty("kills", out var count) && count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var kills))
        {
            var system = _computer.IsDemo ? "Auga" : alert.SystemId is { } id
                ? _computer.ForCharacter(null, pilot => pilot.Sde?.Systems.GetValueOrDefault(id)?.Name) : null;
            if (system is not null) return $"{system} · {kills} {(kills == 1 ? "ship loss" : "ship losses")} · {age}";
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

    private sealed record RouteResult(string From, string To, int Jumps,
        [property: JsonPropertyName("window_coverage")] string Coverage, RouteSystem[] Systems);

    private sealed record RouteSystem(int Jump, string System, double? Security, string Risk,
        [property: JsonPropertyName("last_kill")] DateTime? LastKill,
        [property: JsonPropertyName("window_coverage")] string Coverage);

    private Control RoutePage()
    {
        var page = Page();
        page.Controls.Add(Heading("Check route"));
        var launch = Column(card: true);
        var summary = _computer.Summary;
        var system = string.Equals(summary.Character, Followed(Characters())?.Name, StringComparison.OrdinalIgnoreCase)
            ? summary.System : null;
        var origin = Input("Origin", _routeOrigin ?? system, 206);
        var destination = Input("Destination", _routeDestination, 206);
        Button check = null!;
        check = Action("Check", CheckAsync, primary: true);
        launch.Controls.Add(Row(Field("Origin"), origin));
        launch.Controls.Add(Row(Field("Destination"), destination, check));
        page.Controls.Add(launch);
        if (_routeResult is { } result) AddResult(result);

        void Update()
        {
            check.Enabled = origin.Enabled && origin.Text.Trim().Length > 0 && destination.Text.Trim().Length > 0;
        }
        origin.TextChanged += (_, _) => Update();
        destination.TextChanged += (_, _) => Update();
        destination.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && check.Enabled)
            {
                e.SuppressKeyPress = true;
                check.PerformClick();
            }
        };
        Update();

        async Task CheckAsync()
        {
            _routeDestination = destination.Text.Trim();
            var from = _routeOrigin = origin.Text.Trim();
            origin.Enabled = destination.Enabled = check.Enabled = false;
            Feedback("Checking route…");
            try
            {
                var (answer, failed) = await ToolRunner.WithErrorTrackingAsync(() => new ValueTask<string>(Task.Run(() => StrategyTools.RouteDanger(
                    _services.GetRequiredService<SdeService>(), _services.GetRequiredService<InfrastructureService>(),
                    _services.GetRequiredService<UniverseService>(), _services.GetRequiredService<SearchService>(),
                    _services.GetRequiredService<ZkillClient>(), _services.GetRequiredService<HazardPriorService>(),
                    from, _routeDestination, ct: _lifetime.Token), _lifetime.Token)));
                if (page.IsDisposed) return;
                if (failed)
                {
                    Feedback(answer, Theme.Bad);
                    return;
                }
                _routeResult = JsonSerializer.Deserialize<RouteResult>(answer, JsonSerializerOptions.Web);
                ShowPage("Route");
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

        void AddResult(RouteResult route)
        {
            var results = Column(card: true);
            results.Controls.Add(Section($"{route.From} → {route.To}"));
            results.Controls.Add(Caption($"{route.Jumps} {(route.Jumps == 1 ? "jump" : "jumps")} · {(route.Coverage == "complete" ? "Complete coverage" : "Partial coverage")}"));
            foreach (var leg in route.Systems.Skip(1))
            {
                var risk = leg.Risk.Length == 0 ? leg.Coverage : char.ToUpperInvariant(leg.Risk[0]) + leg.Risk[1..];
                var color = leg.Risk is "likely gate camp" or "high" ? Theme.Warn : Theme.Dim;
                var stamp = leg.LastKill is { } time ? $" · Last kill {Age(time).ToLowerInvariant()}" : "";
                results.Controls.Add(Row(Field($"{leg.Jump}   {leg.System}  {leg.Security:0.0}", 218),
                    Caption(risk + stamp, 360, color).Also(l => l.Margin = new Padding(0, 12, 0, 0))));
            }
            page.Controls.Add(results);
        }

        return page;
    }

    internal void ShowRouteDemo()
    {
        _routeDestination = "Rens";
        _routeResult = new RouteResult("Amamake", "Rens", 3, "partial",
        [
            new(0, "Amamake", 0.4, "high", DateTime.UtcNow.AddMinutes(-15), "complete"),
            new(1, "Osoggur", 0.5, "likely gate camp", DateTime.UtcNow.AddMinutes(-4), "complete"),
            new(2, "Abudban", 0.7, "limited data", null, "partial"),
            new(3, "Rens", 0.9, "quiet", null, "complete")
        ]);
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
                if (TradingTarget(alert) is { } target)
                    card.Controls.Add(Action("Review order", () => OpenTradingOrder(target.Pilot, target.Order)));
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

    internal void OpenEvent(Alert alert)
    {
        if (TradingTarget(alert) is { } target) OpenTradingOrder(target.Pilot, target.Order);
        else ShowInboxEvent(alert);
    }

    private static (long Pilot, long Order)? TradingTarget(Alert alert)
        => alert.RuleId is "market.outbid" or "market.undercut" && alert.Payload is { ValueKind: JsonValueKind.Object } payload
            && payload.TryGetProperty("pilot_id", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var pilot)
            && payload.TryGetProperty("order_id", out var o) && o.ValueKind == JsonValueKind.Number && o.TryGetInt64(out var order)
            ? (pilot, order) : null;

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
