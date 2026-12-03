using System.Text;
using EveBoardComputer.Computer;
using EveBoardComputer.Tests.Computer.Replay;
using EveBoardComputer.WebUi;

namespace EveBoardComputer.Tests.Computer;

public sealed class ChatIntelTests
{
    private static readonly DateTime Now = new(2026, 11, 29, 19, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("Tama_Intel_20261128_230322.txt", "Test Pilot", true)]
    [InlineData("Tama_Intel_20261128_230322.txt", "Other Pilot", false)]
    [InlineData("Tama_Intel_20261128_230322_90000001.txt", "Other Pilot", true)]
    [InlineData("Tama_Intel_20261128_230322_90000002.txt", "Test Pilot", false)]
    public void LiveIntelUsesTheChatLogIdOrListener(string fileName, string listener, bool matches)
    {
        var now = DateTime.UtcNow;
        using var replay = new ReplayEngine(now, new ComputerConfig());
        const long pilotId = 90000001;
        replay.Pilot.SetWho(new(pilotId, "Test Pilot", "", [], now));
        replay.Pilot.MoveTo(ReplayEngine.Nourvukaiken, 5);
        var log = Path.Combine(replay.ChatLogs, fileName);
        File.WriteAllLines(log, ["Channel Name: Tama Intel", $"Listener: {listener}"], Encoding.Unicode);
        replay.Chat.ReadOnce();
        File.AppendAllLines(log, [$"[ {now:yyyy.MM.dd HH:mm:ss} ] Scout > Nourvukaiken gate in Tama +3 reds"], Encoding.Unicode);

        replay.Chat.ReadOnce();

        if (matches)
        {
            Assert.Equal(pilotId, Assert.Single(replay.Alerts.All).CharacterId);
            Assert.True(Assert.Single(replay.Chat.Gates(pilotId, now)).Hostile);
        }
        else
        {
            Assert.Empty(replay.Alerts.All);
            Assert.Empty(replay.Chat.Gates(pilotId, now));
        }
    }

