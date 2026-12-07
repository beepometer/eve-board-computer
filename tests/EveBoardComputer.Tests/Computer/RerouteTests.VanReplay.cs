using EveBoardComputer.Computer;
using EveBoardComputer.WebUi;

namespace EveBoardComputer.Tests.Computer;

public sealed partial class RerouteTests
{
    private const long Otakod = 30005274, Van = 30004230, Shenda = 30004268, Sakht = 30004299;
    // Hek to Sakht, 2026-12-07.
    private static readonly long[] VanTrip =
    [
        Hek, 30002049, 30002048, Colelie, Deltole, 30002641, 30002634, 30002655, 30002660, 30002661,
        30005203, 30005204, 30005301, 30005229, 30005230, 30005231, 30005232, 30005235,
        30005267, 30005268, 30005270, 30005273, Otakod, Van, 30004232, 30004233, 30004236, 30004238,
        30004239, 30004240, 30004267, Shenda, 30004270, 30004280, 30004283, 30004284, 30004297, 30004298, Sakht
    ];

    [SdeFact]
    public async Task VanReplayKeepsOneDetourReasonUntilTheCampBrake()
    {
        var (sde, map) = await HekMap();
        var start = new DateTime(2026, 12, 7, 16, 9, 9, DateTimeKind.Utc);
        using var flight = await SetCampReplayRoute(sde, map, start, VanTrip);
        var board = flight.Engine.Get<BoardComputer>();
        board.Settings.Update(config => config.MaxDetourExtraJumps = 10);
        var queue = flight.Writes();
        await flight.Log("Autopilot engaged");
        var approach = Array.IndexOf(VanTrip, Van) - 5;
        for (var i = 1; i < approach; i++)
            await ReplayCampStep(flight, map, start, [], start.AddMinutes(i).TimeOfDay.ToString(), next: VanTrip[i]);

        // The recorded smartbomb kill on the Van side of the Otakod gate.
        var killed = start.Date.AddHours(16).AddMinutes(36).AddSeconds(3);
        ThreatField.Kill[] kills =
        [
            new(killed, Van, 50010274, ThreatField.CapsuleGroup, "Capsule", true,
                [new(2012252990, 1903628557, 99003557, 27, "Rokh", true)], killed.AddSeconds(23))
                { KillmailId = 140405669, VictimId = 2124566292, HighSec = false }
        ];
        (string Time, int ExtraJumps)[] steps =
            [("16:36:28", 24), ("16:37:59", 14), ("16:39:45", 31), ("16:41:01", 18), ("16:42:23", 16)];
        for (var i = 0; i < steps.Length; i++)
        {
            var braking = i == steps.Length - 1;
            if (braking) flight.Accept(2);
            var (time, extraJumps) = steps[i];
            await ReplayCampStep(flight, map, start, kills, time, next: VanTrip[approach + i]);
            var cue = WebUiEndpoints.StatusForPage(board).Cue;
            Assert.Equal(braking ? "Van, next gate" : $"Van, {5 - i} jumps", cue?.Text);
            var reason = $"Detour +{extraJumps} jumps, over limit.";
            Assert.Equal(braking ? $"Autopilot stopped. Hold. {reason}" : reason, cue?.Instruction);
            Assert.Equal(braking ? queue.Concat([Shenda, Sakht]) : queue, flight.Writes());
        }

        Assert.Single(flight.Engine.Alerts.All, alert => alert.RuleId == RouteFeature.CampBrakeStopped);
    }
}
