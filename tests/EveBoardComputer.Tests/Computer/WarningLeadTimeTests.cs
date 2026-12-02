using EveBoardComputer.Computer;

namespace EveBoardComputer.Tests.Computer;

public sealed class WarningLeadTimeTests
{
    [Fact]
    public void SummaryKeepsValidMatchesOnBothSidesOfADamagedRow()
    {
        var folder = Directory.CreateTempSubdirectory("evebc-lead-time-");
        try
        {
            var leadTime = new WarningLeadTime(folder.FullName);
            File.WriteAllLines(leadTime.Path, ["""{"BeforeJump":true}""", """{"BeforeJump":""", """{"BeforeJump":false}"""]);
            Assert.Equal(new WarningLeadTime.Summary(1, 2), leadTime.ReadSummary());
        }
        finally { folder.Delete(recursive: true); }
    }
}
