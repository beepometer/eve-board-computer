using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using EveBoardComputer.Computer;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal sealed partial class BoardWindow : Window
{
    private static readonly string[] Destinations = ["Ship", "Route", "Scans", "Fights", "Trading", "Timers", "Settings"];
    private readonly BoardData _data;
    private readonly StackPanel _rail = Column();
    private readonly ContentControl _host = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly TextBlock _notice = Caption("", Warn);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<Task> _routeCommands = [];
    private CancellationTokenSource? _page;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    private (string Page, int Orders, int Timers)? _railState;
    private string _destination = "";
    private Action? _refresh;
    private PhonePage? _phone;
    private TradingPage? _trading;
    internal event Action<HaulTrip>? HaulRouteRequested;
    private TradingHaulReturn? _haulReturn;
    private bool _refreshing, _stopped;
    private readonly RouteDraft _routeDraft = new();
    private readonly MissionDraft _missionDraft = new();
    private readonly BoardSample.RouteExample? _routeSample;
    private RoutePage? _route;
    private MissionPage? _mission;

    internal BoardWindow(IServiceProvider services, string? sample = null, string page = "Ship", Action? quit = null)
    {
        Title = "EVE Board Computer";
        Width = 888; Height = 608; MinWidth = 868; MinHeight = 512;
        Background = Back; FontFamily = Font; FontSize = Body; Foreground = Ink;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _data = new(services, sample);
        _routeSample = BoardSample.SeedRoute(sample, _data.Now, _routeDraft, _missionDraft);
        if (BoardSample.BeforeHaulRoute(sample, _data.Now) is { } watch) _routeDraft.SampleHaulWatch = (1, watch);
        if (sample?.StartsWith("route-mission-") == true) page = "Mission";
        var body = new DockPanel { Width = PageWidth, HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(18, 18, 38, 12) };
        DockPanel.SetDock(_notice, Dock.Bottom);
        _notice.IsVisible = false;
        DockPanel.SetDock(_banner, Dock.Top);
        _banner.Children.Add(_routeBanner);
        _banner.Children.Add(_alertBanner);
        body.Children.Add(_banner);
        body.Children.Add(_notice);
        body.Children.Add(_host);
        Control rail = _rail;
        if (OperatingSystem.IsLinux())
        {
            var quitButton = BoardControls.Action("Quit", quit ?? Close);
            quitButton.HorizontalAlignment = HorizontalAlignment.Stretch;
            quitButton.Margin = new Thickness(0, 0, 0, 10);
            DockPanel.SetDock(_rail, Dock.Top);
            DockPanel.SetDock(quitButton, Dock.Bottom);
            rail = new DockPanel { LastChildFill = false, Children = { _rail, quitButton } };
        }
        Content = Cells("132,*", new Border { Background = Surface, Padding = new Thickness(10, 18, 10, 0), Child = rail }, body);
        Navigate(page);
        if (!_data.Demo)
        {
            _timer.Tick += async (_, _) => await RefreshAsync();
            Opened += async (_, _) => { _timer.Start(); await RefreshAsync(); };
        }
    }

    public void OpenRoute(string? origin, string? destination, RouteOptions? options = null)
    {
        if (options?.Haul is null) _haulReturn = null;
        _routeDraft.Open(origin, destination, options ?? new());
        Navigate("Route", null, null, reopenRoute: true);
    }

    internal void Navigate(string page) => Navigate(page, null, null);

    internal void OpenTradingOrder(long pilotId, long orderId) => Navigate("Trading", (pilotId, orderId), null);

    internal void OpenTradingContract(ContractWatchFeature.ContractMatch match) => Navigate("Trading", null, contract: match);

    private void Navigate(string page, (long Pilot, long Order)? order, string? review = null,
        ContractWatchFeature.ContractMatch? contract = null, bool reopenRoute = false)
    {
        if (_stopped) return;
        var mission = page == "Mission";
        if (!reopenRoute && (page == "Route" && _route is not null || mission && _mission is not null))
        {
            _refresh?.Invoke();
            return;
        }
        if (mission) page = "Route";
        _page?.Cancel();
        _route?.Dispose();
        _route = null;
        _mission?.Dispose();
        _mission = null;
        _page?.Dispose();
        _page = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var orderExceptions = page == "Order exceptions";
        if (orderExceptions) page = "Trading";
        var pairing = page == "Pair phone";
        var section = SettingsSection(page);
        if (pairing || SettingsPage.Sections.Contains(page) || page == "Intel channels") page = "Settings";
        _destination = page;
        _phone?.Dispose();
        _phone = null;
        _trading?.Dispose();
        _trading = null;
        _scans = null;
        _timers = null;
        _refresh = null;
        Feedback(null);
        var token = _page.Token;
        Control content;
        switch (page)
        {
            case "Ship":
                var ship = new ShipPage(_data, Navigate, OpenEvent, OpenRoute, OpenTradingOrder,
                    id => Navigate("Fights", null, id), Run, Feedback, token);
                content = ship.View;
                _refresh = ship.Refresh;
                break;
            case "Route" when mission:
                _mission = new MissionPage(_data, _missionDraft, this, Feedback, token);
                content = _mission.View;
                _refresh = _mission.Refresh;
                break;
            case "Route":
                _route = new RoutePage(_data, _routeDraft, () => Navigate("Mission"), RunRoute, Feedback, token, _routeSample,
                    () => Navigate("Trading"));
                content = _route.View;
                _refresh = _route.Refresh;
                break;
            case "Trading":
                var haul = order is null && contract is null && !orderExceptions ? _haulReturn : null;
                _haulReturn = null;
                if (_routeDraft.Options.Haul is not null) _routeDraft.Open(null, null, new(ShowPlanner: false));
                _trading = new TradingPage(_data, Run, this, Feedback, RequestHaulRoute, token, orderExceptions, order, contract, haul);
                content = _trading.View;
                _refresh = _trading.Refresh;
                break;
            case "Fights":
                var fights = new FightsPage(_data, this, Run, FlightFeedback, token, review);
                content = fights.View;
                _refresh = fights.Refresh;
                break;
            case "Scans":
                _scans = new ScansPage(_data, this, Run, FlightFeedback, token);
                content = _scans.View;
                _refresh = _scans.Refresh;
                break;
            case "Timers":
                _timers = new TimersPage(_data, this, Navigate, OpenTradingOrder,
                    id => Navigate("Fights", null, id), Run, FlightFeedback, token);
                content = _timers.View;
                _refresh = _timers.Refresh;
                break;
            case "Settings":
                content = OpenSettings(section, token);
                break;
            default: content = Page(Heading(page)); break;
        }
        _host.Content = page == "Trading" ? content : new ScrollViewer { Content = content };
        RefreshRail();
        _refresh?.Invoke();
        if (pairing) StartPairing();
    }

    private void RequestHaulRoute(HaulTrip trip)
    {
        _haulReturn = _trading?.CaptureHaul(trip);
        OpenRoute(trip.Origin.Name, trip.Destination.Name,
            new(CheckOnOpen: true, Haul: trip));
        HaulRouteRequested?.Invoke(trip);
    }

    internal void StartPairing() => _phone?.StartPairing();

    internal void DeviateHaulWatchSample() => _route?.DeviateHaulWatchSample();

    private async Task RefreshAsync()
    {
        if (_refreshing || !IsVisible || _lifetime.IsCancellationRequested) return;
        _refreshing = true;
        try
        {
            await _data.Roster.RefreshAsync();
            if (_lifetime.IsCancellationRequested) return;
            RefreshRail();
            _refresh?.Invoke();
        }
        finally { _refreshing = false; }
    }

    private void RefreshRail()
    {
        var counts = _data.Counts();
        if (_railState == (_destination, counts.Trading, counts.Timers)) return;
        _railState = (_destination, counts.Trading, counts.Timers);
        _rail.Children.Clear();
        foreach (string name in Destinations)
        {
            var selected = name == _destination;
            var count = name == "Trading" ? counts.Trading : name == "Timers" ? counts.Timers : 0;
            var label = Label(name, Body, selected ? Gold : Dim);
            var line = Cells("*,Auto", label, Badge(count));
            line.Children[1].IsVisible = count > 0;
            var button = BoardControls.Action(name, () =>
            {
                if (name == "Route" && _routeDraft.Options.Haul is not null) OpenRoute(null, null, new(ShowPlanner: false));
                else if (name != "Trading" || _destination != name) Navigate(name);
            });
            button.Content = line;
            button.Width = 112; button.Height = 36;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Padding = new Thickness(14, 0, 7, 0);
            button.Background = selected ? Edge : Surface;
            button.BorderThickness = new Thickness(0);
            button.Margin = new Thickness(0, 0, 0, 3);
            AutomationProperties.SetName(button, name + (selected ? ", selected" : "") + (count > 0 ? $", {count} to review" : ""));
            var holder = new Grid();
            holder.Children.Add(button);
            if (selected) holder.Children.Add(new Border { Width = 2, Height = 26, Background = Gold,
                HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 3), IsHitTestVisible = false });
            _rail.Children.Add(holder);
        }
    }

    internal async void Run(Func<Task> command) => await RunCommand(command);

    private async void RunRoute(Func<Task> command)
    {
        var running = RunCommand(command);
        _routeCommands.Add(running);
        try { await running; }
        finally { _routeCommands.Remove(running); }
    }

    private async Task RunCommand(Func<Task> command)
    {
        if (_stopped) return;
        var token = _page!.Token;
        try { await command(); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception err) when (err is IOException or UnauthorizedAccessException or InvalidOperationException
            or HttpRequestException or System.Net.HttpListenerException)
        {
            if (!token.IsCancellationRequested) Feedback(err.Message);
        }
    }

    private void Feedback(string? message)
    {
        _notice.Foreground = Warn;
        _notice.Text = message;
        _notice.IsVisible = !string.IsNullOrEmpty(message);
    }

    internal bool HasPendingRouteCommands => _routeCommands.Count != 0;

    internal async Task StopAsync()
    {
        Stop();
        // Route recovery can resume on the dispatcher after cancellation.
        await Task.WhenAll(_routeCommands);
    }

    internal void Stop()
    {
        if (_stopped) return;
        _stopped = true;
        _timer.Stop();
        _lifetime.Cancel();
        _route?.Dispose();
        _mission?.Dispose();
        _phone?.Dispose();
        _trading?.Dispose();
        _page?.Dispose();
        _lifetime.Dispose();
    }
}
