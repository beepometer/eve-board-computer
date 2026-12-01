using System.Text.Json;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Tools;

public sealed class OpportunityToolsTests
{
    [Fact]
    public async Task UnknownFitIsRejectedBeforeAnyRead()
    {
        var (esi, handler) = TestEsiClientFactory.Create();
        var response = await OpportunityTools.Opportunities(esi, null!, null!, kind: "campaigns", fit: "invalid");
        Assert.StartsWith("Invalid parameter", response);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task EmptyFilteredFreelanceResultsDiscloseBothCapsAndFailedDetails()
    {
        var (esi, handler) = TestEsiClientFactory.Create();
        for (var page = 0; page < 5; page++)
        {
            var jobs = Enumerable.Range(page * 9, 9).Select(i => new
            {
                id = $"demo-{i}", name = $"Demo job {i}", state = "Active", reward = new { remaining = 1000 - i }
            }).ToArray();
            handler.QueueJsonResponse(new { freelance_jobs = jobs, cursor = new { after = $"cursor-{page}" } });
        }
        for (var i = 0; i < 39; i++)
            handler.QueueJsonResponse(new { configuration = new { method = "KillNPC" } });
        handler.Queue404();

        var scan = await OpportunityService.FreelanceAsync(esi, "mining", null, default);
        Assert.Empty(scan.Rows);
        Assert.Equal(5, scan.PagesRead);
        Assert.False(scan.ListingsComplete);
        Assert.Equal(45, scan.Observed);
        Assert.Equal(45, scan.Candidates);
        Assert.Equal(39, scan.Checked);
        Assert.Equal(1, scan.Failed);
    }
}
