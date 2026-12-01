using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Tools;
using EveBoardComputer.Tests.Computer.Replay;
using Microsoft.Extensions.DependencyInjection;
using static EveBoardComputer.Tests.Computer.Replay.ReplayEngine;

namespace EveBoardComputer.Tests.Computer;

public sealed class AssistantWatchesTests
{
    private static readonly DateTime Now = new(2026, 11, 30, 16, 0, 0, DateTimeKind.Utc);
    private const long Pilot = 42, KedamaToOkkamon = 51, OkkamonToSujarento = 52, TamaToKedama = 53;

    [Fact]
    public void NamedGateIntelCanMatchWithoutKillfeedAndClearReportsDoNotMatch()
    {
        using var flight = NewFlight(config: new ComputerConfig
        {
            Killfeed = false, ChatIntel = true, IntelChannels = ["Intel"]
        });
        var watches = flight.Get<AssistantWatches>();
        var proposed = watches.Propose(Draft(SetTrip(flight)), "Claude");
        watches.SetState(Pilot, proposed.Id, "proposed", "armed");

        flight.Chat.HandleIntel("Intel", "[ 2026.11.30 16:00:00 ] Scout > Kedama +3 reds");
        flight.Chat.HandleIntel("Intel", "[ 2026.11.30 16:00:00 ] Scout > Okkamon gate in Kedama clear");
        watches.Step();
        Assert.Empty(Alerts(flight));

        flight.Time.Advance(TimeSpan.FromSeconds(1));
        flight.Chat.HandleIntel("Intel", "[ 2026.11.30 16:00:01 ] Scout > Okkamon gate in Kedama +3 reds");
        watches.Step();
        Assert.Null(Assert.Single(Alerts(flight)).Confidence);
        var hit = watches.CurrentAlert(Pilot, phone: true)?.LastMatch;
        Assert.Equal("Hostiles reported", hit?.Title);
        Assert.Equal("Intel", hit?.Source);
    }

    [Fact]
    public void CurrentMatchRefreshesDuringCooldownAndClearRemovesItOnBothDisplays()
    {
        using var flight = NewFlight(config: new ComputerConfig
        {
            Killfeed = false, ChatIntel = true, IntelChannels = ["Intel"]
        });
        var watches = flight.Get<AssistantWatches>();
        var rule = watches.Propose(Draft(SetTrip(flight)) with { Delivery = "both" }, "Codex");
        watches.SetState(Pilot, rule.Id, "proposed", "armed");
        flight.Chat.HandleIntel("Intel", "[ 2026.11.30 16:00:00 ] Demo Pilot > Okkamon gate in Kedama +3 reds");
        watches.Step();
        var first = Assert.Single(Alerts(flight));
        var place = first.Subject;
        Assert.NotNull(watches.DesktopAlert(Pilot, rule.Id, place, Now));

        flight.Time.Advance(TimeSpan.FromMinutes(4));
        flight.Chat.HandleIntel("Intel", "[ 2026.11.30 16:04:00 ] Demo Pilot > Okkamon gate in Kedama +3 reds");
        watches.Step();
        flight.Time.Advance(TimeSpan.FromMinutes(2));
        Assert.Single(Alerts(flight));
        Assert.Equal(Now.AddMinutes(4), watches.CurrentAlert(Pilot, phone: true)?.LastMatch?.EvidenceAt);
        Assert.Equal(Now.AddMinutes(4), watches.CurrentAlert(Pilot, phone: false)?.LastMatch?.EvidenceAt);
        Assert.Null(watches.DesktopAlert(Pilot, rule.Id, place, Now));

        flight.Chat.HandleIntel("Intel", "[ 2026.11.30 16:06:00 ] Demo Pilot > Okkamon gate in Kedama clear");
        Assert.Null(watches.CurrentAlert(Pilot, phone: true));
        Assert.Null(watches.CurrentAlert(Pilot, phone: false));
        Assert.Null(Assert.Single(watches.Views(Pilot)).LastMatch);
    }