    [Fact]
    public void RescanReadsChatThatGrewAfterItsEmptyHeaderWasSeen()
    {
        var now = DateTime.UtcNow;
        using var replay = new ReplayEngine(now, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var log = Path.Combine(replay.ChatLogs, "Tama_Intel.txt");
        File.Create(log).Dispose();
        replay.Chat.ReadOnce();
        Assert.Empty(replay.Alerts.All);

        replay.Time.Advance(TimeSpan.FromSeconds(21));
        File.WriteAllLines(log,
        [
            "Channel Name: Tama Intel",
            $"[ {now:yyyy.MM.dd HH:mm:ss} ] Scout > Tama +5 on gate"
        ], Encoding.Unicode);
        replay.Chat.ReadOnce();

        Assert.Equal("intel.report", Assert.Single(replay.Alerts.All).RuleId);
        replay.Chat.ReadOnce();
        Assert.Single(replay.Chat.LastLines());
    }

    [Fact]
    public void SwitchingPilotsAfterValidationKeepsIntelWithTheLogOwner()
    {
        var config = new ComputerConfig();
        using var replay = new ReplayEngine(Now, config);
        replay.Pilot.MoveTo(ReplayEngine.Nourvukaiken, 5);
        var first = replay.Pilot.Now with { Who = new(101, "One", "", [], DateTimeOffset.UtcNow) };
        var second = first with { Who = new(202, "Two", "", [], DateTimeOffset.UtcNow) };
        var pilot = new SwitchingPilot(first, second);
        var source = new OneChatLog(new(new("Tama_Intel_20261129_185500_101.txt", "Tama Intel", CharacterId: 101),
            ["[ 2026.11.29 19:00:00 ] Scout > Nourvukaiken gate in Tama +3 reds"]));
        var chat = new ChatIntelFeature(source, replay.Get<SettingsStore>(), replay.Get<AlertBus>(), pilot,
            replay.Get<EveClientProbe>(), replay.Time);

        chat.ReadOnce();

        var alert = Assert.Single(replay.Alerts.All);
        Assert.Equal(101, alert.CharacterId);
        Assert.Equal(101, Assert.Single(chat.Gates(101, Now)).Pilot);
        Assert.Empty(chat.Gates(202, Now));
        Assert.Empty(chat.LastLines());
        pilot.FollowFirst();
        Assert.Single(chat.LastLines());
    }

    [Theory]
    [InlineData("Tama +5", "Tama", true)]
    [InlineData("Kedama +5", "Kedama", true)]
    [InlineData("Okkamon +5", "Okkamon", false)]
    [InlineData("Tama clear", "Tama", false)]
    [InlineData("Tama no hostiles", "Tama", false)]
    public void OnlyNearbyHostileIntelIsSpokenAndCuesThePhone(string report, string system, bool live)
    {
        using var replay = new ReplayEngine(Now, new ComputerConfig { Voice = true, IntelExpiryMinutes = 2 });
        var computer = replay.Get<BoardComputer>();
        const long pilotId = 90000001;
        replay.Pilot.SetWho(new(pilotId, "Test Pilot", "", [], Now));
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var offered = new List<Alert>();
        replay.Get<AlertBus>().OfferPush += offered.Add;

        replay.Chat.HandleIntel("Tama Intel", $"[ 2026.11.29 18:59:45 ] Scout > {report}");

        var alert = Assert.Single(replay.Alerts.All);
        Assert.Equal(live, alert.Spoken);
        var cues = WebUiEndpoints.PilotCues(computer, replay.Pilot.Now, null, null, null, []);
        if (live)
        {
            var delivery = Assert.IsType<AlertDelivery>(alert.Delivery);
            Assert.Equal((pilotId, "Test Pilot", system), (delivery.PilotId, delivery.Pilot, delivery.Place));
            Assert.Equal(0, delivery.Stage);
            Assert.Equal(Now.AddSeconds(15), delivery.Expires);
            Assert.Equal(AwayAlerts.Gate, delivery.Away);
            Assert.Same(alert, Assert.Single(offered));
            Assert.Equal(alert.Speech, Assert.Single(replay.Speech.All).Text);
            var cue = Assert.Single(cues);
            Assert.Equal(("warning", system), (cue.Tone, cue.Place));
        }
        else
        {
            Assert.Null(alert.Delivery);
            Assert.Empty(offered);
            Assert.Empty(replay.Speech.All);
            Assert.Empty(cues);
        }
    }

    [Theory]
    [InlineData("combat", "fight.under_fire", "Under fire", null)]
    [InlineData("route", RouteFeature.AutopilotStopped, "Autopilot stopped", ReplayEngine.Kedama)]
    public void NearbyHostileIntelKeepsTheExistingLiveAlert(string kind, string rule, string title, long? nextSystem)
    {
        using var replay = new ReplayEngine(Now, new ComputerConfig());
        const long pilotId = 90000001;
        replay.Pilot.SetWho(new(pilotId, "Test Pilot", "", [], Now));
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var bus = replay.Get<AlertBus>();
        Alert? RaiseWarning(DateTime at) => bus.Raise(2, kind, title, facts: new AlertFacts(rule),
            delivery: new(rule, 1, title, pilotId, "Test Pilot", "Tama", at, at.AddSeconds(10), at.AddSeconds(10),
                FromSystem: ReplayEngine.Tama, NextSystem: nextSystem));
        var warning = RaiseWarning(Now);
        Assert.NotNull(warning);
        Assert.Same(warning, bus.Live);

        replay.Chat.HandleIntel("Tama Intel", "[ 2026.11.29 19:00:00 ] Scout > Tama +5");

        Assert.Same(warning, bus.Live);
        Assert.NotNull(Assert.Single(replay.Alerts.All, alert => alert.RuleId == ChatIntelFeature.HostileReport).Delivery);

        replay.Time.Advance(TimeSpan.FromSeconds(11));
        replay.Chat.HandleIntel("Tama Intel", "[ 2026.11.29 19:00:11 ] Scout > Kedama +5");
        Assert.Equal(ChatIntelFeature.HostileReport, bus.Live?.RuleId);

        var nextWarning = RaiseWarning(replay.Time.GetUtcNow().UtcDateTime);
        Assert.NotNull(nextWarning);
        Assert.Same(nextWarning, bus.Live);
    }

    [Fact]
    public void QueuedHostileIntelIsDroppedAfterThePilotLeaves()
    {
        using var replay = new ReplayEngine(Now, new ComputerConfig { Voice = true });
        var computer = replay.Get<BoardComputer>();
        replay.Pilot.SetWho(new(90000001, "Test Pilot", "", [], Now));
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        replay.Chat.HandleIntel("Tama Intel", "[ 2026.11.29 19:00:00 ] Scout > Tama +5");
        var alert = Assert.Single(replay.Alerts.All);
        Assert.True(computer.CanInterrupt(alert));
        var arbiter = new SpeechArbiter();
        arbiter.Add(Assert.Single(replay.Speech.All), -1);

        replay.Time.Advance(TimeSpan.FromSeconds(1));
        replay.Pilot.MoveTo(ReplayEngine.Kedama, 5);

        Assert.Empty(arbiter.Take(replay.Time.GetUtcNow().UtcDateTime, inCombat: false));
    }

    [Fact]
    public void SlightlyFutureHostileIntelIsDeliveredAtTheCurrentTime()
    {
        using var replay = new ReplayEngine(Now, new ComputerConfig { Voice = true, IntelExpiryMinutes = 2 });
        replay.Pilot.SetWho(new(90000001, "Test Pilot", "", [], Now));
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);

        replay.Chat.HandleIntel("Tama Intel", "[ 2026.11.29 19:00:45 ] Scout > Tama +5");

        var report = Assert.Single(replay.Alerts.All);
        var delivery = Assert.IsType<AlertDelivery>(report.Delivery);
        Assert.Equal(Now, delivery.Observed);
        Assert.Equal(Now.AddSeconds(30), delivery.Expires);
        Assert.Same(report, replay.Get<AlertBus>().Live);
        Assert.Equal(Now, Assert.Single(replay.Speech.All).At);
    }

