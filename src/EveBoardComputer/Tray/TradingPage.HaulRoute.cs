using System.Windows.Forms;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    internal sealed record HaulTrip(TradeHub Origin, TradeHub Destination, TradingOpportunities.Haul Quote,
        long PilotId, string PilotName, string? PlanStatus = null)
    {
        public bool MatchesPilot(long? pilotId) => PilotId == pilotId;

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
        _routeUseDetour = false;
        _routeOrigin = null;
        _routeDestination = "";
        _demoRoute = null;
    }

    private void OpenHaulRoute(HaulTrip trip)
    {
        ClearHaulRoute();
        _haulTrip = trip;
        _routeResult = _routeConfirmation = null;
        _routeUseDetour = false;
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
            var fromAmarr = trip.Origin.Key == "amarr";
            if (fromAmarr) Array.Reverse(path);
            var now = _computer.UtcNow;
            var through = now.AddMinutes(-2);
            var shortest = new RouteService.Option(path.Select(s => s.Id).ToList(),
                path.Select(s => new RouteService.Stop(s.Name, s.Security, true, through)).ToList(),
                [new("Ahbazon", fromAmarr ? "the Shera gate" : "the Hykkota gate",
                    Array.FindIndex(path, stop => stop.Name == "Ahbazon"), "arrival", "likely_camp", now.AddMinutes(-4),
                    through, "zKill", GateReport.KillWindow, "5 observed kills · 12 min span · same attackers")], true);
            _routeResult = new(Followed(Characters())?.CharacterId,
                new(trip.Destination.StationId, path[^1].Id, trip.Destination.Name),
                shortest, null, DetourExtraJumps: 12);
        }
        ShowRoute();
    }

    private void BackToHaul()
    {
        ClearHaulRoute();
        _tradingView = TradingView.Opportunities;
        _opportunityMode = OpportunityMode.Haul;
        ShowPage("Trading");
    }

    private void ShowHaulWatchDemo(RouteService.Preview preview, RouteService.Option option)
    {
        _demoRoute = new(preview.Target.Name, "watching", option.Path.Count - 1,
            option.Stops.Skip(1).Take(3).Select(s => s.Name).ToList(), [], null, WatchOnly: true);
        _haulWatchedPreview = preview;
        _routeResult = null;
        ShowPage("Route");
    }

    internal void DeviateHaulWatchDemo()
    {
        if (_demoRoute is not { } route) return;
        _demoRoute = route with { State = "off_route", JumpsLeft = null, Ahead = [], Reports = [] };
        ShowPage("Route");
    }

    private Control HaulRouteCard(HaulTrip trip, RouteService.Preview? route, bool useDetour,
        Func<bool> showRouteEvidence, out Action tick)
    {
        var card = Column(card: true);
        card.Controls.Add(Section(trip.Quote.Item));
        card.Controls.Add(Caption($"{trip.Origin.Name}  →  {trip.Destination.Name}", color: Theme.Text));
        var numbers = Row();
        numbers.Margin = new Padding(0, 4, 0, 4);
        var load = Metric("Load", 167);
        var risk = Metric("ISK at risk", 138);
        var profit = Metric("Trip profit", 138);
        var detour = Metric(route is { Detour: null, DetourExtraJumps: not null } ? "Detour · Unverified" : "Detour", 135);
        card.Controls.Add(numbers);
        var depth = Caption("");
        card.Controls.Add(depth);
        var worst = (useDetour ? route?.Detour : route?.Shortest)?.Worst;
        var evidence = worst is null ? null : new GateEvidenceRow(worst, _computer.UtcNow, showCoverage: true);
        if (evidence is not null) card.Controls.Add(evidence.Control);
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
            depth.Text = fresh ? $"Executable depth · {quote.BuyDepth:N0} buy / {quote.SellDepth:N0} sell    ·    Sales tax · {trip.PilotName}"
                : trip.PlanStatus ?? "Quote stale";
            depth.ForeColor = fresh ? Theme.Dim : Theme.Warn;
            var show = route is not null && showRouteEvidence();
            detour.Parent!.Visible = show;
            detour.Text = route?.DetourExtraJumps is { } jumps ? $"+{jumps} jumps"
                : route?.Shortest.Worst?.At is not null ? "No detour" : "—";
            if (evidence is not null) evidence.Control.Visible = show;
            evidence?.RefreshAge(now.UtcDateTime);
        }
    }
}
