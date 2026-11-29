using EveBoardComputer.Computer;
using EveBoardComputer.Tests.Computer.Replay;

namespace EveBoardComputer.Tests.Computer;

public sealed class ReporterReliabilityTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 29, 19, 0, 0, DateTimeKind.Utc);
    private const long Tama = ReplayEngine.Tama;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "evebc-reporters-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_folder, true); } catch (DirectoryNotFoundException) { } catch (IOException) { }
    }

    [Fact]
    public void RepeatedRumorsStayUnverifiedUntilKillEvidenceArrives()
    {
        var r = new ReporterReliability(_folder);
        r.Report("Scout Alpha", Tama, T0, feedEnabled: true);
        r.Report("scout alpha", Tama, T0.AddMinutes(1), feedEnabled: true);
        r.Report("Scout Bravo", Tama, T0.AddMinutes(3), feedEnabled: true);
        Assert.Equal(2, r.Open);
        Assert.All(r.Rows(), row => Assert.Equal((1, 1, 0), (row.Reports, row.Repeats, row.KillMatches)));

        r.Kill(Tama, T0.AddMinutes(-12), T0.AddMinutes(4));
        Assert.Equal(2, r.Open);
        r.Kill(Tama, T0.AddMinutes(-1), T0.AddMinutes(5));
        r.Kill(Tama, T0.AddMinutes(5), T0.AddMinutes(6));
        Assert.Equal(0, r.Open);
        Assert.All(new ReporterReliability(_folder).Rows(), row => Assert.Equal(1, row.KillMatches));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARecentKillMatchesRegardlessOfReceiptOrder(bool killFirst)
    {
        var r = new ReporterReliability(null);
        r.Kill(ReplayEngine.Kedama, T0.AddMinutes(-6), T0.AddMinutes(-4));
        if (killFirst) r.Kill(Tama, T0.AddMinutes(-3), T0.AddMinutes(-2));
        r.Report("Scout Bravo", ReplayEngine.Kedama, T0, feedEnabled: true);
        r.Report("Scout", Tama, T0, feedEnabled: true);
        if (!killFirst) r.Kill(Tama, T0.AddMinutes(-3), T0.AddMinutes(1));
        r.Report("Scout", Tama, T0.AddMinutes(2), feedEnabled: true);

        Assert.Equal(1, r.Open);
        r.Expire(T0.AddMinutes(30), feedEnabled: true);
        Assert.Equal(0, r.Open);
        var rows = r.Rows().ToDictionary(row => row.Reporter);
        var matched = rows["Scout"];
        Assert.Equal((1, 1, 1), (matched.Reports, matched.Repeats, matched.KillMatches));
        var expired = rows["Scout Bravo"];
        Assert.Equal((0, 1), (expired.KillMatches, expired.Unverified));
    }

    [Fact]
    public void UnverifiedReportsWithAndWithoutCoverageHaveSeparateCounts()
    {
        var r = new ReporterReliability(null);
        r.Report("Scout", Tama, T0, feedEnabled: true);
        r.Expire(T0.AddMinutes(26), feedEnabled: true);
        r.Report("Scout", Tama, T0.AddHours(1), feedEnabled: false);
        r.Expire(T0.AddHours(2), feedEnabled: true);

        var row = Assert.Single(r.Rows());
        Assert.Equal((2, 0, 1, 1), (row.Reports, row.KillMatches, row.Unverified, row.NoCoverage));
    }

    [Fact]
    public void MissingCoverageDoesNotDowngradeAnOwnSystemReport()
    {
        using var replay = new ReplayEngine(T0, new ComputerConfig { Killfeed = false });
        replay.Pilot.MoveTo(Tama, 5);
        replay.Pilot.SetOnline(true);
        var reporters = replay.Get<ReporterReliability>();
        for (var i = 14; i > 0; i--)
        {
            var at = T0.AddHours(-i);
            reporters.Report("Scout", Tama, at, feedEnabled: false);
            reporters.Expire(at.AddMinutes(26), feedEnabled: false);
        }

        replay.Chat.HandleIntel("Tama Intel", "[ 2026.11.29 19:00:00 ] Scout > Tama +5 on the gate");
        var alert = Assert.Single(replay.Alerts.All);
        Assert.Equal(("intel.report", 2), (alert.RuleId, alert.Priority));
        Assert.Null(alert.Confidence);
        Assert.Equal(14, Assert.Single(reporters.Rows()).NoCoverage);
    }
}
