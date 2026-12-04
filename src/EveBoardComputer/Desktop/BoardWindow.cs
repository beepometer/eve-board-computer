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
    private CancellationTokenSource? _page;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    private (string Page, int Orders, int Timers)? _railState;
    private string _destination = "";
    private Action? _refresh;
    private PhonePage? _phone;
    private TradingPage? _trading;
    internal event Action<HaulTrip>? HaulRouteRequested;
    private bool _refreshing;

    internal BoardWindow(IServiceProvider services, string? sample = null, string page = "Ship")
    {
        Title = "EVE Board Computer";
        Width = 888; Height = 608; MinWidth = 868; MinHeight = 512;
        Background = Back; FontFamily = Font; FontSize = Body; Foreground = Ink;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _data = new(services, sample);
        var body = new DockPanel { Width = PageWidth, HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(18, 18, 38, 12) };
        DockPanel.SetDock(_notice, Dock.Bottom);
        _notice.IsVisible = false;
        body.Children.Add(_notice);
        body.Children.Add(_host);
        Content = Cells("132,*", new Border { Background = Surface, Padding = new Thickness(10, 18, 10, 0), Child = _rail }, body);
        Navigate(page);
        if (!_data.Demo)
        {
            _timer.Tick += async (_, _) => await RefreshAsync();
            Opened += async (_, _) => { _timer.Start(); await RefreshAsync(); };
        }
    }

    internal void Navigate(string page) => Navigate(page, null, null);

    internal void OpenTradingOrder(long pilotId, long orderId) => Navigate("Trading", (pilotId, orderId), null);

    internal void OpenTradingContract(ContractWatchFeature.ContractMatch match) => Navigate("Trading", null, contract: match);

    private void Navigate(string page, (long Pilot, long Order)? order, string? review = null,
        ContractWatchFeature.ContractMatch? contract = null)
    {
        _page?.Cancel();
        _page?.Dispose();
        _page = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var orderExceptions = page == "Order exceptions";
        if (orderExceptions) page = "Trading";
        var section = page is "Characters" or "Assistant" ? page : "Phone";
        var pairing = page == "Pair phone";
        if (page is "Characters" or "Assistant" || pairing) page = "Settings";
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
                var ship = new ShipPage(_data, Navigate, Run, Feedback, token);
                content = ship.View;
                _refresh = ship.Refresh;
                break;
            case "Trading":
                _trading = new TradingPage(_data, Run, this, Feedback, RequestHaulRoute, token, orderExceptions, order, contract);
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
                _phone = new PhonePage(_data, this, Run, token, section, FlightFeedback);
                content = _phone.View;
                _refresh = _phone.Refresh;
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
        if (HaulRouteRequested is { } open) open(trip);
        else if (!_data.Demo) Feedback("Route unavailable");
    }

    internal void StartPairing() => _phone?.StartPairing();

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
            var button = BoardControls.Action(name, () => Navigate(name));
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

    internal async void Run(Func<Task> command)
    {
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

    internal void Stop()
    {
        _timer.Stop();
        _lifetime.Cancel();
        _phone?.Dispose();
        _trading?.Dispose();
        _page?.Dispose();
        _lifetime.Dispose();
    }
}
