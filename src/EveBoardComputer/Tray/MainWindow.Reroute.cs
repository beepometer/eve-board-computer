using EveBoardComputer.Computer;
using System.Drawing;
using System.Windows.Forms;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    private RouteFeature.RerouteState? _demoReroute;

    private Control RerouteCards(long pilotId)
    {
        var cards = Column();
        RouteFeature.RerouteState? drawn = null;
        cards.Visible = false;
        _refreshPage += () =>
        {
            var state = PilotReroute(pilotId);
            if (state == drawn) return;
            drawn = state;
            cards.SuspendLayout();
            foreach (Control previous in cards.Controls.Cast<Control>().ToArray()) previous.Dispose();
            if (state?.Warning is { } warning) cards.Controls.Add(Card(warning, Theme.Warn));
            if (state?.AvoidedCamp is { } camp) cards.Controls.Add(Card(camp, Theme.Warn));
            if (state?.Change is { } change) cards.Controls.Add(Card(change, change.StopRouteId is null ? Theme.Text : Theme.Cyan));
            cards.Visible = state is not null;
            cards.ResumeLayout();
        };
        return cards;

        Control Card(RouteFeature.RouteNotice cue, Color color)
        {
            var card = Column(card: true);
            var title = Section(cue.Title).Also(l => l.ForeColor = color);
            card.Controls.Add(Row(title, Caption(cue.Pilot).Also(l => l.Margin = new Padding(8, 7, 0, 0))));
            if (cue.Place is { } place)
            {
                var location = Caption(place, color: Theme.Text);
                card.Controls.Add(location);
                if (cue.Attribution is { } credit)
                {
                    var tooltip = new ToolTip();
                    tooltip.SetToolTip(location, credit.Credit);
                    card.Disposed += (_, _) => tooltip.Dispose();
                }
            }
            if (cue.Reason is { } reason) card.Controls.Add(Caption(reason));
            if (cue.Detail is { } detail) card.Controls.Add(Caption(detail));
            if (cue.StopRouteId is not null)
                card.Controls.Add(Action("Stop", () =>
                {
                    if (_computer.IsDemo) return;
                    try { StopReroute(_computer, cue); }
                    catch (InvalidOperationException) { Feedback("Stop unavailable", Theme.Warn); }
                    _refreshPage?.Invoke();
                }).Also(b => b.AccessibleName = "Stop auto reroute"));
            card.Scale(new SizeF(S, S));
            Theme.Apply(card);
            return card;
        }
    }

    private RouteFeature.RerouteState? PilotReroute(long pilotId)
        => _computer.IsDemo ? pilotId == 3 && _demoMultibox
            ? new(null, DemoReroute("auto") with { PilotId = 3, Pilot = "Demo Scout" })
            : pilotId == 1 ? _demoReroute : null
            : _computer.Feature<RouteFeature>()?.RerouteView(_computer.PilotFixFor(pilotId));

    private bool _demoMultibox;

    internal void ShowMultiboxDemo()
    {
        _demoMultibox = true;
        ShowRerouteDemo(null);
        _demoRoute = DemoShipRoute(camp: false);
        ShowPage("Ship");
    }

    internal void EndMultiboxDemo() => _demoMultibox = false;

    internal static void StopReroute(BoardComputer computer, RouteFeature.RouteNotice cue)
    {
        if (!computer.Summary.Active || computer.Feature<RouteFeature>() is not { } route || cue.StopRouteId is not { } id)
            throw new InvalidOperationException("Stop unavailable");
        route.StopReroute(cue.PilotId, id);
    }

    internal static RouteFeature.RouteNotice DemoReroute(string state) => Desktop.BoardSample.Reroute(state);

    internal void ShowRerouteDemo(string? state)
    {
        _demoReroute = state switch
        {
            null => null,
            "auto" => new(null, DemoReroute(state)),
            _ => new(DemoReroute(state), null)
        };
        _routeOrigin = "Vard";
        _routeDestination = state == "stopped" ? "Huola" : "Rens";
        _demoRoute = state is null ? null : Desktop.BoardSample.RerouteWatch(state);
        ShowPage("Ship");
    }
}
