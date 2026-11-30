using EveBoardComputer.Computer;
using EveBoardComputer.WebUi;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Computer;

public sealed class ShareReportTests
{
    private static readonly DateTime Now = new(2026, 11, 29, 20, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void FightSummaryOnlyIncludesSelectedIdentityFieldsAndStructuredEvidence()
    {
        var review = WebUiDemo.Detail<FightReview>("fight", Now);
        var summary = ShareReport.Fight(review with { Attackers = "Free-form attackers", Change = "Private notes" });
        var redacted = summary.Text();
        Assert.StartsWith("Fight · 2026-11-29 19:42 UTC\nJumped out", redacted);
        Assert.Contains("Logged damage: 1,840 in / 1,260 out", redacted);
        Assert.Contains("Tackle attempt", redacted);
        Assert.DoesNotContain("Killfeed gap", redacted);
        Assert.Equal(1, redacted.Split("UTC").Length - 1);
        foreach (var text in new[] { review.Pilot!, review.Ship!, review.System!, review.Id, "Free-form attackers", "Private notes", "Win chance" })
            Assert.DoesNotContain(text, redacted);

        Assert.Contains("Pilot: Demo Pilot", summary.Text(pilot: true));
        Assert.DoesNotContain("Confessor", summary.Text(pilot: true));
        Assert.Contains("Ship: Confessor", summary.Text(ship: true));
        Assert.DoesNotContain("Amamake", summary.Text(ship: true));
        Assert.Contains("Location: Amamake", summary.Text(location: true));
        Assert.DoesNotContain("Demo Pilot", summary.Text(location: true));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void CopyPromptIncludesOnlySelectedContextAndTheScopedObject(bool pilot, bool ship, bool location)
    {
        var fight = WebUiDemo.Detail<FightReview>("fight", Now);
        var scan = WebUiDemo.ScanDetails(Now).Single(s => s.Kind == "D-scan");
        using var engine = new Replay.ReplayEngine(Now, new());
        var fields = (pilot ? FightShareFields.Pilot : 0) | (ship ? FightShareFields.Ship : 0)
            | (location ? FightShareFields.Location : 0);
        var id = engine.Trust.CreateFightShare(fight, fields);
        Assert.Equal(id, engine.Trust.CreateFightShare(fight, fields));
        var shared = engine.Trust.SharedFight(id)!;
        var fightPrompt = AssistantQuestions.Fight(id).Text(ShareReport.Fight(fight), fields);
        var scanPrompt = AssistantQuestions.Scan(scan).Text(scan.Share(), pilot, ship, location);
        Assert.Contains($"action=fight_share, id={id:D}", fightPrompt);
        Assert.DoesNotContain(fight.Id, fightPrompt);
        Assert.DoesNotContain(fight.Id, shared.Evidence);
        Assert.EndsWith(shared.Evidence, fightPrompt);
        Assert.Contains(scan.CaptureId.ToString(), scanPrompt);
        Assert.Contains(scan.Previous!.Id.ToString(), scanPrompt);

        foreach (var prompt in new[] { fightPrompt, scanPrompt, shared.Evidence })
        {
            Assert.Equal(pilot, prompt.Contains("Demo Pilot", StringComparison.Ordinal));
            Assert.Equal(ship, prompt.Contains("Confessor", StringComparison.Ordinal));
            Assert.Equal(location, prompt.Contains("Amamake", StringComparison.Ordinal));
        }
        Assert.Equal(9, AssistantQuestions.Prompts.Count);
    }

    [Fact]
    public void EveTimeFormatsLocalAndStoredTimestampsInUtc()
    {
        var instant = new DateTime(2026, 11, 29, 23, 58, 49, DateTimeKind.Utc);
        var now = instant.AddMinutes(4);
        Assert.Equal("23:58", EveTime.Clock(instant.ToLocalTime()));
        Assert.Equal("23:58", EveTime.Clock(DateTime.SpecifyKind(instant, DateTimeKind.Unspecified)));
        Assert.Equal("4 min ago", EveTime.Age(instant.ToLocalTime(), now));
        Assert.Equal("1 d ago", EveTime.Age(instant, instant.AddDays(1)));
    }

    [Theory]
    [InlineData("Local", "pilots copied")]
    [InlineData("D-scan", "contacts copied")]
    [InlineData("Probe", "signatures")]
    public void ScanSummaryUsesCountsAndOmitsRawFindings(string kind, string counts)
    {
        var scan = WebUiDemo.ScanDetails(Now).Single(s => s.Kind == kind);
        var share = (scan with { Findings = ["Raw chat", "Confessor", "Demo Pilot", "Amamake"] }).Share();
        Assert.StartsWith($"{kind} · 2026-11-29 ", share.Text());
        Assert.Contains(counts, share.Text());
        foreach (var text in new[] { "Raw chat", "Confessor", "Demo Pilot", "Amamake" }) Assert.DoesNotContain(text, share.Text());
        Assert.Contains("Location: Amamake", share.Text(location: true));
    }
}
