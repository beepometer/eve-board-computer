using Avalonia.Controls;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Desktop;

internal sealed class RouteActions(BoardData data, Func<TopLevel?> topLevel)
{
    internal Task<StoredCharacter?> Connect(Action<string?> feedback, CancellationToken stop)
        => BoardSignIn.ConnectAsync(data, topLevel(), feedback, stop);

    internal Task<StoredCharacter?> Grant(StoredCharacter pilot, Action<string?> feedback, CancellationToken stop)
        => BoardSignIn.GrantAsync(data, topLevel(), pilot, [CharacterDataService.WaypointScope], feedback, stop);

    internal static string ArmError(Exception ex, bool write) => ex switch
    {
        RouteFeature.WaypointRecoveryException recovery => Recovery(recovery),
        NotLoggedInException => ex.Message,
        EngineCharacterMismatchException => "Followed pilot changed",
        EngineOutcomeUncertainException => "Watch unconfirmed",
        EsiApiException { StatusCode: 0 or >= 500 } or TaskCanceledException when write => "Waypoint unconfirmed",
        _ => write ? "Waypoint failed" : "Watch unavailable"
    };

    private static string Recovery(RouteFeature.WaypointRecoveryException recovery)
    {
        var acknowledged = recovery.Acknowledged.Count == 0 ? "No waypoints acknowledged"
            : $"EVE acknowledged {string.Join(", ", recovery.Acknowledged)}";
        return acknowledged + (recovery.Restored ? " · Previous waypoints restored"
            : " · Waypoints unconfirmed. Check in EVE.");
    }

    internal static async Task<string?> Stop(Func<Task> stop, bool reroute)
    {
        try
        {
            await stop();
            return null;
        }
        catch (RouteFeature.StopSaveException ex) { return ex.Message; }
        catch (ToolUserException ex) when (!reroute) { return ex.Message; }
        catch (InvalidOperationException) when (reroute) { return "Stop unavailable"; }
        catch (Exception ex) when (!reroute && ToolRunner.Describe(ex) is not null) { return "Watch stop unconfirmed"; }
    }
}
