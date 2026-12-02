using System.Globalization;
using System.Text.Json;
using System.Net;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Models;
using EveBoardComputer.Services;
using EveBoardComputer.Tests.Computer.Replay;
using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Tests.Computer;

public sealed class PositionFeatureTests
{
    private static readonly DateTime Now = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task PositionPollingFallsBackWhenConfiguredPilotHasLoggedOut()
    {
        var remaining = new StoredCharacter(1, "Remaining Pilot", "refresh", [], Now);
        var removed = new StoredCharacter(2, "Removed Pilot", "refresh", [], Now);
        using var replay = new ReplayEngine(Now, new ComputerConfig { Character = removed.Name, Enabled = false });
        var tokens = replay.Get<TokenStore>();
        tokens.Upsert(remaining);
        tokens.Upsert(removed);
        var position = replay.Get<PositionFeature>();
        Assert.Equal(removed.CharacterId, position.PickCharacter()?.CharacterId);
        Assert.True(replay.Get<EveSsoService>().Logout(removed.CharacterId));
        Assert.Equal(removed.Name, replay.Get<SettingsStore>().Current.Character);

        await position.PollPositionsAsync(client: false, appeared: false, stop: default);

        Assert.Equal(remaining.CharacterId, position.PickCharacter()?.CharacterId);
        Assert.Equal(remaining.CharacterId, replay.Pilot.Now.Who?.CharacterId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SwitchingPilotsDuringSystemLookupDiscardsTheOldEntry(bool rosterUpdated)
    {
        var now = new DateTime(2026, 11, 28, 20, 58, 0, DateTimeKind.Utc);
        var (esi, handler) = TestEsiClientFactory.Create();
        using var client = esi;
        var killHandler = new MockHttpMessageHandler().QueueJsonResponse(Array.Empty<object>());
        using var killHttp = new HttpClient(killHandler);
        using var replay = new ReplayEngine(now, new ComputerConfig { SystemReports = true }, esi,
            configure: b => b.Services.AddSingleton(new ZkillClient(killHttp)));
        var first = new StoredCharacter(1, "First Pilot", "refresh", [], now);
        var second = new StoredCharacter(2, "Second Pilot", "refresh", [], now);
        var tokens = replay.Get<TokenStore>();
        tokens.Upsert(first);
        tokens.Upsert(second);
        var settings = replay.Get<SettingsStore>();
        settings.Update(config => config.Character = first.Name);
        replay.Pilot.SetRoster([first, second], first);
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        replay.Pilot.MoveTo(ReplayEngine.Tama, () => 5, characterId: second.CharacterId);

        handler.QueueJsonResponse(Array.Empty<object>(), expiresIn: TimeSpan.FromMinutes(15));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.BeforeResponse = (_, ct) =>
        {
            entered.TrySetResult();
            return release.Task.WaitAsync(ct);
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var position = replay.Get<PositionFeature>();
        var pending = position.ReportSystem(stop.Token);
        try
        {
            await entered.Task.WaitAsync(stop.Token);
            settings.Update(config => config.Character = second.Name);
            if (rosterUpdated) replay.Pilot.SetRoster([first, second], second);
        }
        finally { release.TrySetResult(); }
        await pending;
        Assert.Empty(replay.Alerts.All);

        replay.Pilot.SetRoster([first, second], second);
        await position.ReportSystem(stop.Token);
        var report = Assert.Single(replay.Alerts.All);
        Assert.Equal(("system.report", (long?)second.CharacterId, (long?)ReplayEngine.Tama),
            (report.RuleId, report.CharacterId, report.SystemId));
    }

    [Theory]
    [InlineData(0, false, "0 player kills", "Quiet.")]
    [InlineData(1, false, "1 player kill", "1 player kill in the last hour.")]
    [InlineData(0, true, "at least 0 player kills", "at least 0 player kills in the last hour.")]
    public async Task SystemReportKeepsTheDelayedCutoffInTextAndSpeechShort(int count, bool partial, string description, string spoken)
    {
        var (esi, esiHandler) = TestEsiClientFactory.Create();
        esiHandler.QueueJsonResponse(Array.Empty<object>());
        using var handler = new MockHttpMessageHandler();
        var kills = count > 0 ? new[] { 68, 67, 3 }.Select(minutesAgo => new ZkillKill
        {
            KillmailId = minutesAgo, SolarSystemId = ReplayEngine.Tama, KillmailTime = Now.AddMinutes(-minutesAgo),
            Zkb = new() { LocationId = ReplayEngine.TamaNourvukaikenGate }
        }).ToArray() : [];
        if (partial) kills = [.. kills, new ZkillKill { KillmailId = 99, SolarSystemId = ReplayEngine.Tama }];
        handler.QueueResponse(HttpStatusCode.OK, kills, age: TimeSpan.FromMinutes(2));
        using var http = new HttpClient(handler);
        using var replay = new ReplayEngine(Now, new ComputerConfig { SystemReports = true }, esi,
            configure: b => b.Services.AddSingleton(sp => new ZkillClient(http, sp.GetRequiredService<TimeProvider>())));
        replay.Pilot.MoveTo(ReplayEngine.Tama, 1);

        await replay.Get<PositionFeature>().ReportSystem(default);

        var alert = Assert.Single(replay.Alerts.All, a => a.RuleId == "system.report");
        Assert.Contains($"{description} in the hour ending at 11:53 UTC", alert.Text);
        Assert.Equal($"Tama. low-sec, 0.3. {spoken}", alert.Speech);
        var payload = alert.Payload!.Value;
        Assert.Equal(count, payload.GetProperty("gate_kills").GetInt32());
        Assert.Equal(Now.AddMinutes(-7), payload.GetProperty("coverage_through").GetDateTime());
        Assert.Equal(partial, payload.GetProperty("totals_are_lower_bounds").GetBoolean());
        Assert.EndsWith("/pastSeconds/7200/", Assert.Single(handler.Requests).RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task SystemReportExcludesNpcAttackersFromPlayerAndGateCounts()
    {
        var (esi, esiHandler) = TestEsiClientFactory.Create();
        using var client = esi;
        esiHandler.QueueJsonResponse(new[] { new SystemKills { SystemId = ReplayEngine.Tama, ShipKills = 2, PodKills = 1 } });
        var kills = new[]
        {
            new ZkillKill
            {
                KillmailId = 1, SolarSystemId = ReplayEngine.Tama, KillmailTime = Now.AddMinutes(-10),
                Attackers = [new() { CorporationId = 1000125 }], Zkb = new() { LocationId = ReplayEngine.TamaNourvukaikenGate }
            },
            new ZkillKill
            {
                KillmailId = 2, SolarSystemId = ReplayEngine.Tama, KillmailTime = Now.AddMinutes(-10),
                Attackers = [new() { CharacterId = 90000001 }], Zkb = new() { LocationId = ReplayEngine.TamaNourvukaikenGate }
            }
        };
        using var http = new HttpClient(new MockHttpMessageHandler().QueueJsonResponse(kills));
        using var replay = new ReplayEngine(Now, new ComputerConfig { SystemReports = true }, esi,
            configure: b => b.Services.AddSingleton(sp => new ZkillClient(http, sp.GetRequiredService<TimeProvider>())));
        replay.Pilot.MoveTo(ReplayEngine.Tama, 1);

        await replay.Get<PositionFeature>().ReportSystem(default);

        var alert = Assert.Single(replay.Alerts.All);
        Assert.Contains("1 player kill", alert.Text);
        Assert.Contains("2 ship / 1 pod kills", alert.Text);
        Assert.Equal("Tama. low-sec, 0.3. 1 player kill in the last hour.", alert.Speech);
        Assert.Equal(1, alert.Payload!.Value.GetProperty("player_kills").GetInt32());
        Assert.Equal(1, alert.Payload.Value.GetProperty("gate_kills").GetInt32());
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(null, true)]
    [InlineData(null, false)]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.OK, false)]
    public async Task SystemReportDistinguishesZeroEsiTotalsFromUnavailableTotals(HttpStatusCode? esiStatus, bool zkillAvailable)
    {
        var (esi, esiHandler) = TestEsiClientFactory.Create();
        using var client = esi;
        var hasTotals = esiStatus == HttpStatusCode.OK;
        if (hasTotals) esiHandler.QueueJsonResponse(new[] { new SystemKills { SystemId = ReplayEngine.Jita, ShipKills = 2, PodKills = 1 } });
        else if (esiStatus is { } failure) esiHandler.QueueResponse(failure);
        else esiHandler.QueueJsonResponse(JsonSerializer.SerializeToElement<object?>(null));
        var handler = new MockHttpMessageHandler();
        if (zkillAvailable) handler.QueueJsonResponse(Array.Empty<object>());
        else handler.Queue404();
        using var http = new HttpClient(handler);
        using var replay = new ReplayEngine(Now, new ComputerConfig { SystemReports = true }, esi,
            configure: b => b.Services.AddSingleton(sp => new ZkillClient(http, sp.GetRequiredService<TimeProvider>())));
        replay.Pilot.MoveTo(ReplayEngine.Tama, 1);

        await replay.Get<PositionFeature>().ReportSystem(default);

        var alert = Assert.Single(replay.Alerts.All);
        var expected = "Entered Tama (low-sec 0.3).";
        if (zkillAvailable)
        {
            expected += " 0 player kills in the hour ending at 11:55 UTC (zKillboard)";
            if (hasTotals) expected += "; ESI hourly: 0 ship / 0 pod kills";
            expected += ".";
        }
        else if (hasTotals) expected += " 0 ship kills and 0 pod kills in the last hour (ESI; includes CONCORD kills).";
        Assert.Equal(expected, alert.Text);
        var payload = alert.Payload!.Value;
        foreach (var key in new[] { "esi_ship_kills", "esi_pod_kills" })
        {
            Assert.Equal(hasTotals, payload.TryGetProperty(key, out var total));
            if (hasTotals) Assert.Equal(0, total.GetInt64());
        }
        Assert.Single(handler.Requests);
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
