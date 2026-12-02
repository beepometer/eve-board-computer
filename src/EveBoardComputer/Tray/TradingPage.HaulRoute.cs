using System.Windows.Forms;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    internal sealed record HaulTrip(TradeHub Origin, TradeHub Destination, TradingOpportunities.Haul Quote,
        long PilotId, string PilotName, string? PlanStatus = null, BoardResultDraft? SavedPlan = null)
    {
        public bool MatchesPilot(long? pilotId) => PilotId == pilotId;

        public bool Fresh(DateTimeOffset now) => Quote is { Units: > 0, CubicMetres: > 0, Cost: > 0, Profit: not null,
            BuyDepth: not null, SellDepth: not null, Books.ObservedAt: not null } && Quote.Books.FreshUntil > now
            && Quote.Books.Problem is null;
    }

    private HaulTrip? _haulTrip;
    private (RouteService.Preview Preview, RouteService.Option Baseline, RouteService.Option Selected)? _haulWatchedRoute;

    private void ClearHaulRoute()
    {
        if (_haulTrip is null) return;
        _haulTrip = null;
        _haulWatchedRoute = null;
        _routeResult = _routeConfirmation = null;
        _routeUseDetour = false;
        _routeOrigin = null;
        _routeDestination = "";
        _demoRoute = null;
    }

    internal void OpenHaulRoute(HaulTrip trip)
    {
        ClearHaulRoute();
        _haulTrip = trip;
        _routeResult = _routeConfirmation = null;
        _routeUseDetour = false;
        _checkRouteOnOpen = !_computer.IsDemo;
        if (_computer.IsDemo)
        {
            _demoRoutePreference = Galaxy.RoutePreference.Safer;
            (long Id, string Name, double Security)[] path =
            [
                (30000142, "Jita", 0.9), (30000138, "Ikuchi", 0.9), (30000132, "Ansila", 0.9),
                (30000134, "Hykkota", 0.8), (30005196, "Ahbazon", 0.4), (30005192, "Shera", 0.6),
                (30004083, "Gensela", 0.7), (30004078, "Dresi", 0.6), (30004079, "Aphend", 0.6),
                (30004080, "Romi", 0.7), (30002282, "Bhizheba", 0.9), (30002187, "Amarr", 0.9)
            ];
            (long Id, string Name, double Security)[] highSec =
            [
                (30000142, "Jita", .946), (30000144, "Perimeter", .949), (30000139, "Urlen", .949),
                (30002802, "Kusomonmon", .85), (30002801, "Suroken", .73), (30002800, "Haatomo", .61),
                (30002768, "Uedama", .51), (30002765, "Sivala", .55), (30002764, "Hatakani", .94),
                (30002761, "Kassigainen", .92), (30005198, "Pakhshi", .85), (30005199, "Tar", .76),
                (30005200, "Tekaima", .59), (30005205, "Tarta", .498), (30005221, "Zoohen", .468),
                (30005289, "Nasreri", .53), (30005290, "Heorah", .54), (30005293, "Doza", .57),
                (30005243, "Madomi", .59), (30005244, "Gergish", .58), (30005245, "Tahli", .56), (30005248, "Hirizan", .49),
                (30004116, "Rayeret", .455), (30004125, "Jakri", .53), (30004126, "Nidupad", .51),
                (30004127, "Zimse", .51), (30004129, "Munory", .49), (30004090, "Aband", .52), (30004084, "Ghesis", .51),
                (30004087, "Gonan", .48), (30004096, "Khafis", .60), (30004095, "Kador Prime", .62),
                (30002188, "Boranai", .89), (30002189, "Hedion", .949), (30002187, "Amarr", .949)
            ];
            var fromAmarr = trip.Origin.Key == "amarr";
            if (fromAmarr)
            {
                Array.Reverse(path);
                Array.Reverse(highSec);
            }
            var now = _computer.UtcNow;
            var through = now.AddMinutes(-2);
            var shortest = new RouteService.Option(path.Select(s => s.Id).ToList(),
                path.Select(s => new RouteService.Stop(s.Name, s.Security, true, through)).ToList(),
                [new("Ahbazon", fromAmarr ? "the Shera gate" : "the Hykkota gate",
                    Array.FindIndex(path, stop => stop.Name == "Ahbazon"), "arrival", "likely_camp", now.AddMinutes(-4),
                    through, "Killmails", "5 observed kills · 12 min span · same attackers")], true)
                { DetourExtraJumps = 12 };
            var safer = new RouteService.Option(highSec.Select(s => s.Id).ToList(), highSec.Select((s, i) =>
                new RouteService.Stop(s.Name, s.Security, i < 10, i < 10 ? through : null)).ToList(), [], false);
            _routeResult = new(Followed(Characters())?.CharacterId,
                new(trip.Destination.StationId, path[^1].Id, trip.Destination.Name),
                shortest, safer);
        }
        ShowRoute(plan: true);
    }

    private void BackToHaul()
    {
        ClearHaulRoute();
        _tradingView = TradingView.Opportunities;
        _opportunityMode = OpportunityMode.Haul;
        ShowPage("Trading");
    }

    private void ShowHaulWatchDemo(RouteService.Preview preview, RouteService.Option baseline, RouteService.Option option)
    {
        _demoRoute = new(preview.Target.Name, "watching", option.Path.Count - 1,
            option.Stops.Skip(1).Take(3).Select(s => s.Name).ToList(), [], null, WatchOnly: true);
        _haulWatchedRoute = (preview, baseline, option);
        _routeResult = null;
        _routePlannerOpen = false;
        ShowPage("Route");
    }

    internal void DeviateHaulWatchDemo()
    {
        if (_demoRoute is not { } route) return;
        _demoRoute = route with { State = "off_route", JumpsLeft = null, Ahead = [], Reports = [] };
        ShowPage("Route");
    }

    private Control HaulRouteCard(HaulTrip trip, RouteService.Option? baseline, RouteService.Option? selected,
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
        var detour = Metric(baseline is { Detour: null, DetourExtraJumps: not null } ? "Detour · Unverified" : "Detour", 135);
        card.Controls.Add(numbers);
        var depth = Caption("");
        card.Controls.Add(depth);
        if (trip.SavedPlan is { } saved)
        {
            card.Controls.Add(Caption($"Saved quote · {EveTime.Stamp(saved.EvidenceAt.UtcDateTime)} UTC"));
            card.Controls.Add(Caption(saved.Conclusion));
        }
        var worst = selected?.Worst;
        var evidence = worst is null ? null : new GateEvidenceRow(worst, _computer.UtcNow);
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
            var show = baseline is not null && showRouteEvidence();
            detour.Parent!.Visible = show && (baseline?.DetourExtraJumps is not null || baseline is { Complete: true, Worst.At: not null });
            detour.Text = baseline?.DetourExtraJumps is { } jumps ? $"{(jumps > 0 ? "+" : "")}{jumps:N0} jumps"
                : baseline is { Complete: true, Worst.At: not null } ? "No detour" : "—";
            if (evidence is not null) evidence.Control.Visible = show;
            evidence?.RefreshAge(now.UtcDateTime);
        }
    }
}
