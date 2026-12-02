using EveBoardComputer.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Services;

public sealed class ContractCoverageTests
{
    [Fact]
    public async Task ScanReturnsFetchedContentsWhenCacheWriteIsDenied()
    {
        using var data = new FakeSde();
        var cacheTemp = Path.Combine(data.Folder, "esi-10000002.json.gz.tmp");
        Directory.CreateDirectory(cacheTemp);
        Assert.Throws<UnauthorizedAccessException>(() => File.Create(cacheTemp));
        var (esi, handler) = TestEsiClientFactory.Create();
        handler.QueueJsonResponse(new[]
        {
            new PublicContract { ContractId = 1, Type = "item_exchange", DateExpired = DateTime.UtcNow.AddDays(1) }
        }).QueueJsonResponse(new[] { new ContractItem { RecordId = 1, TypeId = 34, Quantity = 2, IsIncluded = true } });
        var service = ContractSourcesTests.EsiService(esi, data.Folder, out var cache);

        await cache.PrefetchAsync(10000002, _ => true, default);
        var scan = await service.ScanAsync(new([10000002], null, true), _ => true, default);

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
        var service = ContractSourcesTests.EsiService(esi, data.Folder, out var cache);

        await cache.PrefetchAsync(10000002, _ => true, default);
        var scan = await service.ScanAsync(new([10000002], null, true), _ => true, default);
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
        var service = ContractSourcesTests.EsiService(esi, data.Folder, out var cache);

        await cache.PrefetchAsync(10000002, _ => true, default);
        var scan = await service.ScanAsync(new([10000002], null, true), _ => true, default);
        Assert.False(scan.ListingsComplete);
        Assert.Equal(1, scan.CappedRegions);
        Assert.Equal(1, scan.Listed);
        Assert.Equal(1, scan.Known);
        Assert.Equal(0, scan.RetryableContents);
        Assert.Single(scan.Contracts);
        Assert.DoesNotContain(handler.Requests, r => r.RequestUri!.Query == "?page=61");
    }
}
