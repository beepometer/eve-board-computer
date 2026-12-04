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

    internal async Task<bool> Grant(long pilotId, Action<string?> feedback, CancellationToken stop)
    {
        var current = data.Pilots.FirstOrDefault(p => p.CharacterId == pilotId);
        if (current is null)
        {
            feedback("Pilot signed out");
            return false;
        }
        return await BoardSignIn.GrantAsync(data, topLevel(), current, [CharacterDataService.WaypointScope], feedback, stop) is not null;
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
