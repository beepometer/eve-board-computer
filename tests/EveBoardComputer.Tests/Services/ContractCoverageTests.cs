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

    [Theory]
    [InlineData(2)]
    [InlineData(61)]
    public async Task PartialListingKeepsContentsFromPreviouslySeenPages(int pages)
    {
        using var data = new FakeSde();
        var (esi, handler) = TestEsiClientFactory.Create();
        const long region = 10000002;
        var now = DateTime.UtcNow;
        var contracts = Enumerable.Range(1, 3).Select(id => new PublicContract { ContractId = id, Type = "item_exchange",
            DateIssued = now.AddMinutes(-id), DateExpired = now.AddDays(1) }).ToArray();
        var items = new[] { new ContractItem { RecordId = 1, TypeId = 34, Quantity = 1, IsIncluded = true } };
        handler.QueueJsonResponse(contracts, expiresIn: TimeSpan.FromMinutes(-1))
            .QueueJsonResponse(items).QueueJsonResponse(items).QueueJsonResponse(items, pages: 21);
        var service = ContractSourcesTests.EsiService(esi, data.Folder, out var cache);
        await cache.PrefetchAsync(region, _ => true, default);

        handler.QueueJsonResponse(contracts[..1], pages: pages).Queue500();
        await cache.PrefetchAsync(region, _ => true, default);

        var partial = Assert.IsType<ContractRegion>(cache.Read(region));
        Assert.True(partial.Items.ContainsKey(2));
        Assert.Contains(3, partial.CappedContents);
        Assert.False(partial.Complete);
        Assert.False(partial.Capped);

        handler.QueueJsonResponse(contracts[..2]);
        await cache.PrefetchAsync(region, _ => true, default);

        var recovered = await service.ScanAsync(new([region], null, true), _ => true, default);
        Assert.True(recovered.Complete);
        Assert.Equal(2, recovered.Known);
        Assert.Empty(cache.Read(region)!.CappedContents);
        Assert.Equal(3, handler.Requests.Count(r => r.RequestUri!.AbsolutePath.StartsWith("/contracts/public/items/")));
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
