using EveBoardComputer.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Services;

public sealed class ContractCoverageTests
{
    [Fact]
    public async Task ScanReturnsFetchedContentsWhenCacheWriteIsDenied()
    {
        using var data = new FakeSde();
        var cacheTemp = Path.Combine(data.Folder, $"contract-items.json.gz.{Environment.ProcessId}.tmp");
        Directory.CreateDirectory(cacheTemp);
        Assert.Throws<UnauthorizedAccessException>(() => File.Create(cacheTemp));
        var (esi, handler) = TestEsiClientFactory.Create();
        handler.QueueJsonResponse(new[]
        {
            new PublicContract { ContractId = 1, Type = "item_exchange", DateExpired = DateTime.UtcNow.AddDays(1) }
        }).QueueJsonResponse(new[] { new ContractItem { RecordId = 1, TypeId = 34, Quantity = 2, IsIncluded = true } });
        var service = new ContractService(esi, NullLogger<ContractService>.Instance, data.Folder);

        var scan = await service.ScanAsync([10000002], _ => true, TimeSpan.FromMinutes(1), default);

        Assert.Equal(1, scan.Known);
        Assert.Equal(2, Assert.Single(Assert.Single(scan.Contracts).Items).Quantity);
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.NoContent, 1, 0)]
    [InlineData(System.Net.HttpStatusCode.InternalServerError, 0, 1)]
    public async Task OnlyUnfinishedContentReadsAreRetryable(System.Net.HttpStatusCode status, int known, int retryable)
    {
        using var data = new FakeSde();
        var (esi, handler) = TestEsiClientFactory.Create();
        handler.QueueJsonResponse(new[]
        {
            new PublicContract { ContractId = 1, Type = "item_exchange", DateExpired = DateTime.UtcNow.AddDays(1) }
        }).QueueResponse(status);
        var service = new ContractService(esi, NullLogger<ContractService>.Instance, data.Folder);

        var scan = await service.ScanAsync([10000002], _ => true, TimeSpan.FromMinutes(1), default);
        Assert.True(scan.ListingsComplete);
        Assert.Equal(known, scan.Known);
        Assert.Equal(retryable, scan.RetryableContents);
    }

    [Fact]
    public async Task CappedListingsCanHaveCompleteContentsWithNothingToRetry()
    {
        using var data = new FakeSde();
        var (esi, handler) = TestEsiClientFactory.Create();
        var contract = new PublicContract { ContractId = 1, Type = "item_exchange", DateExpired = DateTime.UtcNow.AddDays(1) };
        handler.QueueJsonResponse(new[] { contract }, pages: 61);
        for (var i = 1; i < 60; i++) handler.QueueJsonResponse(Array.Empty<PublicContract>(), pages: 61);
        handler.QueueJsonResponse(new[] { new ContractItem { RecordId = 1, TypeId = 34, Quantity = 1, IsIncluded = true } });
        var service = new ContractService(esi, NullLogger<ContractService>.Instance, data.Folder);

        var scan = await service.ScanAsync([10000002], _ => true, TimeSpan.FromMinutes(1), default);
        Assert.False(scan.ListingsComplete);
        Assert.Equal(1, scan.CappedRegions);
        Assert.Equal(1, scan.Listed);
        Assert.Equal(1, scan.Known);
        Assert.Equal(0, scan.RetryableContents);
        Assert.Single(scan.Contracts);
        Assert.DoesNotContain(handler.Requests, r => r.RequestUri!.Query == "?page=61");
    }
}