    [Fact]
    public void PreviewReportsTheLiveIntelCooldownWithoutConsumingIt()
    {
        var config = new ComputerConfig();
        using var replay = new ReplayEngine(Now, config);
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var fix = replay.Pilot.Now;
        const string line = "[ 2026.11.29 19:00:00 ] Scout > Tama +5 on gate";
        bool Suppressed(DateTime now) => Assert.Single(replay.Chat.TestDelivery("Tama Intel", line,
            config, fix.Sde!.SystemByName, fix.Near, now, fix.Who?.CharacterId).Triggers).OnCooldown;

        Assert.False(Suppressed(Now));
        replay.Chat.HandleIntel("Tama Intel", line);
        Assert.True(Suppressed(Now.AddSeconds(44)));
        Assert.False(Suppressed(Now.AddSeconds(45)));
        replay.Chat.HandleIntel("Tama Intel", line);
        Assert.Single(replay.Alerts.All);
        replay.Time.Advance(TimeSpan.FromSeconds(45));
        replay.Chat.HandleIntel("Tama Intel", line);
        Assert.Equal(2, replay.Alerts.All.Count);
    }

    [Fact]
    public async Task AssistantAlertReadsReturnChatFactsWithoutTheObservedText()
    {
        using var replay = new ReplayEngine(Now, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        const string raw = "Tama +5 on gate. Demo chat text";
        replay.Chat.HandleIntel("Demo Intel", $"[ 2026.11.29 19:00:00 ] Demo Pilot > {raw}");
        Assert.Contains(raw, Assert.Single(replay.Alerts.All).Text);
        var computer = replay.Get<IBoardComputerView>();

        var tool = await EveBoardComputer.Tools.ComputerTools.Computer(computer, "alerts");
        var resource = await EveBoardComputer.Tools.LiveResources.RecentAlerts(computer, default);
        foreach (var result in new[] { tool, resource })
        {
            Assert.DoesNotContain(raw, result);
            Assert.DoesNotContain("Demo Pilot", result);
            Assert.DoesNotContain("Demo Intel", result);
            Assert.Contains("chat_log", result);
            Assert.Contains("intel.report", result);
            Assert.Contains("Tama", result);
            Assert.Contains("observed", result);
        }
    }

    private sealed class SwitchingPilot(PilotFix first, PilotFix second) : IPilotContext
    {
        private int _reads;
        private bool _first;
        public PilotFix Now => _first || ++_reads <= 2 ? first : second;
        public int? JumpsTo(long systemId) => Now.Near.GetValueOrDefault(systemId);
        public void FollowFirst() => _first = true;
    }

    private sealed class OneChatLog(LogLines log) : ILogSources, ILogSource
    {
        public ILogSource Open(EveBoardComputer.Logs.LogKind kind) => this;
        public LogRead Read(DateTime now, Func<LogSourceFile, bool>? wanted = null) => new([], [log]);
    }

    [Fact]
    public void NamedGatePreservesChannelAndBothTimestamps()
    {
        var config = new ComputerConfig
        {
            IntelAliases = new(StringComparer.OrdinalIgnoreCase) { ["nouv"] = "Nourvukaiken" },
            IntelExpiryMinutes = 2
        };
        using var replay = new ReplayEngine(Now, config);
        replay.Pilot.MoveTo(ReplayEngine.Nourvukaiken, 5);
        var route = replay.Get<RouteFeature>();
        route.Apply(new(ReplayEngine.Kedama, Systems: [ReplayEngine.Nourvukaiken, ReplayEngine.Tama, ReplayEngine.Kedama], WatchOnly: true));
        replay.Chat.HandleIntel("Tama Intel", "[ 2026.11.29 18:59:00 ] Scout > NOUV gate in Tama +3 reds");
        replay.Chat.HandleIntel("Tama Intel", "[ 2026.11.29 18:59:30 ] Scout > Tama +7 on gate");
        var row = Assert.Single(route.View(replay.Pilot.Now)!.Reports);
        Assert.Equal(("arrival", "Tama Intel"), (row.Side, row.Source));
        Assert.Equal(Now.AddMinutes(-1), row.At);
        Assert.Equal(Now, row.Observed);
        replay.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(route.View(replay.Pilot.Now)!.Reports);
    }

    [Theory]
    [InlineData("Nourvukaiken gate in Tama no hostiles")]
    [InlineData("Nourvukaiken gate in Tama no reds or neuts")]
    [InlineData("Tama no hostiles")]
    public void NegatedHostileReportsStayOutOfGateEvidence(string message)
    {
        using var replay = new ReplayEngine(Now, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var warnings = new List<ChatIntelFeature.GateIntel>();
        replay.Chat.GateWarning += (gate, _) => warnings.Add(gate);
        replay.Chat.HandleIntel("Tama Intel", $"[ 2026.11.29 19:00:00 ] Scout > {message}");

        Assert.Equal("intel.raw", Assert.Single(replay.Alerts.All).RuleId);
        Assert.Empty(replay.Chat.Gates(null, Now));
        Assert.Empty(warnings);

        replay.Chat.HandleIntel("Tama Intel", "[ 2026.11.29 19:00:00 ] Scout > Nourvukaiken gate in Tama no neuts but +3 reds");
        Assert.True(Assert.Single(replay.Chat.Gates(null, Now)).Hostile);
        Assert.Single(warnings);
    }

    [Theory]
    [InlineData("Kedama clear, Tama +5 on gate")]
    [InlineData("Tama +5 on gate, Kedama clear")]
    public void ClausesAssignVerdictsToTheirOwnSystems(string message)
    {
        using var replay = new ReplayEngine(Now, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        replay.Chat.HandleIntel("Tama Intel", $"[ 2026.11.29 19:00:00 ] Scout > {message}");

        var hostile = Assert.Single(replay.Alerts.All, a => a.SystemId == ReplayEngine.Tama);
        Assert.Equal(("intel.report", 2), (hostile.RuleId, hostile.Priority));
        var clear = Assert.Single(replay.Alerts.All, a => a.SystemId == ReplayEngine.Kedama);
        Assert.Equal(("intel.clear", 0), (clear.RuleId, clear.Priority));
    }

    [Theory]
    [InlineData("Kedama and Tama clear")]
    [InlineData("Kedama, Tama clear")]
    [InlineData("Jita or Tama clear")]
    [InlineData("Tama clear?")]
    public void AmbiguousClearRemainsRawIntel(string message)
    {
        using var replay = new ReplayEngine(Now, new ComputerConfig());
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        replay.Chat.HandleIntel("Tama Intel", $"[ 2026.11.29 19:00:00 ] Scout > {message}");

        var raw = Assert.Single(replay.Alerts.All);
        Assert.Equal("intel.raw", raw.RuleId);
        Assert.Contains(message, raw.Text);
        replay.Chat.HandleIntel("Tama Intel", "[ 2026.11.29 19:00:01 ] Scout > Tama +5 on gate");
        Assert.Contains(replay.Alerts.All, a => a is { RuleId: "intel.report", Priority: 2, SystemId: ReplayEngine.Tama });
    }
    [Fact]
    public void PreviewMatchesLiveParsingWithAliasesAndDoesNotPublish()
    {
        var config = new ComputerConfig { IntelAliases = new(StringComparer.OrdinalIgnoreCase) { ["tma"] = "Tama" } };
        using var replay = new ReplayEngine(Now, config);
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var fix = replay.Pilot.Now;
        const string line = "[ 2026.11.29 19:00:00 ] Scout > TMA +5 on gate, Kedama clr";
        var test = ChatIntelFeature.Test("Tama Intel", line, config, fix.Sde!.SystemByName, fix.Near, Now);

        Assert.Empty(replay.Alerts.All);
        Assert.Empty(replay.Chat.LastLines());
        Assert.Null(test.Problem);
        Assert.Equal(Now.AddMinutes(15), test.Expires);
        replay.Chat.HandleIntel("Tama Intel", line);
        Assert.Equal(test.Triggers.Select(t => (t.SystemId, (string?)t.Rule, t.Priority)),
            replay.Alerts.All.Select(alert => (alert.SystemId!.Value, alert.RuleId, alert.Priority)));
        Assert.Equal("TMA +5 on gate, Kedama clr", Assert.Single(replay.Chat.LastLines()).Message);
    }

    [Fact]
    public void OldLinesExpireWithoutReplacingNewerChannelActivity()
    {
        var config = new ComputerConfig { IntelExpiryMinutes = 2 };
        using var replay = new ReplayEngine(Now, config);
        replay.Pilot.MoveTo(ReplayEngine.Tama, 5);
        var fix = replay.Pilot.Now;
        const string expired = "[ 2026.11.29 18:58:00 ] Scout > Tama clr";

        Assert.Equal("Expired line", ChatIntelFeature.Test("Tama Intel", expired, config, fix.Sde!.SystemByName, fix.Near, Now).Problem);
        replay.Chat.HandleIntel("Tama Intel", expired);
        Assert.Empty(replay.Alerts.All);
        Assert.Equal("Tama clr", Assert.Single(replay.Chat.LastLines()).Message);

        replay.Chat.HandleIntel("Tama Intel", "[ 2026.11.29 19:00:00 ] Scout > Tama +5");
        replay.Chat.HandleIntel("Tama Intel", expired);
        replay.Chat.HandleIntel("Local", "[ 2026.11.29 19:00:00 ] Scout > Tama clr");
        Assert.Single(replay.Alerts.All);
        Assert.Equal("Tama +5", Assert.Single(replay.Chat.LastLines()).Message);
    }
}
