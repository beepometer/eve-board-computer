using System.Globalization;
using System.Net;
using EveBoardComputer.Computer;
using EveBoardComputer.Models;
using EveBoardComputer.Services;
using EveBoardComputer.Tests.Computer.Replay;
using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Tests.Computer;

public sealed class PositionFeatureTests
{
    private static readonly DateTime Now = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(false, 0, "kills")]
    [InlineData(true, 1, "kill")]
    public async Task SystemReportSaysWhenTheDelayedKillWindowEnds(bool hasKills, int count, string noun)
    {
        var (esi, esiHandler) = TestEsiClientFactory.Create();
        esiHandler.QueueJsonResponse(Array.Empty<object>());
        using var handler = new MockHttpMessageHandler();
        var kills = hasKills ? new[] { 68, 67, 3 }.Select(minutesAgo => new ZkillKill
        {
            KillmailId = minutesAgo, SolarSystemId = ReplayEngine.Tama, KillmailTime = Now.AddMinutes(-minutesAgo),
            Zkb = new() { LocationId = ReplayEngine.TamaNourvukaikenGate }
        }).ToArray() : [];
        handler.QueueResponse(HttpStatusCode.OK, kills, age: TimeSpan.FromMinutes(2));
        using var http = new HttpClient(handler);
        using var replay = new ReplayEngine(Now, new ComputerConfig { SystemReports = true }, esi,
            configure: b => b.Services.AddSingleton(sp => new ZkillClient(http, sp.GetRequiredService<TimeProvider>())));
        replay.Pilot.MoveTo(ReplayEngine.Tama, 1);

        await replay.Get<PositionFeature>().ReportSystem(default);

        var alert = Assert.Single(replay.Alerts.All, a => a.RuleId == "system.report");
        var description = $"{count} player {noun} in the hour ending at 11:53 UTC";
        Assert.Contains(description, alert.Text);
        Assert.Contains(description, alert.Speech);
        Assert.Equal(count, alert.Payload!.Value.GetProperty("gate_kills").GetInt32());
        Assert.EndsWith("/pastSeconds/7200/", Assert.Single(handler.Requests).RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task SystemReportKeepsSmallPositiveSecurityVisibleInAnyCulture()
    {
        var (esi, esiHandler) = TestEsiClientFactory.Create();
        esiHandler.QueueJsonResponse(Array.Empty<object>());
        using var handler = new MockHttpMessageHandler();
        handler.Queue404();
        using var http = new HttpClient(handler);
        using var replay = new ReplayEngine(Now, new ComputerConfig { SystemReports = true }, esi,
            configure: b => b.Services.AddSingleton(sp => new ZkillClient(http, sp.GetRequiredService<TimeProvider>())));
        var map = ReplayEngine.Sde();
        map.Systems[ReplayEngine.Tama] = map.Systems[ReplayEngine.Tama] with { Security = 0.0346 };
        replay.Pilot.SetSde(map);
        replay.Pilot.MoveTo(ReplayEngine.Tama, 1);

        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            await replay.Get<PositionFeature>().ReportSystem(default);
        }
        finally { CultureInfo.CurrentCulture = previous; }

        var alert = Assert.Single(replay.Alerts.All, a => a.RuleId == "system.report");
        Assert.Contains("(low-sec 0.1)", alert.Text);
        Assert.Equal("Tama. low-sec, 0.1.", alert.Speech);
        Assert.Equal(0.1, alert.Payload!.Value.GetProperty("security").GetDouble());
    }
}
