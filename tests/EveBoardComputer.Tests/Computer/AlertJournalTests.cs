using System.Text.Json;
using EveBoardComputer.Computer;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EveBoardComputer.Tests.Computer;

/// <summary>The structured event journal (events.jsonl) and the alert bus writing it next to alerts.log.</summary>
public sealed class AlertJournalTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "evebc-journal-" + Guid.NewGuid().ToString("N"));

    public AlertJournalTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try { Directory.Delete(_folder, true); } catch (IOException) { }
    }

    private AlertBus Bus(out AlertJournal journal, ComputerConfig? config = null)
    {
        var settings = new SettingsStore(null);
        if (config is not null) settings.Freeze(config);
        var options = new ComputerOptions { DataPath = _folder };
        journal = new AlertJournal(_folder);
        return new AlertBus(settings, options, new SpeechService(settings, options, NullLogger<SpeechService>.Instance), journal, [new AlertTextLog(options)]);
    }

    [Fact]
    public void Raise_WritesTheTextLogAndOneStructuredLine()
    {
        var bus = Bus(out var journal, new ComputerConfig { Voice = true });
        bus.Raise(2, "kill", "Kill in your system in Amamake: Vexor (31.4M ISK) by 6 pilots.", "Kill in your system, Amamake.",
            key: "kill:30002537", url: "https://zkillboard.com/kill/1/",
            facts: new AlertFacts("killfeed.kill", null, 30002537, "Vexor", new { killmail_id = 1, jumps = 0, attackers = 6 }));

        Assert.Contains("[URGENT] kill: Kill in your system in Amamake", File.ReadAllText(Path.Combine(_folder, "alerts.log")));
        var line = Assert.Single(File.ReadAllLines(journal.Path!));
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        Assert.Equal("killfeed.kill", root.GetProperty("rule_id").GetString());
        Assert.Equal(30002537, root.GetProperty("system_id").GetInt64());
        Assert.Equal("Vexor", root.GetProperty("subject").GetString());
        Assert.Equal("Kill in your system, Amamake.", root.GetProperty("speech").GetString());
        Assert.Equal(6, root.GetProperty("payload").GetProperty("attackers").GetInt32());
        Assert.False(root.TryGetProperty("confidence", out _)); // nulls are left out
        Assert.False(root.GetProperty("spoken").GetBoolean());
    }

    private sealed class RecordingSpeech : ISpeechOutput
    {
        public bool AlertsMuted { get; set; }
        public List<SpeechArbiter.Item> Items { get; } = [];

        public void Enqueue(SpeechArbiter.Item item) => Items.Add(item);
    }

    [Fact]
    public void UrgentAlert_ReachesEveryWorkingDestinationWhenTheLogAndListenersThrow()
    {
        var options = new ComputerOptions { DataPath = _folder };
        Directory.CreateDirectory(Path.Combine(_folder, AlertTextLog.FileName));
        using var settings = new SettingsStore(null);
        settings.Update(c => c.Voice = true);
        var journal = new AlertJournal(_folder);
        var speech = new RecordingSpeech();
        var bus = new AlertBus(settings, options, speech, journal, [new AlertTextLog(options)]);
        var live = new List<Alert>();
        var push = new List<Alert>();
        var interruptions = new List<Alert>();
        bus.Raised += _ => throw new InvalidOperationException();
        bus.Raised += live.Add;
        bus.Interrupt += _ => throw new InvalidOperationException();
        bus.Interrupt += interruptions.Add;
        bus.OfferPush += push.Add;

        var raised = bus.Raise(2, "intel", "Gate camp", key: "gate", delivery: Gate());

        Assert.NotNull(raised);
        Assert.Single(File.ReadAllLines(journal.Path!));
        Assert.Equal(raised, Assert.Single(live));
        Assert.Equal(raised, Assert.Single(push));
        Assert.Equal(raised, Assert.Single(interruptions));
        Assert.Equal("Gate camp", Assert.Single(speech.Items).Text);
    }

    [Fact]
    public void Raise_WithoutFacts_UsesTheKindAsRule_AndSameTextIsNoSpeech()
    {
        var bus = Bus(out _);
        var alert = bus.Raise(1, "status", "Board computer active.", "Board computer active.")!;
        Assert.Equal("status", alert.RuleId);
        Assert.Null(alert.Speech);
        Assert.Null(alert.Payload);
    }

    [Fact]
    public void NoSpeech_LeavesTheJournalAndUrgentDeliveryIntact()
    {
        var config = new ComputerConfig { Voice = true };
        config.Events["combat"] = new EventRule { Speak = false };
        var bus = Bus(out var journal, config);
        var visual = new List<Alert>();
        var urgent = new List<Alert>();
        bus.Raised += visual.Add;
        bus.Interrupt += alert => urgent.Add(alert);

        var info = Assert.IsType<Alert>(bus.Raise(0, "system", "Jumped to Hek."));
        var fight = Assert.IsType<Alert>(bus.Raise(2, "combat", "Tackled.", delivery: Gate()));

        Assert.False(info.Spoken);
        Assert.False(fight.Spoken);
        Assert.Equal([info, fight], journal.Recent(10));
        Assert.Equal([info, fight], visual);
        Assert.Equal(fight, Assert.Single(urgent));
    }

    [Fact]
    public void FreshSettings_KeepUrgentAndVisualDeliveryWithSpeechOff()
    {
        var bus = Bus(out var journal);
        Alert? visual = null, urgent = null;
        bus.Raised += alert => visual = alert;
        bus.Interrupt += alert => urgent = alert;

        var fight = Assert.IsType<Alert>(bus.Raise(2, "combat", "Tackled.", delivery: Gate()));
        Assert.False(fight.Spoken);
        Assert.Equal(fight, Assert.Single(journal.Recent(10)));
        Assert.Equal(fight, visual);
        Assert.Equal(fight, urgent);
    }

    private static AlertDelivery Gate()
    {
        var now = DateTime.UtcNow;
        return new("gate", 1, "Likely gate camp", 1, "Demo Pilot", "Osoggur", now, now.AddSeconds(30),
            now.AddMinutes(5), AwayAlerts.Gate, FromSystem: 2, NextSystem: 3);
    }

    [Fact]
    public void IncidentsRepeatOnlyOnEscalationAndMuteKeepsTheJournal()
    {
        using var settings = new SettingsStore(null);
        settings.Freeze(new ComputerConfig { Voice = true });
        var speech = new RecordingSpeech();
        var at = DateTime.UtcNow;
        var clock = new FakeTimeProvider(at);
        var journal = new AlertJournal(_folder);
        var bus = new AlertBus(settings, new ComputerOptions { DataPath = _folder }, speech, journal, [], clock);
        var interruptions = new List<Alert>();
        var offers = new List<Alert>();
        bus.Interrupt += interruptions.Add;
        bus.OfferPush += offers.Add;
        var gate = Gate() with { Observed = at, Expires = at.AddSeconds(30), IncidentUntil = at.AddMinutes(5) };
        var camp = Assert.IsType<Alert>(bus.Raise(2, "intel", "Gate camp", key: "gate", delivery: gate));
        Assert.Equal(camp, bus.Live);
        Assert.Null(bus.Raise(2, "intel", "Gate camp", key: "gate", delivery: gate));
        var escalated = Assert.IsType<Alert>(bus.Raise(2, "intel", "Smartbombs", key: "gate", delivery: gate with { Stage = 2 }));
        Assert.NotEqual(camp.Id, escalated.Id);
        Assert.Equal(escalated, bus.Live);
        Assert.Equal(escalated.Id, new AlertJournal(_folder).Find(escalated.Id!.Value)?.Id);

        speech.AlertsMuted = true;
        bus.ClearLive();
        var muted = Assert.IsType<Alert>(bus.Raise(2, "combat", "Tackle", delivery: gate with { Incident = "tackle", Away = AwayAlerts.Tackle }));
        speech.AlertsMuted = false;
        Assert.Null(bus.Live);
        Assert.False(muted.Spoken);
        Assert.Equal([camp, escalated], interruptions);
        Assert.Equal(interruptions, offers);
        Assert.Equal(2, speech.Items.Count);
        Assert.Equal([camp, escalated, muted], journal.Recent(10));

        clock.Advance(TimeSpan.FromSeconds(30));
        var stale = Assert.IsType<Alert>(bus.Raise(2, "combat", "Late log", delivery: gate with { Incident = "late" }));
        Assert.Null(stale.Delivery);
        Assert.False(stale.Spoken);
    }

    [Fact]
    public void Raise_SilencedOrCooledDown_IsNotJournaled()
    {
        var config = new ComputerConfig();
        config.Events["market"] = new EventRule { Enabled = false };
        var bus = Bus(out var journal, config);
        Assert.Null(bus.Raise(1, "market", "Undercut."));
        Assert.NotNull(bus.Raise(1, "intel", "Tama", key: "intel:1"));
        Assert.Null(bus.Raise(1, "intel", "Tama again", key: "intel:1"));
        Assert.Equal(["Tama"], journal.Recent(10).Select(a => a.Text));
    }

    [Fact]
    public void Recent_ComesBackAfterARestart_FromTheFile()
    {
        var bus = Bus(out _);
        for (var i = 0; i < AlertJournal.Keep + 20; i++)
            bus.Raise(0, "system", $"alert {i}", facts: new AlertFacts("system.report", SystemId: 30000142 + i));

        var reopened = new AlertJournal(_folder);
        var recent = reopened.Recent(1000);
        Assert.Equal(AlertJournal.Keep, recent.Count);
        Assert.Equal($"alert {AlertJournal.Keep + 19}", recent[^1].Text);
        Assert.Equal(30000142 + AlertJournal.Keep + 19, recent[^1].SystemId);
        Assert.Equal(DateTimeKind.Utc, recent[^1].Time.Kind);
    }

    [Fact]
    public void RecentIncludesRetainedAlertsAfterRotationAndRestart()
    {
        var journal = new AlertJournal(_folder);
        var now = DateTime.UtcNow;
        using (var stream = File.Create(journal.Path!))
        {
            stream.SetLength(AlertJournal.RotateAt);
            stream.Position = stream.Length;
            stream.WriteByte((byte)'\n');
        }
        File.AppendAllLines(journal.Path!, Enumerable.Range(0, AlertJournal.Keep + 2)
            .Select(i => AlertJournal.ToLine(new(now.AddSeconds(i), 0, "system", $"alert {i}"))));
        File.AppendAllText(journal.Path!, "{broken\n");
        journal.Append(new(now.AddSeconds(AlertJournal.Keep + 2), 0, "system", "after rotation"));

        Assert.True(File.Exists(Path.Combine(_folder, "events.1.jsonl")));
        var recent = new AlertJournal(_folder).Recent(AlertJournal.Keep);
        Assert.Equal(journal.Recent(AlertJournal.Keep), recent);
        Assert.Equal("alert 3", recent[0].Text);
        Assert.Equal("after rotation", recent[^1].Text);
    }

    [Fact]
    public void ReadFile_SkipsBrokenLines()
    {
        var path = Path.Combine(_folder, AlertJournal.FileName);
        var good = AlertJournal.ToLine(new Alert(new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc), 1, "intel", "Tama +5", RuleId: "intel.report", Confidence: 0.5));
        File.WriteAllLines(path, [good, "{not json", "", good]);
        var all = AlertJournal.ReadFile(path).ToList();
        Assert.Equal(2, all.Count);
        Assert.Equal(0.5, all[0].Confidence);
    }

    [Fact]
    public void ANewAlertSurvivesAnUnterminatedLineFromThePreviousRun()
    {
        var journal = new AlertJournal(_folder);
        var now = DateTime.UtcNow;
        journal.Append(new(now, 1, "status", "Before"));
        File.AppendAllText(journal.Path!, "{broken");
        new AlertJournal(_folder).Append(new(now.AddSeconds(1), 1, "status", "After"));

        Assert.Equal(["Before", "After"], new AlertJournal(_folder).Recent(10).Select(a => a.Text));
    }

    [Fact]
    public void TextLogKeepsOnlyOneRotatedGeneration()
    {
        var log = new AlertTextLog(new ComputerOptions { DataPath = _folder });
        var previous = log.Path + ".1";
        File.WriteAllText(previous, "old generation");
        using (var stream = File.Create(log.Path)) stream.SetLength(AlertTextLog.RotateAt);
        log.Write(new(DateTime.UtcNow, 1, "status", "Demo alert"));

        Assert.Equal(AlertTextLog.RotateAt, new FileInfo(previous).Length);
        Assert.Contains("Demo alert", Assert.Single(File.ReadAllLines(log.Path)));
        Assert.Equal(2, Directory.GetFiles(_folder, "alerts.log*").Length);
    }

    [Fact]
    public void ControlCharacters_StayInsideTheirLine()
    {
        var bus = Bus(out var journal);
        bus.Raise(1, "intel", "Tama\n2026-11-29 [URGENT] forged", facts: new AlertFacts("intel.report", Subject: "x\r\ny"));
        Assert.Single(File.ReadAllLines(journal.Path!));
        Assert.Equal("x\r\ny", AlertJournal.ReadFile(journal.Path!).Single().Subject);
    }

    [Fact]
    public void Alert_CrossesTheEngineChannelWithItsFacts()
    {
        var alert = new Alert(new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc), 2, "intel", "Probable gate camp", null,
            "threat.camp", 0.82, 30002537, "the Amamake gate", JsonSerializer.SerializeToElement(new { kills = 4 }), "Probable camp.", true);
        var back = JsonSerializer.Deserialize<Alert>(JsonSerializer.Serialize(alert, EngineChannel.Wire), EngineChannel.Wire)!;
        Assert.Equal(("threat.camp", 0.82, 30002537L, "the Amamake gate", "Probable camp.", true), (back.RuleId, back.Confidence, back.SystemId, back.Subject, back.Speech, back.Spoken));
        Assert.Equal(4, back.Payload!.Value.GetProperty("kills").GetInt32());
        // An older engine host sends none of them
        var old = JsonSerializer.Deserialize<Alert>("""{"Time":"2026-11-29T12:00:00Z","Priority":1,"Kind":"kill","Text":"Kill"}""", EngineChannel.Wire)!;
        Assert.Null(old.RuleId);
        Assert.Null(old.Payload);
    }

    [Fact]
    public void InMemoryJournal_WritesNothing()
    {
        var journal = new AlertJournal((string?)null);
        journal.Append(new Alert(DateTime.UtcNow, 0, "status", "hello"));
        Assert.Single(journal.Recent(5));
        Assert.Null(journal.Path);
    }
}
