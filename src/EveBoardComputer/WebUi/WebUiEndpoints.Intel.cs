using EveBoardComputer.Computer;

namespace EveBoardComputer.WebUi;

internal static partial class WebUiEndpoints
{
    internal static object IntelForPage(BoardComputer computer)
    {
        var fix = computer.FollowedPilot;
        var killfeed = computer.Feature<KillfeedFeature>();
        return new
        {
            Route = computer.Feature<RouteFeature>()?.PhoneRoute(),
            Nearby = computer.Config is { Enabled: true, Killfeed: true } && fix.SystemId != 0
                ? computer.ThreatSnapshot() : null,
            Coverage = killfeed?.PhoneCoverage(),
            Scans = computer.Scans.Results(fix.Who?.CharacterId)
        };
    }
}
