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
            System = fix.SystemName,
            Route = computer.Feature<RouteFeature>()?.View(fix),
            Nearby = computer.Config is { Enabled: true, Killfeed: true } && fix.SystemId != 0
                ? computer.ThreatSnapshot() : null,
            Coverage = killfeed?.PhoneCoverage(),
            Scans = ScansForPage(computer.Scans.Results(ScanMemory.Scope.For(fix)))
        };
    }

    internal static object ScansForPage(IEnumerable<ScanMemory.ScanResult> scans) => scans.Select(scan =>
    {
        var share = scan.Share();
        return new { scan.Kind, scan.At, scan.Summary, scan.Warning, scan.Findings, Share = share, Prompt = share.ScanPrompt() };
    }).ToList();
}
