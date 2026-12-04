using Avalonia.Controls;
using Avalonia.Input.Platform;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Desktop;

internal sealed class RouteActions(BoardData data, Func<TopLevel?> topLevel)
{
    internal async Task<bool> SignIn(StoredCharacter? pilot, Action<string?> feedback, CancellationToken stop)
    {
        if (data.Demo) return false;
        var sso = data.Get<EveSsoService>();
        try
        {
            var login = await Task.Run(() => pilot is null ? sso.BeginLogin() : sso.BeginLogin(pilot.CharacterId,
                pilot.Scopes.Concat(SsoOptions.WithScopeDependencies([CharacterDataService.WaypointScope]))), stop);
            stop.ThrowIfCancellationRequested();
            var window = topLevel();
            var opened = login.BrowserOpened || window is not null && await window.Launcher.LaunchUriAsync(new Uri(login.Url));
            stop.ThrowIfCancellationRequested();
            if (opened) feedback("CCP sign-in pending");
            else if (window?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(login.Url);
                stop.ThrowIfCancellationRequested();
                feedback("Sign-in link copied");
            }
            else feedback("Sign-in link unavailable");
            var result = await login.Completion.WaitAsync(stop);
            if (!result.Success)
            {
                feedback(result.Message);
                return false;
            }

            await data.Roster.RefreshAsync(force: true).WaitAsync(stop);
            stop.ThrowIfCancellationRequested();
            data.Computer.Feature<PositionFeature>()?.CheckOnlineSoon();
            feedback(null);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.Net.HttpListenerException)
        {
            if (!stop.IsCancellationRequested) feedback(ex.Message);
            return false;
        }
    }

    internal Task<bool> Grant(long pilotId, Action<string?> feedback, CancellationToken stop)
    {
        var current = data.Pilots.FirstOrDefault(p => p.CharacterId == pilotId);
        if (current is null)
        {
            feedback("Pilot signed out");
            return Task.FromResult(false);
        }
        return SsoOptions.WithScopeDependencies([CharacterDataService.WaypointScope]).All(current.Scopes.Contains)
            ? Task.FromResult(true) : SignIn(current, feedback, stop);
    }

    internal static string ArmError(Exception ex, bool write) => ex switch
    {
        EngineCharacterMismatchException => "Followed pilot changed",
        EngineOutcomeUncertainException => "Watch unconfirmed",
        EsiApiException { StatusCode: 0 or >= 500 } or TaskCanceledException when write => "Waypoint unconfirmed",
        _ => write ? "Waypoint failed" : "Watch unavailable"
    };

    internal static async Task<string?> Stop(Func<Task> stop, bool reroute)
    {
        try
        {
            await stop();
            return null;
        }
        catch (RouteFeature.StopSaveException ex) { return ex.Message; }
        catch (InvalidOperationException) when (reroute) { return "Stop unavailable"; }
        catch (Exception ex) when (!reroute && ToolRunner.Describe(ex) is not null) { return "Watch stop unconfirmed"; }
    }
}