    [Fact]
    public async Task OnlyAnArmedRuleMatchesFreshEvidenceOnTheRemainingCrossings()
    {
        using var flight = NewFlight();
        var route = SetTrip(flight);
        var watches = flight.Get<AssistantWatches>();
        var draft = Draft(route);
        var rule = watches.Propose(draft, "Codex");
        Assert.Equal("proposed", rule.State);
        Assert.Equal(rule, watches.Propose(draft, "Codex"));
        Assert.Equal("Sujarento", rule.Destination);
        Assert.Equal(Now.AddHours(3), rule.ExpiresAt);
        Assert.Equal("Codex", Assert.Single(flight.Get<WriteReceipts>().For(Pilot, "assistant_watch")).Actor);

        Camp(flight, Tama, TamaNourvukaikenGate, Now); // off path
        Camp(flight, Okkamon, OkkamonToSujarento, Now); // departure from the second system is crossing three
        Camp(flight, Kedama, KedamaToOkkamon, Now.AddMinutes(-5)); // stale
        Camp(flight, Tama, TamaToKedama, Now.AddMinutes(1)); // future
        watches.Step();
        Assert.Empty(Alerts(flight));
        watches.SetState(Pilot, rule.Id, "proposed", "armed");
        watches.Step();
        Assert.Empty(Alerts(flight));

        Camp(flight, Kedama, KedamaToOkkamon, Now);
        watches.Step();
        watches.Step();
        var alert = Assert.Single(Alerts(flight));
        Assert.Equal(Pilot, alert.CharacterId);
        Assert.Contains("Kedama / Okkamon", alert.Text);
        Assert.Contains("2 jumps", alert.Text);
        Assert.Contains("Codex watch", alert.Text);
        Assert.False(alert.Spoken);
        Assert.Null(watches.CurrentAlert(Pilot, phone: false));
        Assert.Equal(Now, watches.CurrentAlert(Pilot, phone: true)!.LastMatch!.EvidenceAt);
        using var read = JsonDocument.Parse(await ComputerTools.Computer(flight.Get<IBoardComputerView>(), "watches",
            characterId: Pilot, tripId: route));
        var current = Assert.Single(read.RootElement.GetProperty("data").EnumerateArray());
        Assert.True(current.GetProperty("armed").GetBoolean());
        Assert.Equal("Kedama / Okkamon gate", current.GetProperty("LastMatch").GetProperty("Place").GetString());

        watches.SetState(Pilot, rule.Id, "armed", "paused");
        Assert.Null(watches.CurrentAlert(Pilot, phone: true));
        flight.Pilot.MoveTo(Kedama, 5);
        watches.Step();
        Assert.Single(Alerts(flight));
        watches.SetState(Pilot, rule.Id, "paused", "armed");
        watches.Step();
        Assert.Equal(2, Alerts(flight).Length); // the previously out-of-range camp on crossing three
        var nearest = Assert.IsType<WatchMatch>(Assert.Single(watches.Views(Pilot)).LastMatch);
        Assert.Equal(("Kedama / Okkamon gate", 1), (nearest.Place, nearest.Jumps));

        flight.Pilot.MoveTo(Sujarento, 5);
        watches.Step();
        Assert.Empty(watches.Views(Pilot));
    }

    [Fact]
    public void ValidationBindsTheDraftToALinkedPilotAndTheExactTrip()
    {
        using var flight = NewFlight();
        var route = SetTrip(flight);
        var watches = flight.Get<AssistantWatches>();
        var draft = Draft(route);
        Assert.Throws<EngineCharacterMismatchException>(() => watches.Propose(draft with { PilotId = Pilot + 1 }, "Codex"));
        Assert.Throws<ArgumentException>(() => watches.Propose(draft with { Trigger = "reroute" }, "Codex"));
        Assert.Throws<ArgumentException>(() => watches.Propose(draft with { Delivery = "reroute" }, "Codex"));
        Assert.Throws<ArgumentException>(() => watches.Propose(draft with { MaxJumps = 0 }, "Codex"));
        Assert.Throws<ArgumentException>(() => watches.Propose(draft with { ExpiresAt = Now.AddDays(2) }, "Codex"));
        Assert.Throws<ArgumentException>(() => watches.Propose(draft with { ExpiresAt = Now }, "Codex"));
        var proposed = watches.Propose(draft with { ExpiresAt = Now.AddMinutes(1) }, "Codex");
        watches.SetState(Pilot, proposed.Id, "proposed", "armed");

        flight.Time.Advance(TimeSpan.FromMinutes(1));
        Camp(flight, Kedama, KedamaToOkkamon, Now.AddMinutes(1));
        watches.Step();
        Assert.Empty(watches.Views(Pilot));
        Assert.Empty(Alerts(flight));

        var active = watches.Propose(draft, "Codex");
        Assert.NotEqual(route, SetTrip(flight)); // a new trip to the same destination
        Assert.Empty(watches.Views(Pilot));
        Assert.Throws<ArgumentException>(() => watches.Propose(draft, "Codex"));
        Assert.Throws<InvalidOperationException>(() => watches.SetState(Pilot, active.Id, "proposed", "armed"));
    }

