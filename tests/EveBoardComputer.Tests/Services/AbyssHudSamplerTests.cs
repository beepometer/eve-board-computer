using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Logs;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services.Abyss;
using EveBoardComputer.Services.Abyss.Hud;
using Microsoft.Extensions.Time.Testing;

namespace EveBoardComputer.Tests.Services;

public sealed class AbyssHudSamplerTests : IDisposable
{
    private const long Pilot = 90000001, Other = 90000002, Pocket = 32000001, Hull = 34317;
    private static readonly DateTime Start = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("abyss-hud-");
    private readonly FakeTimeProvider _clock = new(Start);
    private static readonly AbyssHudRunKey Key = new(Pilot, Start);
    private readonly SdeLite _map = MakeMap();
    private AbyssHudPilot? _followed = new(Pilot, "Test Pilot", Guid.NewGuid());

    private string Folder => _temp.FullName;
    private AbyssHistory History() => new(new ComputerOptions { DataPath = Folder });

    [Fact]
    public async Task RestartsWithTheSameRunAndRepairsPartialTailWithoutDuplicates()
    {
        var history = History();
        history.TrackPosition(Pilot, _map, Pocket, Start);
        var source = new SyntheticSource(_clock);
        using (var first = Worker(history, source))
        {
            await first.StepAsync(default);
            Assert.Equal(1, source.Captures);
            SaveProfile();
            _clock.Advance(TimeSpan.FromSeconds(2.5));
            history.Observe(Pilot, "session", [Log(-1, "You entered Abyssal Deadspace")], _map, Pocket, _clock.GetUtcNow().UtcDateTime);
            await first.StepAsync(default);
        }
        File.AppendAllText(Key.PathIn(Folder), "{\"kind\":\"tick\"");
        _clock.Advance(TimeSpan.FromSeconds(7.5));
        using (var restarted = Worker(History(), new SyntheticSource(_clock)))
            await restarted.StepAsync(default);

        Assert.Single(File.ReadLines(Key.PathIn(Folder)), line => line.Contains("\"kind\":\"meta\""));
        Assert.Single(File.ReadLines(Key.PathIn(Folder)), line => line.Contains("\"downtimeMs\":7500"));
        var ticks = Ticks();
        Assert.Equal([1L, 2, 3], ticks.Select(t => t.Sequence));
        Assert.Equal([0d, 2500, 10000], ticks.Select(t => t.ElapsedMs));
        Assert.Equal(["uncalibrated", "observed", "observed"], ticks.Select(t => t.Quality));
        Assert.Null(ticks[0].ReportSample());
        var run = Assert.Single(history.Runs(Pilot));
        Assert.Equal(Start.AddSeconds(-1), run.Start);
        Assert.Equal(2, run.ReportSamples!.Length);
    }

    [Fact]
    public async Task EndInSameBatchAndDeadlinePreventNewCaptures()
    {
        var history = History();
        var source = new SyntheticSource(_clock);
        using var worker = Worker(history, source);
        _clock.Advance(TimeSpan.FromSeconds(3));
        history.Observe(Pilot, "session", [Log(0, "You entered Abyssal Deadspace"),
            Log(2, "You successfully exited the Abyssal Deadspace")], _map, Pocket, Start.AddSeconds(3));
        await worker.StepAsync(default);
        Assert.Equal(0, source.Captures);
        Assert.False(File.Exists(Key.PathIn(Folder)));

        var next = Start.AddMinutes(25);
        history.TrackPosition(Pilot, _map, 1, next.AddSeconds(-1));
        Assert.Equal(next, history.TrackPosition(Pilot, _map, Pocket, next));
        _clock.SetUtcNow(next.AddMinutes(20).AddSeconds(-1));
        await worker.StepAsync(default);
        _clock.Advance(TimeSpan.FromSeconds(2.5));
        await worker.StepAsync(default);
        Assert.Equal(1, source.Captures);
        Assert.Contains(File.ReadLines(new AbyssHudRunKey(Pilot, next).PathIn(Folder)), line => line.Contains("\"reason\":\"deadline\""));
    }

    [Fact]
    public async Task WindowLossStopsAndPilotSwitchDuringCaptureDropsTheFrame()
    {
        var history = History();
        SaveProfile();
        history.TrackPosition(Pilot, _map, Pocket, Start);
        var source = new SyntheticSource(_clock) { Gap = "minimized" };
        using var worker = Worker(history, source);
        await worker.StepAsync(default);

        _clock.Advance(TimeSpan.FromSeconds(2.5));
        source.Available = false;
        await worker.StepAsync(default);
        _clock.Advance(TimeSpan.FromSeconds(2.5));
        await worker.StepAsync(default);
        Assert.Equal(["minimized", "window_lost"], Ticks().Select(t => t.Quality));
        source.Available = true;
        source.Gap = null;
        source.OnCapture = () => _followed = new(Other, "Other Pilot", null);
        _clock.Advance(TimeSpan.FromSeconds(2.5));
        await worker.StepAsync(default);
        await worker.StepAsync(default);
        Assert.Equal(2, source.Captures);
        Assert.Equal(2, Ticks().Length);
        Assert.Null(Assert.Single(history.Runs(Pilot)).ReportSamples);
        Assert.False(File.Exists(new AbyssHudRunKey(Other, Start).PathIn(Folder)));
    }

