using System.Windows.Forms;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    private sealed record HaulTrip(TradeHub Origin, TradeHub Destination, TradingOpportunities.Haul Quote)
    {
        public bool Fresh(DateTimeOffset now) => Quote is { Units: > 0, CubicMetres: > 0, Cost: > 0, Profit: not null,
            BuyDepth: not null, SellDepth: not null, Books.ObservedAt: not null } && Quote.Books.FreshUntil > now
            && Quote.Books.Problem is null;
    }

    private HaulTrip? _haulTrip;
    private RouteService.Preview? _haulWatchedPreview;

    private void ClearHaulRoute()
    {
        if (_haulTrip is null) return;
        _haulTrip = null;
        _haulWatchedPreview = null;
        _routeResult = _routeConfirmation = null;
        _routeOrigin = null;
        _routeDestination = "";
        _demoRoute = null;
    }

    private void OpenHaulRoute(HaulTrip trip)
    {
        ClearHaulRoute();
        _haulTrip = trip;
        _routeOrigin = HubName(trip.Origin);
        _routeDestination = HubName(trip.Destination);
        _routeResult = _routeConfirmation = null;
        _checkRouteOnOpen = !_computer.IsDemo;
        if (_computer.IsDemo)
        {
            (long Id, string Name, double Security)[] path =
            [
                (30000142, "Jita", 0.9), (30000138, "Ikuchi", 0.9), (30000132, "Ansila", 0.9),
                (30000134, "Hykkota", 0.8), (30005196, "Ahbazon", 0.4), (30005192, "Shera", 0.6),
                (30004083, "Gensela", 0.7), (30004078, "Dresi", 0.6), (30004079, "Aphend", 0.6),
                (30004080, "Romi", 0.7), (30002282, "Bhizheba", 0.9), (30002187, "Amarr", 0.9)
            ];
            _routeResult = new(1, "Demo Pilot", new(trip.Destination.StationId, 30002187, trip.Destination.Name),
                path.Select(s => s.Id).ToList(), path.Select(s => new RouteService.Stop(s.Name, s.Security, true)).ToList(),
                [new("Ahbazon", "the Hykkota gate", 4, "arrival", "repeated_kills", _computer.UtcNow.AddMinutes(-4))],
                true, DetourExtraJumps: 12);
        }
        ShowPage("Route");
    }

    private void BackToHaul()
    {
        ClearHaulRoute();
        _tradingView = TradingView.Opportunities;
        _opportunityMode = OpportunityMode.Haul;
        ShowPage("Trading");
    }

    private async Task ArmHaulWatchAsync(RouteService.Preview preview, Control page, Action update)
    {
        if (_routeSaving) return;
        if (_computer.IsDemo)
        {
            _demoRoute = new(preview.Target.Name, "watching", preview.Path.Count - 1,
                preview.Stops.Skip(1).Take(3).Select(s => s.Name).ToList(), [], null);
            _haulWatchedPreview = preview;
            _routeResult = null;
            ShowPage("Route");
            return;
        }
        _routeSaving = true;
        update();
        var armed = false;
        try
        {
            await _services.GetRequiredService<IBoardComputerView>().RouteAsync(
                new RouteRequest(preview.Target.SystemId!.Value, Systems: preview.Path, DestinationName: preview.Target.Name),
                _lifetime.Token, preview.CharacterId);
            armed = true;
        }
        catch (EngineOutcomeUncertainException)
        {
            if (!page.IsDisposed) Feedback("Watch unconfirmed", Theme.Warn);
        }
        catch (Exception ex) when (ToolRunner.Describe(ex) is not null || ex is InvalidOperationException or TimeoutException)
        {
            if (!page.IsDisposed) Feedback("Watch unavailable", Theme.Warn);
        }
        finally
        {
            _routeSaving = false;
            if (armed && !page.IsDisposed)
            {
                _routeWarning = null;
                _haulWatchedPreview = preview;
                _routeResult = null;
                ShowPage("Route");
            }
            else if (!page.IsDisposed) update();
        }
    }

    private Control HaulRouteCard(HaulTrip trip, RouteService.Preview? route, out Action tick)
    {
        var card = Column(card: true);
        card.Controls.Add(Section(trip.Quote.Item));
        card.Controls.Add(Caption($"{trip.Origin.Name}  →  {trip.Destination.Name}", color: Theme.Text));
        var numbers = Row();
        numbers.Margin = new Padding(0, 4, 0, 4);
        var load = Metric("Load", 167);
        var risk = Metric("ISK at risk", 138);
        var profit = Metric("Trip profit", 138);
        var detour = Metric("Detour", 110);
        detour.Text = route?.WorstObservedGate is null ? "—"
            : route.DetourExtraJumps is { } jumps ? $"+{jumps} jumps" : "No detour";
        card.Controls.Add(numbers);
        var depth = Caption("");
        card.Controls.Add(depth);
        var worst = route?.WorstObservedGate;
        var evidence = Caption("", color: Theme.Warn);
        if (worst is not null) card.Controls.Add(evidence);
        tick = Paint;
        Paint();
        return card;

        Label Metric(string title, int width)
        {
            var cell = new FlowLayoutPanel { Width = width, Height = 40, WrapContents = false,
                FlowDirection = FlowDirection.TopDown, Margin = Padding.Empty };
            var label = Theme.Label(title, Theme.Small, Theme.Dim);
            var value = Theme.Label("—", Theme.Body);
            label.Margin = new Padding(0, 0, 0, 3);
            value.Margin = Padding.Empty;
            cell.Controls.AddRange([label, value]);
            numbers.Controls.Add(cell);
            return value;
        }

        void Paint()
        {
            var now = new DateTimeOffset(_computer.UtcNow);
            var quote = trip.Quote;
            var fresh = trip.Fresh(now);
            load.Text = fresh ? $"{quote.Units:N0} units  ·  {quote.CubicMetres:N1} m³" : "—";
            risk.Text = fresh ? $"{Amount(quote.Cost)} ISK" : "—";
            profit.Text = fresh ? $"{Amount(quote.Profit)} ISK" : "—";
            profit.ForeColor = fresh ? Sign(quote.Profit) ?? Theme.Text : Theme.Dim;
            depth.Text = fresh ? $"Executable depth · {quote.BuyDepth:N0} buy / {quote.SellDepth:N0} sell" : "Quote stale";
            depth.ForeColor = fresh ? Theme.Dim : Theme.Warn;
            if (worst is not null) evidence.Text = $"Worst observed · {GateText(worst)}";
        }
    }
}

