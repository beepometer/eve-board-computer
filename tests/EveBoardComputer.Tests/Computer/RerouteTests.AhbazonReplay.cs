using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.WebUi;

namespace EveBoardComputer.Tests.Computer;

public sealed partial class RerouteTests
{
    private const long Hykkota = 30000134, Ahbazon = 30005196;
    private static readonly DateTime AhbazonDeparture = new(2026, 12, 6, 21, 39, 31, DateTimeKind.Utc);
    private static readonly long[] AhbazonTrip =
        [30000142, 30000138, 30000132, Hykkota, Ahbazon, 30005192, 30004083, 30004081, 30002197, 30002193, 30003491, 30002187];

    private static ThreatField.Kill[] ReplayKills(string fixture) => JsonSerializer.Deserialize<ThreatField.Kill[]>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Computer", "Replay", fixture)))!;

    [SdeFact]
    public async Task AhbazonReplayExplainsTheAmarrDetourLimitAfterStoppingTheManarqDetour()
    {
        var (sde, map) = await HekMap();
        var start = new DateTime(2026, 12, 7, 9, 58, 24, DateTimeKind.Utc);
        using var flight = new Flight(start: start.AddMinutes(-ThreatField.CampWindowMinutes),
            position: Hykkota, map: map, sde: sde);
        var board = flight.Engine.Get<BoardComputer>();
        board.UseDemoData();
        await flight.Cover();
        await flight.Dock();
        await SetShortRoute("Manarq");
        var manarqTrip = flight.Route.Watch.Current!.TripId;
        await flight.CampAt(Ahbazon, 50016551);
        flight.Accept(14);
        await flight.Check();

        var detour = flight.Route.Watch.Current;
        var phone = WebUiEndpoints.StatusForPage(board);
        Assert.Equal(("Detour set", "Around Ahbazon, +6 jumps."), (phone.Cue?.Title, phone.Cue?.Text));

        flight.Engine.Time.SetUtcNow(start.AddSeconds(28));
        var detourWrites = flight.Writes();
        await flight.Stop(phone.RouteControl!.StopRouteId!.Value);
        Assert.Same(detour, flight.Route.Watch.Current);
        Assert.Equal(detourWrites, flight.Writes());
        Assert.Null(WebUiEndpoints.StatusForPage(board).Cue);

        flight.Engine.Time.SetUtcNow(start.AddSeconds(62));
        flight.RefreshPosition();
        flight.Engine.Pilot.MoveTo(Hykkota, () => flight.Engine.Pilot.Now.Radius, docked: true);
        await SetShortRoute("Amarr");
        Assert.NotEqual(manarqTrip, flight.Route.Watch.Current!.TripId);
        Assert.False(flight.Route.View(flight.Engine.Pilot.Now)!.AutoRerouteStopped);
        var amarrWrites = flight.Writes();
        await flight.Check();

        var cue = WebUiEndpoints.StatusForPage(board).Cue;
        Assert.Equal(("Camp ahead", "Ahbazon, next gate", "Hold before jumping. Detour +17 jumps, over limit."),
            (cue?.Title, cue?.Text, cue?.Instruction));
        Assert.Equal(amarrWrites, flight.Writes());

        async Task SetShortRoute(string name)
        {
            var destination = map.SystemByName[name];
            var path = Galaxy.Route(map, Hykkota, destination)!;
            var pins = RouteService.PinWaypoints(map, path, [new(destination, destination, name)], null)!;
            flight.Accept(pins.Count);
            await flight.Route.ApplyAsync(new RouteRequest(destination, Systems: path, WaypointId: destination,
                AllowInsecureRoute: true), PilotId, default);
            Assert.Equal(Ahbazon, flight.Route.Watch.Current!.Systems[1]);
        }
    }