    [Fact]
    public void AWatchOnlyTripAndItsLastMatchSurviveAnEngineRestart()
    {
        var folder = Directory.CreateTempSubdirectory("evebc-watch-");
        try
        {
            WatchRuleView match;
            using (var first = NewFlight(folder.FullName))
            {
                var watches = first.Get<AssistantWatches>();
                var draft = Draft(SetTrip(first)) with { Delivery = "desktop" };
                var proposed = watches.Propose(draft, "Claude");
                watches.SetState(Pilot, proposed.Id, "proposed", "armed");
                Camp(first, Kedama, KedamaToOkkamon, Now);
                watches.Step();
                match = watches.CurrentAlert(Pilot, phone: false)!;
                Assert.NotNull(match);
                Assert.Null(watches.CurrentAlert(Pilot, phone: true));
            }

            using var restarted = NewFlight(folder.FullName);
            var resumed = restarted.Get<AssistantWatches>();
            Camp(restarted, Kedama, KedamaToOkkamon, Now);
            resumed.Step();
            Assert.Equal(match, Assert.Single(resumed.Views(Pilot)));
            Assert.Empty(Alerts(restarted));
            restarted.Pilot.SetWho(new(Pilot + 1, "Other Pilot", "", [], Now));
            resumed.Step();
            Assert.Empty(resumed.Views(Pilot));
            Assert.Null(resumed.CurrentAlert(Pilot, phone: false));
        }
        finally { folder.Delete(recursive: true); }
    }

    private static ReplayEngine NewFlight(string? folder = null, ComputerConfig? config = null)
    {
        var flight = new ReplayEngine(Now, config ?? new ComputerConfig(), configure: b =>
        {
            if (folder is not null) b.Services.AddSingleton(new ComputerOptions { DataPath = folder });
        });
        var sde = ReplayEngine.Sde();
        sde.GateDestinations[KedamaToOkkamon] = Okkamon;
        sde.GateDestinations[OkkamonToSujarento] = Sujarento;
        sde.GateDestinations[TamaToKedama] = Kedama;
        flight.Pilot.SetSde(sde);
        flight.Pilot.SetWho(new(Pilot, "Hauler", "", [], Now));
        flight.Pilot.SetOnline(true);
        flight.Pilot.MoveTo(Tama, 5);
        return flight;
    }

    private static Guid SetTrip(ReplayEngine flight)
    {
        var route = flight.Get<RouteFeature>();
        route.Apply(new(Sujarento, WatchOnly: true));
        return route.Watch.Current!.TripId;
    }

    private static WatchRuleDraft Draft(Guid tripId) => new(Pilot, tripId, "fresh_camp", 2, "phone", null);
    private static Alert[] Alerts(ReplayEngine flight) => flight.Alerts.All.Where(a => a.RuleId == AssistantWatches.AlertRule).ToArray();

    private static void Camp(ReplayEngine flight, long system, long gate, DateTime at)
    {
        List<ThreatField.Attacker> campers = [new(123, 456, null, 419, "Hurricane", false)];
        flight.Killfeed.Threats.Add(new(at.AddSeconds(-1), system, gate, 25, "Rifter", false, campers) { VictimId = 101 });
        flight.Killfeed.Threats.Add(new(at, system, gate, 25, "Rifter", false, campers) { VictimId = 102 });
    }
}