    [Fact]
    public async Task EarlierKillmailClipsBothSinksAndReviewKeepsPercentUnits()
    {
        var history = History();
        SaveProfile();
        history.TrackPosition(Pilot, _map, Pocket, Start);
        history.SaveFit(Pilot, Start, new("fixture", Hull, 1, "destroyer", null, [], [], []) { CapacitorKey = "fixture" });
        using var worker = Worker(history, new SyntheticSource(_clock));
        for (int i = 0; i < 4; i++)
        {
            await worker.StepAsync(default);
            _clock.Advance(TimeSpan.FromSeconds(2.5));
        }
        Assert.Equal(4, Assert.Single(history.Runs(Pilot)).ReportSamples!.Length);
        history.ObserveKill(new Killmail
        {
            KillmailId = 9, KillmailTime = Start.AddSeconds(3), SolarSystemId = Pocket,
            Victim = new() { CharacterId = Pilot, ShipTypeId = Hull }
        }, _map, Pilot);
        await worker.StepAsync(default);
        var ticks = Ticks();
        Assert.Equal([Start, Start.AddSeconds(2.5)], ticks.Select(t => t.At.UtcDateTime));
        var samples = Assert.Single(history.Runs(Pilot)).Report!.Samples;
        Assert.Equal(2, samples.Length);
        Assert.All(samples, s =>
        {
            Assert.Equal("abyss_hud", s.Source);
            Assert.InRange(s.ArmorPct!.Value, 72, 78);
            Assert.Equal(0, s.HullPct);
            Assert.Equal(100, s.CapPct);
        });
        var name = $"20261201_000000_{Pilot}.txt";
        var logs = Path.Combine(Folder, "Gamelogs");
        Directory.CreateDirectory(logs);
        File.WriteAllLines(Path.Combine(logs, name), ["  Listener: Test Pilot", Log(1, "You entered Abyssal Deadspace")]);
        var input = new AbyssReviewInput("prediction", name, "Test Pilot", Start, Start.AddSeconds(10));
        var review = JsonSerializer.SerializeToElement(AbyssReview.Compare(new EveLogService(new() { Path = Folder }),
            "prediction", input, [], "Test Pilot", history, Pilot));
        Assert.Equal("abyss_hud", review.GetProperty("hp_source").GetString());
        Assert.Equal(samples[0].ArmorPct, review.GetProperty("observed_min_armor_pct").GetDouble());
        Assert.Equal(0, review.GetProperty("observed_min_hull_pct").GetDouble());
        Assert.Equal(2, review.GetProperty("comparisons")[0].GetProperty("hud_coverage").GetProperty("hull_samples").GetInt32());
        Assert.Empty(history.HudReviewSamples(Other, input));
    }

    private AbyssHudSampler.Worker Worker(AbyssHistory history, SyntheticSource source)
        => new(Folder, history, now => history.HudState(_followed, now), _clock, source, () => null);

    private AbyssHudTick[] Ticks() => AbyssHudJournal.Clip(Folder, Key, Start.AddMinutes(20));

    private void SaveProfile()
    {
        var path = AbyssHudProfile.PathIn(Folder, Pilot);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new AbyssHudProfile(1, Guid.NewGuid(), 380, 250,
            190.0 / 380, 127.0 / 250, 85, 6, "fixture", false)));
    }

    private static string Log(int second, string line) => $"[ {Start.AddSeconds(second):yyyy.MM.dd HH:mm:ss} ] (notify) {line}";

    private static SdeLite MakeMap()
    {
        var map = new SdeLite();
        map.Systems[1] = new("Normal", .5, 1, 2);
        map.Systems[Pocket] = new("AD001", -.99, 12000001, 22000001);
        map.Types[Hull] = new("Confessor", 1305, true, null);
        map.TypeLists[233] = new("Destroyers", [], [1305]);
        map.Index();
        return map;
    }

    private sealed class SyntheticSource(TimeProvider time) : IAbyssHudSource
    {
        private readonly HudBitmap _image = AbyssHudTests.Gauge(100, 75, 0);
        public bool Available { get; set; } = true;
        public string? Gap { get; set; }
        public Action? OnCapture { get; set; }
        public int Captures { get; private set; }
        public bool Bind(string pilotName) => Available;
        public AbyssHudCapture Capture(AbyssHudProfile? profile)
        {
            Captures++;
            OnCapture?.Invoke();
            if (Gap is { } gap) return new(time.GetUtcNow(), gap);
            if (profile is null) return new(time.GetUtcNow(), "uncalibrated");
            return new(time.GetUtcNow(), "captured", new(380, 250, new HudRect(0, 0, 380, 250), 96), _image);
        }
        public void Reset() { }
        public void Dispose() { }
    }

    public void Dispose() => _temp.Delete(recursive: true);
}