    [SdeFact]
    public async Task AhbazonReplayBrakesOnEntryToHykkotaBeforeTheLaterKillReport()
    {
        var (sde, map) = await HekMap();
        using var flight = await SetCampReplayRoute(sde, map, AhbazonDeparture, AhbazonTrip);
        var board = flight.Engine.Get<BoardComputer>();
        var kills = ReplayKills("ahbazon-20261206.json");
        await ReplayCampStep(flight, map, AhbazonDeparture, kills, "21:47:08", "Autopilot engaged");
        await ReplayCampStep(flight, map, AhbazonDeparture, kills, "21:48:13", next: AhbazonTrip[1]);
        await ReplayCampStep(flight, map, AhbazonDeparture, kills, "21:49:30", next: AhbazonTrip[2]);
        var queue = flight.Writes();
        flight.Accept(queue.Length);

        await ReplayCampStep(flight, map, AhbazonDeparture, kills, "21:51:03", next: Hykkota);

        var status = WebUiEndpoints.StatusForPage(board);
        Assert.Equal("Hykkota", status.System);
        Assert.Equal("likely_camp", status.Route!.Gates[0].Evidence?.Kind);
        Assert.Equal(2, status.Route.Gates[0].Evidence?.Kills);
        Assert.Equal(6, status.Route.Gates[0].Evidence?.SpanMinutes);
        var brake = Assert.Single(flight.Engine.Alerts.All, alert => alert.RuleId == RouteFeature.CampBrakeStopped);
        Assert.Equal((Hykkota, Ahbazon), (brake.Delivery?.FromSystem, brake.Delivery?.NextSystem));
        Assert.Equal(AhbazonDeparture.Date.AddHours(21).AddMinutes(51).AddSeconds(3), brake.Time);
        Assert.Equal(queue.Concat(queue), flight.Writes());
    }

    [SdeFact]
    public async Task AhbazonReplayExplainsTheDetourDuringLogPositionHold()
    {
        var (sde, map) = await HekMap();
        using var flight = await SetCampReplayRoute(sde, map, AhbazonDeparture, AhbazonTrip);
        var board = flight.Engine.Get<BoardComputer>();
        var kills = ReplayKills("ahbazon-20261206.json");
        await ReplayCampStep(flight, map, AhbazonDeparture, kills, "21:39:35");
        Assert.Equal("Detour +13 jumps, over limit.", WebUiEndpoints.StatusForPage(board).Cue?.Instruction);
        await ReplayCampStep(flight, map, AhbazonDeparture, kills, "21:47:08", "Autopilot engaged");
        await ReplayCampStep(flight, map, AhbazonDeparture, kills, "21:48:13", next: AhbazonTrip[1]);
        await ReplayCampStep(flight, map, AhbazonDeparture, kills, "21:48:44", refresh: false);

        Assert.False(flight.Engine.Pilot.Now.HasPositionEvidence(board.UtcNow));
        Assert.Equal(("Ikuchi", "space", "Detour +17 jumps, over limit."),
            (WebUiEndpoints.StatusForPage(board).System, WebUiEndpoints.StatusForPage(board).Position,
                WebUiEndpoints.StatusForPage(board).Cue?.Instruction));
        await ReplayCampStep(flight, map, AhbazonDeparture, kills, "21:49:30", next: AhbazonTrip[2]);
        Assert.Equal("Detour +15 jumps, over limit.", WebUiEndpoints.StatusForPage(board).Cue?.Instruction);
        await ReplayCampStep(flight, map, AhbazonDeparture, kills, "21:50:04", refresh: false);
        Assert.False(flight.Engine.Pilot.Now.HasPositionEvidence(board.UtcNow));
        Assert.Equal("Detour +15 jumps, over limit.", WebUiEndpoints.StatusForPage(board).Cue?.Instruction);

        var queue = flight.Writes();
        board.Settings.Update(config => config.MaxDetourExtraJumps = 15);
        flight.RefreshPosition();
        await flight.Check();
        Assert.Equal("Detour requires changing the next gate.", WebUiEndpoints.StatusForPage(board).Cue?.Instruction);
        Assert.Equal(queue, flight.Writes());
    }

