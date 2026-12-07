using Avalonia.Threading;
using EveBoardComputer.Computer;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Desktop;

internal sealed class DesktopNotifications : IDisposable
{
    private readonly BoardComputer _computer;
    private readonly ILogger _log;
    private readonly IDesktopAlerts? _native;
    private readonly Func<BoardNotice, Action, CancellationToken, Task> _banner;
    private readonly Action<Alert> _open;
    private readonly CancellationTokenSource _life = new();
    private CancellationTokenSource? _route;
    private RouteFeature.RouteNotice? _current;

    internal DesktopNotifications(BoardComputer computer, ILogger log, Action<Alert> open,
        IDesktopAlerts? native, Func<BoardNotice, Action, CancellationToken, Task> banner)
    {
        _computer = computer;
        _log = log;
        _open = open;
        _native = native;
        _banner = banner;
        computer.Interrupt += Interrupt;
        computer.AlertRaised += Raised;
    }

    private bool Enabled => !_life.IsCancellationRequested && _computer.Config.Notifications && _computer.AlertsMutedUntil is null;

    private void Interrupt(Alert alert) => Dispatcher.UIThread.Post(() =>
    {
        if (!Enabled || !_computer.CanInterrupt(alert)) return;
        if (alert.RuleId == RouteFeature.AutopilotWaiting
            && (_computer.LiveAlerts.Any(live => live.Delivery?.Title == RouteFeature.CampAhead)
                || _computer.Feature<AssistantWatches>()?.CurrentAlert(alert.Delivery!.PilotId, phone: false) is not null)) return;
        var (title, detail) = Text(alert, _computer.UtcNow);
        Present(new(title, detail, "Open", Event: alert));
    });

    private void Raised(Alert alert)
    {
        if (alert.RuleId is not (AssistantWatches.AlertRule or RouteFeature.RerouteWarning or RouteFeature.RerouteResult or RouteFeature.RerouteStopped)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_life.IsCancellationRequested || alert.CharacterId is not { } id) return;
            if (alert.RuleId == RouteFeature.RerouteStopped && _current?.PilotId == id) _route?.Cancel();
            if (!Enabled || !_computer.Summary.Active) return;
            if (alert.RuleId == AssistantWatches.AlertRule)
            {
                if (alert.Payload is { } payload && payload.TryGetProperty("watch_id", out var value) && value.TryGetGuid(out var ruleId)
                    && payload.TryGetProperty("evidence_at", out var evidence) && evidence.TryGetDateTime(out var at)
                    && _computer.Feature<AssistantWatches>()?.DesktopAlert(id, ruleId, alert.Subject, at) is { LastMatch: { } hit } rule)
                    Present(new(RouteFeature.CampAhead, $"{rule.Pilot} · {hit.Place} · {hit.Source} · {rule.Actor} watch"));
                return;
            }
            var state = _computer.Feature<RouteFeature>()?.RerouteView(_computer.PilotFixFor(id));
            var cue = alert.RuleId switch
            {
                RouteFeature.RerouteStopped => state?.AvoidedCamp ?? state?.Warning,
                RouteFeature.RerouteWarning => state?.Warning,
                _ => state?.Change
            };
            if (cue?.PilotId != id) return;
            if (alert.RuleId == RouteFeature.RerouteWarning && _current is not null && _current == state?.AvoidedCamp)
                Present(new(RouteFeature.NoticeTitle(cue), string.Join(" · ", new[] { cue.Pilot, cue.Place, cue.Detail }.OfType<string>())));
            else Present(BoardNotice.From(cue));
        });
    }

    internal async void Present(BoardNotice notice)
    {
        if (!Enabled) return;
        var duration = notice.Route?.Expires is { } expires ? expires - _computer.UtcNow
            : TimeSpan.FromSeconds(notice.Route is null ? 5 : 15);
        if (duration <= TimeSpan.Zero) return;
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(_life.Token, notice.Event?.Delivery?.Resolved ?? default);
        timer.CancelAfter(duration);
        if (notice.Route is not null)
        {
            _route?.Cancel();
            _route = timer;
            _current = notice.Route;
        }
        try
        {
            await Deliver(_native, _banner, notice, () => Dispatcher.UIThread.Invoke(() =>
            {
                if (timer.IsCancellationRequested || !Enabled) return;
                if (notice.Event is { } alert) _open(alert);
                else if (notice.TryStop((pilot, routeId) =>
                    {
                        if (!_computer.Summary.Active || _computer.Feature<RouteFeature>() is not { } route)
                            throw new InvalidOperationException("Stop unavailable");
                        route.StopReroute(pilot, routeId);
                    }) is { } retry) Present(retry);
                timer.Cancel();
            }), timer.Token, _log);
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested) { }
        finally
        {
            timer.Cancel();
            if (_route == timer) { _route = null; _current = null; }
        }
    }

    internal static async Task Deliver(IDesktopAlerts? adapter, Func<BoardNotice, Action, CancellationToken, Task> banner,
        BoardNotice notice, Action invoke, CancellationToken stop, ILogger log)
    {
        if (adapter is not null)
        {
            try { await adapter.ShowAsync(notice, invoke, stop); return; }
            catch (Exception ex) when (!stop.IsCancellationRequested && ex is not OutOfMemoryException)
            { log.LogDebug(ex, "Showing notification on the board"); }
        }
        stop.ThrowIfCancellationRequested();
        await banner(notice, invoke, stop);
    }

    internal static (string Title, string Detail) Text(Alert alert, DateTime now)
    {
        var cue = alert.Delivery!;
        if (alert.RuleId == RouteFeature.AutopilotWaiting) return (cue.Title, alert.Text);
        var detail = string.Join(" · ", new[] { cue.Pilot, cue.Place, cue.Source,
            cue.Deadline is { } due ? $"{EveTime.Stamp(due)} UTC" : EveTime.Age(cue.Observed, now) }.OfType<string>());
        return (cue.Title, detail);
    }

    public void Dispose()
    {
        _computer.Interrupt -= Interrupt;
        _computer.AlertRaised -= Raised;
        _life.Cancel();
        _life.Dispose();
    }
}
