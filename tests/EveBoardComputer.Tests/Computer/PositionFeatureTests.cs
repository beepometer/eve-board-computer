using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.Tests.Computer.Replay;
using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Tests.Computer;

public sealed class PositionFeatureTests
{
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
}