    [SdeTheory]
    [InlineData("tama")]
    [InlineData("hek")]
    [InlineData("ahbazon")]
    public async Task CampHoldAndBrakeAgreeAtEveryReplayStep(string recording)
    {
        var (start, path, kills, engage, jumps) = recording switch
        {
            "tama" => (TamaDeparture, TamaTrip, TamaKills(), "21:04:45",
                new[] { "21:05:39", "21:06:36", "21:07:29", "21:08:22", "21:15:54", "21:16:44", "21:17:37", "21:18:21" }),
            "hek" => (HekDeparture, HekTrip, ReplayKills("hek-20261206.json"), "19:15:50",
                new[] { "19:17:20", "19:18:48", "19:20:18", "19:21:51" }),
            _ => (AhbazonDeparture, AhbazonTrip, ReplayKills("ahbazon-20261206.json"), "21:47:08",
                new[] { "21:48:13", "21:49:30", "21:51:03" })
        };
        var (sde, map) = await HekMap();
        using var flight = await SetCampReplayRoute(sde, map, start, path, auto: false);
        var board = flight.Engine.Get<BoardComputer>();
        var queue = flight.Writes();
        flight.Accept(queue.Length);
        var last = TimeSpan.Parse(jumps[^1]);
        var end = recording == "ahbazon" ? TimeSpan.Parse("21:52:10") : last.Add(TimeSpan.FromSeconds(2));
        var ticks = kills.Select(kill => (kill.EnrichedAt ?? kill.Received)!.Value)
            .Where(at => at > start && at.TimeOfDay <= end)
            .Select(at => at.TimeOfDay)
            .Concat(jumps.Select(TimeSpan.Parse)).Append(TimeSpan.Parse(engage)).Append(start.TimeOfDay)
            .Append(end).Distinct().Order().ToArray();
        var index = 0;
        var checks = 0;
        foreach (var tick in ticks)
        {
            var engaged = tick >= TimeSpan.Parse(engage);
            var jumping = index < jumps.Length && tick == TimeSpan.Parse(jumps[index]);
            var next = jumping ? path[++index] : (long?)null;
            WebUiEndpoints.PhoneStatus? before = null;
            await ReplayCampStep(flight, map, start, kills, tick.ToString(),
                tick == TimeSpan.Parse(engage) ? "Autopilot engaged" : null, next,
                beforeCheck: () => before = WebUiEndpoints.StatusForPage(board));
            var status = WebUiEndpoints.StatusForPage(board);
            var instruction = status.Cue?.Instruction;
            var hold = SaysHold(before?.Cue) || SaysHold(status.Cue);
            var nextCamp = before?.Route?.Gates.FirstOrDefault()?.Evidence?.Kind == "likely_camp";
            var braked = flight.Engine.Alerts.All.Any(alert => alert.RuleId == RouteFeature.CampBrakeStopped
                && alert.Delivery?.FromSystem == path[index] && alert.Delivery.NextSystem == path[index + 1]);
            // The replay has an owned, writable queue and never disengages autopilot or permits a detour.
            if (engaged && (hold || nextCamp))
            {
                checks++;
                Assert.True(braked, $"{recording} {tick}: {status.System} showed {instruction} without braking.");
            }
            if (engaged && !nextCamp) Assert.False(hold);
        }

        Assert.True(checks >= 2, $"{recording} did not exercise the next gate.");
        Assert.Single(flight.Engine.Alerts.All, alert => alert.RuleId == RouteFeature.CampBrakeStopped);

        static bool SaysHold(WebUiEndpoints.Cue? cue) => cue is { Title: "Camp ahead" }
            && cue.Text.EndsWith(", next gate", StringComparison.Ordinal)
            && cue.Instruction?.StartsWith("Hold before jumping.", StringComparison.Ordinal) == true;
    }

    private static async Task<Flight> SetCampReplayRoute(SdeService sde, SdeLite map, DateTime start, long[] path, bool auto = true)
    {
        var flight = new Flight(auto: auto, start: start, position: path[0], map: map, shortest: true, sde: sde);
        try
        {
            flight.Engine.Get<BoardComputer>().UseDemoData();
            var end = path[^1];
            flight.Accept(RouteService.PinWaypoints(map, [.. path], [new(end, end, map.Systems[end].Name)], null)!.Count);
            await flight.Route.ApplyAsync(new RouteRequest(end, Systems: [.. path], WaypointId: end,
                AllowInsecureRoute: true), PilotId, default);
            return flight;
        }
        catch
        {
            flight.Dispose();
            throw;
        }
    }

    private static async Task ReplayCampStep(Flight flight, SdeLite map, DateTime date, ThreatField.Kill[] kills,
        string time, string? log = null, long? next = null, bool refresh = true, Action? beforeCheck = null)
    {
        var now = date.Date + TimeSpan.Parse(time);
        var engine = flight.Engine;
        engine.Time.SetUtcNow(now);
        if (refresh) flight.RefreshPosition();
        if (next is { } system) await flight.Log($"Jumping from {engine.Pilot.Now.SystemName} to {map.Systems[system].Name}");
        if (log is not null) await flight.Log(log);
        var seen = engine.Killfeed.Threats.Recent(now - ThreatField.Memory).Select(kill => kill.KillmailId).ToHashSet();
        foreach (var kill in kills.Where(kill => now - kill.Time <= ThreatField.Memory
            && (kill.EnrichedAt ?? kill.Received) <= now && seen.Add(kill.KillmailId)))
            engine.Killfeed.Threats.Add(kill);
        beforeCheck?.Invoke();
        await flight.Check();
    }
}
