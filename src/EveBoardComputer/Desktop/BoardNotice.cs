using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using EveBoardComputer.Computer;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal sealed record BoardNotice(string Title, string Detail, string? Button = null,
    RouteFeature.RouteNotice? Route = null, Alert? Event = null)
{
    internal static BoardNotice From(RouteFeature.RouteNotice cue) => new(cue.Title,
        string.Join(" · ", new[] { cue.Title == RouteFeature.NotRerouted ? cue.Place : null, cue.Pilot, cue.Detail }.OfType<string>()),
        cue.StopRouteId is null ? null : "Stop", cue);

    internal string NativeBody => string.Join("\n", new[] { Route?.Reason, Place, Detail }.OfType<string>());
    private string? Place => Title == RouteFeature.NotRerouted ? null : Route?.Place;

    internal Border Card(Action invoke, Action dismiss)
    {
        var close = BoardControls.Action("×", dismiss, height: 28);
        Avalonia.Automation.AutomationProperties.SetName(close, "Dismiss");
        close.Width = 28;
        close.Padding = new Thickness(0);
        close.BorderThickness = new Thickness(0);
        var heading = Label(Title, BoardControls.Title, Button == "Stop" ? Cyan : Warn);
        heading.Margin = new Thickness(5, 0, 0, 0);
        var row = Cells("*,28", heading, close);
        row.Height = 34;
        var body = Column(row);
        if (Route?.Reason is { } reason) body.Children.Add(Label(reason, Body, Warn));
        if (Place is { } place) body.Children.Add(Label(place));
        body.Children.Add(Label(Detail, Title == RouteFeature.NotRerouted ? Small : Body, Dim));
        if (Button is { } label)
        {
            var button = BoardControls.Action(label, invoke, height: 33);
            button.MinWidth = 75;
            button.HorizontalAlignment = HorizontalAlignment.Left;
            button.Margin = new Thickness(0, 1, 0, 0);
            body.Children.Add(button);
        }
        foreach (var line in body.Children.OfType<TextBlock>()) line.Margin = new Thickness(3, 0, 0, 0);
        var frame = new Border { Background = Surface, Child = body, Padding = new Thickness(19, 10, 16, 12),
            BorderBrush = Edge, BorderThickness = new Thickness(0, 0, 4, 4) };
        if (Route?.Attribution is { } credit) ToolTip.SetTip(frame, credit.Credit);
        return frame;
    }

    internal BoardNotice? TryStop(Action<long, Guid> stop)
    {
        try { Stop(stop); return null; }
        catch (RouteFeature.StopSaveException ex) { return this with { Detail = ex.Message }; }
        catch (InvalidOperationException) { return this with { Button = null, Detail = "Stop unavailable" }; }
    }

    private void Stop(Action<long, Guid> stop)
    {
        if (Route is not { StopRouteId: { } id } cue) throw new InvalidOperationException("Stop unavailable");
        stop(cue.PilotId, id);
    }
}

internal interface IDesktopAlerts
{
    // Runs until dismissed, expired or superseded. Failure selects the board banner.
    Task ShowAsync(BoardNotice notice, Action invoke, CancellationToken stop);
}

internal sealed partial class BoardWindow
{
    private readonly StackPanel _banner = Column();
    private readonly ContentControl _alertBanner = new(), _routeBanner = new();

    internal async Task ShowBanner(BoardNotice notice, Action invoke, CancellationToken stop)
    {
        var dismissed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var view = notice.Card(invoke, () => dismissed.TrySetResult());
        var slot = notice.Route is null ? _alertBanner : _routeBanner;
        slot.Content = view;
        try { await dismissed.Task.WaitAsync(stop); }
        finally
        {
            if (slot.Content == view) slot.Content = null;
        }
    }
}
