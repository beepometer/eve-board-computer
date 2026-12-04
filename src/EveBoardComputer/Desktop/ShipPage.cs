using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.Setup;
using EveBoardComputer.WebUi;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal sealed class ShipPage(BoardData data, Action<string> navigate, Action<Alert> openEvent,
    Action<string?, string?, RouteOptions?> openRoute, Action<long, long> openOrder, Action<string> openFight,
    Action<Func<Task>> run, Action<string?> feedback, CancellationToken stop)
{
    internal StackPanel View { get; } = Page();
    private string? _previous, _hull;
    private long _pilotId;
    private const string ShipScope = "esi-location.read_ship_type.v1";
    private bool _reading, _confirmed, _signingIn;
    private DateTime _nextRead;
    private bool? _dataReady;
    private bool _checkingData;
    private string? _demoPilot;

    internal void Refresh()
    {
        var computer = data.Computer;
        var pilot = data.Pilots.FirstOrDefault(p => p.Name == _demoPilot) ?? data.Pilot;
        if (pilot is null) { Setup(); return; }
        var now = data.Now;
        var fix = computer.FollowedPilot;
        var demo = data.Demo;
        bool docked = data.Sample == "ship-docked-confessor", charge = data.Sample == "ship-undock-no-charges";
        bool camp = data.Sample is "ship" or "ship-maximized";
        var reroute = data.Sample?.StartsWith("ship-reroute-") == true ? data.Sample["ship-reroute-".Length..] : null;
        var route = computer.Feature<RouteFeature>();
        var match = demo || fix.Who?.CharacterId == pilot.CharacterId;
        var online = computer.Summary.Active && match && (demo || fix.Online);
        if (_pilotId != pilot.CharacterId)
        {
            _pilotId = pilot.CharacterId;
            _nextRead = DateTime.MinValue; _hull = null; _confirmed = false;
        }
        if (!demo && !_reading && match && computer.Summary.Active && now >= _nextRead && pilot.Scopes.Contains(ShipScope))
            run(() => ReadHull(pilot));
        var ownedFix = computer.PilotFixFor(pilot.CharacterId);
        var watch = demo ? docked ? null : reroute is null ? BoardSample.ShipRoute(camp, now) : BoardSample.RerouteWatch(reroute)
            : ownedFix.Who is null ? null : route?.View(ownedFix);
        var notices = new List<RouteFeature.RouteNotice>();
        if (data.Multibox) notices.Add(BoardSample.Reroute("auto") with { PilotId = 3, Pilot = "Demo Scout" });
        else if (reroute is not null) notices.Add(BoardSample.Reroute(reroute));
        else if (!demo)
            foreach (var p in data.Pilots)
                if (route?.RerouteView(computer.PilotFixFor(p.CharacterId)) is { } r)
                    notices.AddRange(new[] { r.Warning, r.AvoidedCamp, r.Change }.OfType<RouteFeature.RouteNotice>());
        var alert = demo ? data.Multibox ? BoardSample.Tackle(now) : charge ? BoardSample.UndockCharge(now)
            : camp ? BoardSample.Camp(now) : null : computer.LiveAlert;
        var position = ShipProjection.ShipPosition(fix, now, computer.Summary.Active, match, demo ? docked : null);
        var hull = demo ? docked || charge ? "Confessor" : "Vexor" : !match ? null
            : _hull is null ? _reading ? "Checking…" : null : online && _confirmed ? _hull : $"{_hull} · Last known";
        var orders = data.Orders;
        var exceptions = orders.SelectMany(p => p.Items).Take(2).ToArray();
        var order = exceptions.Length == 1 ? exceptions[0] : null;
        var fight = data.Encounters().FirstOrDefault();
        var ship = ShipProjection.Build(now, data.Sample == "ship-muted" ? now.AddMinutes(30) : computer.AlertsMutedUntil,
            alert, position, hull, demo ? docked ? "Amarr" : reroute is null ? "Amamake" : "Vard" : match ? fix.SystemName : null,
            demo ? docked ? 0.9 : 0.4 : fix.Sde?.Systems.GetValueOrDefault(fix.SystemId)?.Security, online, watch,
            notices.FirstOrDefault(n => n.PilotId == pilot.CharacterId && n.Crossing is not null), computer.Config,
            computer.Summary.Active ? data.Deadlines : [], orders, fight);
        var receipt = !match || !data.AssistantConnected ? null : demo ? data.Sample == "ship-assistant" ? WebUiDemo.Detail<WriteReceipt>("assistant-fitting", now).Text : null
            : computer.Receipts?.LatestAssistant(pilot.CharacterId, null, null)?.Text;
        var mission = demo ? data.Sample == "ship-trigger" ? SampleMission() : null : computer.FlightMission(ownedFix);
        var names = data.Pilots.Select(p => p.Name).ToArray();
        var needsShipGrant = !demo && !pilot.Scopes.Contains(ShipScope);
        if (!Changed(new { ship, notices, mission, names, pilot.Name, receipt, needsShipGrant,
            OrderPilot = order?.PilotId, OrderId = order?.OrderId, FightId = fight?.Id })) return;
        if (ship.Warning is not null)
        {
            var warning = Card(Label(ship.Warning, Title, Warn));
            var lines = (StackPanel)warning.Child!;
            lines.Children[0].Margin = new Thickness(8, 0, 0, 2);
            if (ship.Evidence is not null)
            {
                var evidence = Caption(ship.Evidence, Ink);
                evidence.Margin = new Thickness(3, 0, 0, 2);
                lines.Children.Add(evidence);
                lines.Children.Add(Spaced(BoardControls.Action("Details", () => openEvent(alert!))));
            }
            View.Children.Add(warning);
        }
        foreach (var n in notices)
        {
            var card = Column(Row(Label(n.Title, Subtitle, n.StopRouteId is null ? Warn : Cyan), Caption(n.Pilot)));
            if (n.Place is { } place)
            {
                var location = Spaced(Caption(place));
                if (n.Attribution is { } source) ToolTip.SetTip(location, source.Credit);
                card.Children.Add(location);
            }
            foreach (var value in new[] { n.Reason, n.Detail }.OfType<string>()) card.Children.Add(Spaced(Caption(value)));
            if (n.StopRouteId is { } id)
            {
                var button = BoardControls.Action("Stop", () => run(() =>
                {
                    if (!demo)
                    {
                        if (!computer.Summary.Active || route is null) throw new InvalidOperationException("Stop unavailable");
                        route.StopReroute(n.PilotId, id);
                    }
                    return Task.CompletedTask;
                }));
                Avalonia.Automation.AutomationProperties.SetName(button, "Stop auto reroute");
                card.Children.Add(Spaced(button));
            }
            card.Children[0].Margin = new Thickness(3, 4, 0, 4);
            View.Children.Add(Card(card));
        }

        var picker = Picker("Followed pilot", names, pilot.Name, 245, name => run(() =>
        {
            if (demo) _demoPilot = name;
            else computer.Configure(c => c.Character = name);
            computer.Feature<PositionFeature>()?.CheckOnlineSoon();
            Refresh();
            return Task.CompletedTask;
        }));
        var hullRow = Fact("Ship", ship.Ship);
        if (needsShipGrant) hullRow.Children.Add(BoardControls.Action("Grant access", () => run(() => Login(pilot))));
        var profile = Card(Row(names.Length > 1 ? picker : Section(pilot.Name), Label(position, Small, online ? Good : Dim)),
            hullRow, Fact("Location", ship.Location));
        profile.Padding = new Thickness(16, 15, 16, 16);
        if (receipt is not null) ((StackPanel)profile.Child!).Children.Add(Caption(receipt));
        View.Children.Add(profile);
        if (mission?.Next is { } trigger)
            View.Children.Add(Card(Spaced(Caption(mission.Title)), Spaced(Label(trigger.Trigger, Subtitle, Warn)),
                Caption(string.Join(" · ", new[] { trigger.Pocket, trigger.Wave, trigger.Effect }.OfType<string>())),
                Spaced(BoardControls.Action("Mission", () => navigate("Mission")))));
        for (var i = 0; i < ship.Cards.Length; i += 2)
            View.Children.Add(Cells("*,8,*", Status(ship.Cards[i], watch, order, fight), new Border(),
                i + 1 < ship.Cards.Length ? Status(ship.Cards[i + 1], watch, order, fight) : new Border()));
    }

    private async Task ReadHull(StoredCharacter pilot)
    {
        _reading = true;
        _nextRead = data.Now.AddSeconds(30);
        try
        {
            var hull = await data.Get<CharacterDataService>().CurrentShipAsync(pilot, data.Computer.FollowedPilot.Sde, stop);
            if (!stop.IsCancellationRequested && _pilotId == pilot.CharacterId)
            {
                _confirmed = hull is not null;
                _hull = hull ?? _hull;
            }
        }
        finally { _reading = false; }
    }

    private static FightState.MissionProgress? SampleMission()
    {
        var plan = BoardSample.Mission();
        return new(plan.Title, 0, FightState.NextTrigger(MissionService.Waves(plan)));
    }

    private bool Changed(object projection)
    {
        // Only replace controls when the displayed facts change. Polls preserve keyboard focus and open pickers.
        var signature = JsonSerializer.Serialize(projection);
        if (signature == _previous) return false;
        _previous = signature;
        View.Children.Clear();
        View.Children.Add(Heading("Ship"));
        return true;
    }

    private Control Status(StatusCard card, RouteFeature.WatchedRoute? watch,
        WatchersFeature.TradingInboxOrder? order, TrustFeature.EncounterSummary? fight)
    {
        var contents = Column();
        var title = Cells("*,Auto", Label(card.Name, Subtitle), Label("›", Subtitle, Cyan));
        title.Height = 32;
        title.Margin = new Thickness(5, 0, 10, 0);
        contents.Children.Add(title);
        foreach (var line in card.Lines)
        {
            var left = Column(Label(line.Text));
            if (line.Meta is not null) left.Children.Add(Label(line.Meta, Small, Dim));
            var right = Label(line.Detail ?? "", Small, line.Tone switch { "bad" => Bad, "warn" => Warn, _ => Dim });
            right.VerticalAlignment = VerticalAlignment.Top;
            contents.Children.Add(Cells("*,Auto", left, right));
        }
        var button = BoardControls.Action(card.Name, () =>
        {
            if (card.Name == "Route") openRoute(null, watch?.Destination, new(ShowPlanner: false));
            else if (card.Name == "Orders")
            {
                if (order is not null) openOrder(order.PilotId, order.OrderId);
                else navigate("Order exceptions");
            }
            else if (card.Name == "Fight" && fight is not null) openFight(fight.Id);
            else navigate(card.Destination);
        });
        button.Content = contents; button.Height = double.NaN;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch; button.VerticalContentAlignment = VerticalAlignment.Top;
        button.HorizontalAlignment = HorizontalAlignment.Stretch; button.VerticalAlignment = VerticalAlignment.Stretch;
        button.Padding = new Thickness(14, 6); button.BorderThickness = new Thickness(0); button.Margin = new Thickness(0, 0, 0, 6);
        Avalonia.Automation.AutomationProperties.SetName(button, card.Name);
        Avalonia.Automation.AutomationProperties.SetHelpText(button, string.Join(", ", card.Lines
            .SelectMany(line => new[] { line.Text, line.Meta, line.Detail }).OfType<string>()));
        return button;
    }

    private static StackPanel Fact(string name, string value)
    {
        var fact = Label(value, Subtitle);
        Avalonia.Automation.AutomationProperties.SetName(fact, $"{name}, {value}");
        var row = Row(Field(name, 98), fact);
        row.Height = 42;
        return row;
    }

    private static Control Spaced(Control control)
    {
        control.Margin = new Thickness(0, 5, 0, 3);
        return control;
    }

    private void Setup()
    {
        var setup = data.Get<DataSetup>();
        if (!data.Demo && !_checkingData && _dataReady != true)
            run(async () =>
            {
                _checkingData = true;
                try { _dataReady = await Task.Run(() => setup.SdeInstalled && setup.StaticsInstalled, stop); }
                finally { _checkingData = false; }
            });
        var failed = data.Demo ? data.Sample == "first-run-retry" : setup.DownloadProblem is not null;
        var progress = data.Demo ? data.Sample is "first-run" or "first-run-maximized" ? "Downloading" : null : setup.Progress;
        var percent = data.Demo ? 42 : setup.DownloadPercent;
        var ready = data.Demo ? data.Sample == "first-run-ready" : _dataReady == true;
        var state = progress is not null && percent.HasValue ? $"Downloading · {percent}%" : progress ??
            (failed ? "Download failed" : ready ? "Ready" : "Waiting for download");
        var paired = !data.Demo && WebUiAccess.Sessions().Count != 0;
        var assistant = !data.Demo && data.Get<AssistantActivity>().Clients().Count != 0;
        if (!Changed(new { state, paired, assistant })) return;
        var status = Column(Caption(state, failed ? Bad : progress is not null ? Cyan : ready ? Good : Dim));
        status.VerticalAlignment = VerticalAlignment.Center;
        if (progress is not null) status.Children.Add(new ProgressBar { Value = percent ?? 0, IsIndeterminate = percent is null,
            Width = 186, Height = 5, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 3, 0, 0) });
        View.Children.Add(Card(Section("Setup"),
            SetupRow("EVE character", Caption("Disconnected"), BoardControls.Action(BoardSignIn.ConnectLabel, () => navigate("Characters"), true)),
            SetupRow("Game data", status, failed ? BoardControls.Action("Retry", () => run(() => setup.EnsureRequiredAsync(stop))) : new Border()),
            SetupRow("Phone", Caption(paired ? "Paired" : "Unpaired", paired ? Good : Dim), BoardControls.Action("Pair", () => navigate("Pair phone"))),
            SetupRow("Assistant", Caption(assistant ? "Configured" : "Unconfigured", assistant ? Good : Dim), BoardControls.Action("Set up", () => navigate("Assistant")))));
    }

    private static Control SetupRow(string field, Control value, Control action)
    {
        var row = Cells("134,*,110", Caption(field), value, action);
        action.HorizontalAlignment = HorizontalAlignment.Stretch;
        row.Height = 43;
        return row;
    }

    private async Task Login(StoredCharacter pilot)
    {
        if (data.Demo || _signingIn) return;
        _signingIn = true;
        try
        {
            var sso = data.Get<EveSsoService>();
            var login = await Task.Run(() => sso.BeginLogin(pilot.CharacterId, pilot.Scopes.Concat(SsoOptions.WithScopeDependencies([ShipScope])),
                expectedGrant: pilot.GrantId), stop);
            if (stop.IsCancellationRequested) return;
            feedback(login.BrowserOpened ? "CCP sign-in pending" : login.Url);
            var result = await login.Completion.WaitAsync(stop);
            feedback(result.Success ? null : result.Message);
            if (!result.Success) return;
            await data.Roster.RefreshAsync(true);
            if (stop.IsCancellationRequested) return;
            data.Computer.Feature<PositionFeature>()?.CheckOnlineSoon();
            Refresh();
        }
        finally { _signingIn = false; }
    }
}
