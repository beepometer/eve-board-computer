using EveBoardComputer.Computer;
using EveBoardComputer.Tests.Computer.Replay;

namespace EveBoardComputer.Tests.Computer;

/// <summary>Learned reliability of intel-channel reporters: confirmation by kills or other reporters, Beta shrinkage, decay, and the alert's confidence.</summary>
public sealed class ReporterReliabilityTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 29, 19, 0, 0, DateTimeKind.Utc);
    private const long Tama = ReplayEngine.Tama, Kedama = ReplayEngine.Kedama;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "evebc-reporters-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_folder, true); } catch (DirectoryNotFoundException) { } catch (IOException) { }
    }

    [Fact]
    public void ANewName_StartsAtTheMean_AndMovesOnlyWithEvidence()
    {
        var r = new ReporterReliability(null);
        Assert.Equal(ReporterReliability.StartMean, r.Report("Scout Alpha", Tama, T0));
        r.Kill(Tama, T0.AddMinutes(4), T0.AddMinutes(5));                       // a kill in Tama four minutes later
        Assert.Equal(0, r.Open);
        // One confirmation: well above the mean, far from certain
        var after = r.Reliability("scout alpha", T0.AddMinutes(5));            // names compare case-insensitively
        Assert.InRange(after, 0.7, 0.8);
    }

    [Fact]
    public void Unconfirmed_ReportsCountHalf_AndLowerTheReporter()
    {
        var r = new ReporterReliability(null);
        for (var i = 0; i < 8; i++)
            r.Report("Cry Wolf", Tama, T0.AddHours(i));
        r.Expire(T0.AddHours(9));
        Assert.Equal(0, r.Open);
        var row = Assert.Single(r.Rows(T0.AddHours(9)));
        Assert.Equal((8, 0.0, 4.0), (row.Reports, row.Confirmed, row.Missed));
        Assert.True(row.Reliability < 0.35, $"{row.Reliability}");
        // A kill after the window (and its feed lag) closed confirms nothing
        r.Kill(Tama, T0.AddHours(7).AddMinutes(20), T0.AddHours(9));
        Assert.Equal(0.0, r.Rows(T0.AddHours(9))[0].Confirmed);
    }

    [Fact]
    public void AnotherReporter_ConfirmsBoth_ARepeatDoesNot()
    {
        var r = new ReporterReliability(null);
        r.Report("Scout Alpha", Kedama, T0);
        r.Report("Scout Alpha", Kedama, T0.AddMinutes(1));                      // the same reporter again: nothing new
        r.Report("Scout Bravo", Kedama, T0.AddMinutes(3));
        Assert.Equal(0, r.Open);
        var rows = r.Rows(T0.AddMinutes(3)).ToDictionary(x => x.Reporter);
        Assert.Equal((1, 1.0), (rows["Scout Alpha"].Reports, rows["Scout Alpha"].Confirmed));
        Assert.Equal((1, 1.0), (rows["Scout Bravo"].Reports, rows["Scout Bravo"].Confirmed));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AKillJustBeforeTheReport_ConfirmsInEitherReceiptOrder(bool killFirst)
    {
        var r = new ReporterReliability(null);
        r.Kill(Kedama, T0.AddMinutes(-6), T0.AddMinutes(-4));
        if (killFirst) r.Kill(Tama, T0.AddMinutes(-3), T0.AddMinutes(-3));
        r.Report("Scout Alpha", Tama, T0);
        r.Report("Scout Bravo", Kedama, T0);
        if (!killFirst)
        {
            Assert.Equal(2, r.Open);
            r.Kill(Tama, T0.AddMinutes(-3), T0.AddMinutes(1));
        }
        Assert.Equal(1, r.Open);
        r.Report("Scout Alpha", Tama, T0.AddMinutes(2));
        r.Expire(T0.AddMinutes(30));
        Assert.Equal(0, r.Open);
        var rows = r.Rows(T0.AddMinutes(30)).ToDictionary(x => x.Reporter);
        Assert.Equal((1, 1.0, 0.0), (rows["Scout Alpha"].Reports, rows["Scout Alpha"].Confirmed, rows["Scout Alpha"].Missed));
        Assert.Equal((1, 0.0, 0.5), (rows["Scout Bravo"].Reports, rows["Scout Bravo"].Confirmed, rows["Scout Bravo"].Missed));
    }

    [Fact]
    public void OldEvidence_Fades_AndTheRecordIsKeptOnDisk()
    {
        var r = new ReporterReliability(_folder);
        for (var i = 0; i < 6; i++)
        {
            r.Report("Scout Alpha", Tama, T0.AddHours(i));
            r.Kill(Tama, T0.AddHours(i).AddMinutes(2), T0.AddHours(i).AddMinutes(3));
        }
        var now = T0.AddHours(6);
        Assert.Equal(6, r.Evidence("Scout Alpha", now), 1);
        Assert.Equal(6 * 0.25, r.Evidence("Scout Alpha", now.AddDays(2 * ReporterReliability.HalfLifeDays)), 1);   // two half-lives
        Assert.True(r.Reliability("Scout Alpha", now) > r.Reliability("Scout Alpha", now.AddDays(200)));

        var again = new ReporterReliability(_folder);                           // the next start
        Assert.Equal(r.Reliability("Scout Alpha", now), again.Reliability("Scout Alpha", now));
        Assert.True(File.Exists(Path.Combine(_folder, ReporterReliability.FileName)));
    }

    [Fact]
    public void TheIntelAlert_CarriesTheReportersConfidence()
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig { SystemReports = false, Watchers = false, Radius = 5 });
        replay.Pilot.MoveTo(Tama, 5);
        replay.Pilot.SetOnline(true);
        var reporters = replay.Get<ReporterReliability>();
        // A history of reports that never held
        for (var i = 0; i < 14; i++)
            reporters.Report("Cry Wolf", Kedama, T0.AddDays(-2).AddHours(i));
        reporters.Expire(T0.AddDays(-1));

        replay.Chat.HandleIntel("Tama Intel", "[ 2026.11.29 19:00:00 ] Cry Wolf > Tama +5 on the gate");
        replay.Chat.HandleIntel("Tama Intel", "[ 2026.11.29 19:00:00 ] New Scout > Kedama +2 red");

        var alerts = replay.Alerts.All;
        var wolf = alerts.Single(a => a.SystemId == Tama);
        Assert.Equal("intel.report", wolf.RuleId);
        Assert.True(wolf.Confidence < 0.3, $"{wolf.Confidence}");
        Assert.Equal(1, wolf.Priority);                                          // in your system, but this reporter is seldom right
        Assert.Contains("[reporter confirmed", wolf.Text);
        var scout = alerts.Single(a => a.SystemId == Kedama);
        Assert.Equal(reporters.Mean(T0), scout.Confidence!.Value, 2);           // unknown: the channel's mean, no note
        Assert.DoesNotContain("[reporter", scout.Text);
        Assert.Equal(2, reporters.Open);

        // A kill in Tama on the feed confirms Cry Wolf's report this time
        reporters.Kill(Tama, T0.AddMinutes(3), T0.AddMinutes(4));
        Assert.Equal(1, reporters.Open);
    }
}
