using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Desktop;

internal sealed record RouteOptions(bool CheckOnOpen = false, bool ShowPlanner = true, HaulTrip? Haul = null);

internal sealed record RouteSelection(RouteService.Preview Preview, Galaxy.RoutePreference Preference, bool Detour)
{
    internal RouteService.Option Option =>
        (Detour ? RouteProjection.DetourFor(Preview, Preference) : null) ?? Preview.For(Preference);
}

internal sealed class RouteDraft
{
    internal string? Origin { get; set; }
    internal string Destination { get; set; } = "";
    internal RouteOptions Options { get; private set; } = new();
    internal bool PlannerOpen { get; set; }
    internal bool UseDetour { get; set; }
    internal RouteService.Preview? Result { get; set; }
    internal RouteService.Preview? SampleProgress { get; set; }
    private RouteSelection? _confirmation;
    private Guid? _confirmationGrant;
    internal RouteSelection? Confirmation
    {
        get => _confirmation;
        set { _confirmation = value; _confirmationGrant = _grant; }
    }
    internal bool IsConfirmed(RouteSelection selection) => Confirmation == selection && _confirmationGrant == _grant;
    internal RouteWarning? Warning { get; set; }
    internal RouteSelection? WatchedHaul { get; set; }
    internal (long PilotId, RouteFeature.WatchedRoute Route)? SampleHaulWatch { get; set; }
    internal Galaxy.RoutePreference PublicPreference { get; set; } = Galaxy.RoutePreference.Safer;
    internal long? PilotId { get; private set; }
    private bool _bound;
    private Guid? _grant;
    private CancellationTokenSource? _check;
    private RouteService.Preview? _progress;

    internal bool Checking => _check is not null || SampleProgress is not null;
    internal RouteService.Preview? Displayed => SampleProgress ?? (_check is null ? Result : _progress);

    internal void Open(string? origin, string? destination, RouteOptions options)
    {
        CancelCheck();
        Origin = origin;
        Destination = destination ?? "";
        Options = options;
        PlannerOpen = options.ShowPlanner;
        WatchedHaul = null;
        Invalidate();
    }

    internal bool TakeCheckOnOpen()
    {
        if (!Options.CheckOnOpen) return false;
        Options = Options with { CheckOnOpen = false };
        return true;
    }

    internal void Bind(long? pilotId, Guid? grant = null)
    {
        if (_bound && PilotId != pilotId)
        {
            CancelCheck();
            Invalidate();
            Warning = null;
        }
        PilotId = pilotId;
        _grant = grant;
        _bound = true;
    }

    internal void Invalidate()
    {
        Result = SampleProgress = null;
        Confirmation = null;
        UseDetour = false;
    }

    internal bool CanUse(RouteSelection selection, long? pilotId, Galaxy.RoutePreference preference, bool write)
        => !Checking && PilotId == pilotId && ReferenceEquals(Result, selection.Preview)
            && selection.Preview.CharacterId == pilotId && selection.Preference == preference && selection.Detour == UseDetour
            && (!write || IsConfirmed(selection));

    internal void CancelCheck()
    {
        var check = _check;
        _check = null;
        _progress = null;
        Confirmation = null;
        check?.Cancel();
    }

    internal async Task CheckAsync(Func<IProgress<RouteService.Preview>, CancellationToken, Task<RouteService.Preview>> check,
        Func<bool> current, CancellationToken stop, Action refresh, Action<string?> feedback)
    {
        CancelCheck();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        _check = lifetime;
        UseDetour = false;
        refresh();
        try
        {
            var progress = new Progress<RouteService.Preview>(preview =>
            {
                if (!OwnsCheck() || !MatchesPilot(preview)) return;
                _progress = preview;
                refresh();
            });
            var preview = await Task.Run(() => check(progress, lifetime.Token), lifetime.Token);
            if (OwnsCheck() && MatchesPilot(preview)) Result = preview;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ToolRunner.Describe(ex) is not null)
        {
            if (!OwnsCheck()) return;
            Result = null;
            feedback(ex is ToolUserException ? ex.Message : "Route check unavailable");
        }
        finally
        {
            if (ReferenceEquals(_check, lifetime))
            {
                _check = null;
                _progress = null;
                if (!stop.IsCancellationRequested && current()) refresh();
            }
        }

        bool OwnsCheck() => ReferenceEquals(_check, lifetime) && !lifetime.IsCancellationRequested && current();
        // A haul may be checked publicly while its tax pilot is unfollowed.
        bool MatchesPilot(RouteService.Preview preview) => preview.CharacterId is null || preview.CharacterId == PilotId;
    }
}
