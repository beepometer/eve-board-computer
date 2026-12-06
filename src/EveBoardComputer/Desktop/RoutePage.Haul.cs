using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using EveBoardComputer.Computer;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal sealed partial class RoutePage
{
    private readonly StackPanel _haul = Column();
    private readonly TextBlock _haulPilot = Field("", 174);

    private Control HaulHeading(Button mission, Action backToHaul)
    {
        var back = Command("‹ Haul", backToHaul);
        back.Width = 70;
        back.Margin = new Thickness(0, 3, 0, 0);
        var links = Row(mission, back);
        links.Spacing = 0;
        links.VerticalAlignment = VerticalAlignment.Top;
        return RouteHeading("Route", links, _auto, _detourLimit, _brake);
    }

    private void SeedHaulPreview(long? followed)
    {
        var trip = _draft.Options.Haul!;
        _draft.Invalidate();
        _draft.Result = BoardSample.HaulRoute(trip, trip.MatchesPilot(followed) ? followed : null, _data.Now);
    }

    private void DrawHaul(RouteSelection? selection, RouteFeature.WatchedRoute? watch, DateTime now)
    {
        if (_draft.Options.Haul is not { } trip) return;
        if (watch?.State == "off_route") _draft.WatchedHaul = null;
        var visible = _launch.IsVisible ? selection : null;
        if (visible is null && _draft.WatchedHaul is { } watched
            && watched.Preview.CharacterId == _pilot?.CharacterId && watch is { State: "watching" }
            && (watch.DestinationId == watched.Preview.Target.Id || watch.DestinationId == watched.Preview.Target.SystemId)
            && watch.Destination == watched.Preview.Target.Name)
            visible = watched;
        var view = HaulRouteProjection.Build(trip, visible, now);
        Draw(_haul, view, () =>
        {
            var metrics = Row(Metric("Load", view.Load, 167), Metric("ISK at risk", view.Risk, 138),
                Metric("Trip profit", view.Profit, 138, view.ProfitTone switch
                {
                    "good" => Good, "bad" => Bad, "dim" => Dim, _ => Ink
                }));
            metrics.Spacing = 0;
            metrics.Margin = new Thickness(3, 5, 0, 3);
            if (view.Detour is { } detour) metrics.Children.Add(Metric(detour.Label, detour.Value, 135));
            var content = Column(Section(view.Item), Line(view.Hubs, Ink), metrics,
                Line(view.Status.Text, view.Status.Tone == "warn" ? Warn : Dim));
            if (view.SavedQuote is { } quote) content.Children.Add(Line(quote));
            if (view.Conclusion is { } conclusion) content.Children.Add(Line(conclusion));
            if (view.Evidence is { } evidence) content.Children.Add(Gate(evidence));
            return [Card(content)];
        });
    }

    private static Control Metric(string title, string value, double width, IBrush? tone = null)
    {
        var metric = Column(Caption(title), WithTop(Label(value, Body, tone), 3));
        metric.Width = width;
        return metric;
    }

    private void ArmHaulSample(RouteSelection selection, long pilotId, bool write)
    {
        var option = selection.Option;
        var target = selection.Preview.Target;
        _draft.SampleHaulWatch = (pilotId, new(target.Name, "watching", option.Path.Count - 1,
            option.Stops.Skip(1).Take(3).Select(stop => stop.Name).ToList(), [], null, WatchOnly: !write,
            DestinationId: write ? target.Id : target.SystemId));
        _draft.WatchedHaul = selection;
        _draft.PlannerOpen = false;
        _draft.Invalidate();
        Refresh();
    }

    internal void DeviateHaulWatchSample()
    {
        if (!SampleHaul || _draft.SampleHaulWatch is not { } watch) return;
        _draft.SampleHaulWatch = (watch.PilotId, watch.Route with { State = "off_route", JumpsLeft = null, Ahead = [], Reports = [] });
        Refresh();
    }
}
