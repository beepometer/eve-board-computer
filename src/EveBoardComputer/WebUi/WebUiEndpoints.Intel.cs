using EveBoardComputer.Computer;

namespace EveBoardComputer.WebUi;

internal static partial class WebUiEndpoints
{
    internal static object IntelForPage(BoardComputer computer, PilotFix fix)
    {
        var killfeed = computer.Feature<KillfeedFeature>();
        return new
        {
            CharacterId = fix.Who?.CharacterId,
            Character = fix.Who?.Name,
            Route = computer.Feature<RouteFeature>()?.View(fix),
            Nearby = computer.Config is { Enabled: true, Killfeed: true } && fix.SystemId != 0
                ? computer.ThreatSnapshot() : null,
            Coverage = killfeed?.PhoneCoverage(),
            Scans = computer.Scans.Results(fix.Who?.CharacterId)
        };
    }
}
