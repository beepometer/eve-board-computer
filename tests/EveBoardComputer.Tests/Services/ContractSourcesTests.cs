using System.Formats.Tar;
using System.Net;
using System.Text;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using ICSharpCode.SharpZipLib.BZip2;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EveBoardComputer.Tests.Services;

public sealed class ContractSourcesTests
{
    internal static ContractService EsiService(EsiClient esi, string folder, out EsiContractCache cache)
    {
        var settings = new SettingsStore(null);
        settings.Update(c => c.ContractSource = ContractSource.Esi);
        cache = new(esi, folder, NullLogger.Instance, TimeSpan.Zero);
        return new(settings, new(new HttpClient(new MockHttpMessageHandler()), folder, TimeProvider.System), cache);
    }

    [Fact]
    public async Task EsiReadsPublishedCoverageWithoutFetchingOnCalls()
    {
        using var data = new FakeSde();
        var (esi, handler) = TestEsiClientFactory.Create();
        var reader = EsiService(esi, data.Folder, out _);
        var writer = new EsiContractCache(esi, data.Folder, NullLogger.Instance, TimeSpan.Zero);
        var area = new ContractArea([10000002], [30000142], false);
        var cold = await reader.ScanAsync(area, _ => true, default);
        Assert.False(cold.Complete);
        Assert.Empty(handler.Requests);
        Assert.Equal(area.Systems, Assert.Single(writer.RequestedAreas()).Systems);

        var listings = Enumerable.Range(1, 25).Select(id => new PublicContract { ContractId = id, Type = "item_exchange",
            DateIssued = DateTime.UtcNow.AddDays(-id), DateExpired = DateTime.UtcNow.AddDays(1) }).ToArray();
        handler.QueueJsonResponse(listings);
        for (int i = 0; i < 25; i++) handler.QueueJsonResponse(new[] { new ContractItem { TypeId = 34, Quantity = 1, IsIncluded = true } });
        await writer.PrefetchAsync(10000002, _ => true, default);
        var partial = await reader.ScanAsync(area, _ => true, default);
        Assert.Equal((24, 25, 1), (partial.Known, partial.Listed, partial.RetryableContents));
        Assert.False(partial.Complete);
        Assert.Equal(25, handler.Requests.Count);

        await writer.PrefetchAsync(10000002, _ => true, default);
        var warm = await reader.ScanAsync(area, _ => true, default);
        Assert.True(warm.Complete);
        Assert.Equal(25, warm.Contracts.Count);
        Assert.Equal(26, handler.Requests.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisablingPrefetchCancelsTheActiveEsiRead(bool switchSource)
    {
        using var data = new FakeSde();
        using var settings = new SettingsStore(null);
        settings.Update(c => c.ContractSource = ContractSource.Esi);
        var (esi, handler) = TestEsiClientFactory.Create();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.QueueJsonResponse(Array.Empty<PublicContract>());
        handler.BeforeResponse = async (_, ct) =>
        {
            started.SetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { cancelled.TrySetResult(); }
        };
        var feature = new ContractPrefetchFeature(settings, data.Service, new(esi, data.Folder, NullLogger.Instance, TimeSpan.Zero));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var worker = feature.RunAsync(stop.Token);
        try
        {
            await started.Task.WaitAsync(stop.Token);
            settings.Update(c => { if (switchSource) c.ContractSource = ContractSource.EveRef; else c.Enabled = false; });
            await cancelled.Task.WaitAsync(stop.Token);
            Assert.Single(handler.Requests);
        }
        finally
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker);
        }
    }

    [Fact]
    public async Task EveRefJoinsItemsAndRevalidatesOnceAcrossReaders()
    {
        using var data = new FakeSde();
        var now = DateTimeOffset.UtcNow;
        var time = new FakeTimeProvider(now);
        var at = now.AddMinutes(-7);
        var handler = new SnapshotHandler(at);
        using var http = new HttpClient(handler);
        using var settings = new SettingsStore(null);
        var (esi, esiHttp) = TestEsiClientFactory.Create();
        var cache = new EsiContractCache(esi, data.Folder, NullLogger.Instance, TimeSpan.Zero);
        ContractService Reader() => new(settings, new(http, data.Folder, time), cache);
        var reader = Reader();
        var area = new ContractArea([10000002], null, true);
        var cold = reader.ScanAsync(area, _ => true, default);
        var concurrent = Reader().ScanAsync(area, _ => true, default);
        handler.Release.SetResult();
        var first = await cold;
        Assert.Equal(at, (await concurrent).SnapshotAt);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(7, first.SnapshotAgeMinutes);
        Assert.Equal(2, first.Listed); // Missing contents are unknown.
        Assert.Equal(1, first.Known);
        var (contract, items) = Assert.Single(first.Contracts);
        Assert.Equal("Title, with \"quotes\"", contract.Title);
        Assert.Equal(2, items.Count);
        Assert.Equal(12345678901, items[0].RecordId);
        Assert.False(items[1].IsIncluded);
        Assert.True(items[1].IsBlueprintCopy);
        Assert.Equal(10, items[1].Runs);
        Assert.Empty(esiHttp.Requests);
        time.Advance(TimeSpan.FromMinutes(35)); // max-age extends beyond the publish interval.
        await Reader().ScanAsync(area, _ => true, default);
        Assert.Equal(1, handler.Calls);
        time.Advance(TimeSpan.FromMinutes(26));
        var validated = await Reader().ScanAsync(area, _ => true, default);
        Assert.Equal(at, validated.SnapshotAt);
        Assert.Equal(2, handler.Calls);
        time.Advance(TimeSpan.FromMinutes(35));
        await Reader().ScanAsync(area, _ => true, default);
        Assert.Equal(2, handler.Calls);

        settings.Apply(ComputerTools.Patch(contractSource: "esi"), SettingsScope.Claude, true);
        Assert.False((await reader.ScanAsync(area, _ => true, default)).ListingsComplete);
        Assert.Empty(esiHttp.Requests);
    }

    private sealed class SnapshotHandler(DateTimeOffset at) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Release.Task.WaitAsync(cancellationToken);
            Assert.Equal("data.everef.net", request.RequestUri!.Host);
            if (++Calls == 2)
            {
                Assert.Equal("\"snapshot\"", Assert.Single(request.Headers.IfNoneMatch).Tag);
                Assert.NotNull(request.Headers.IfModifiedSince);
                return new HttpResponseMessage(HttpStatusCode.NotModified);
            }
            Assert.Equal(1, Calls);
            using var bytes = new MemoryStream();
            using (var zip = new BZip2OutputStream(bytes) { IsStreamOwner = false })
            using (var tar = new TarWriter(zip, TarEntryFormat.Ustar, leaveOpen: true))
            {
                void Entry(string name, string text)
                {
                    using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
                    tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, name) { DataStream = stream });
                }
                Entry("contract_items.csv", "is_included,quantity,record_id,type_id,contract_id,material_efficiency,is_blueprint_copy,runs\n"
                    + "true,5,12345678901,34,1,,,\nfalse,1,22,35,1,4,true,10\n");
                Entry("meta.json", $$"""{"datasource":"tranquility","scrape_end":"{{at:O}}"}""");
                Entry("contracts.csv", "contract_id,type,start_location_id,issuer_id,price,reward,buyout,title,volume,date_issued,date_expired,region_id\n"
                    + $"1,item_exchange,60003760,1,10,0,,\"Title, with \"\"quotes\"\"\",0,{at:O},{at.AddDays(1):O},10000002\n"
                    + $"2,auction,60003760,1,20,0,50,,0,{at:O},{at.AddDays(1):O},10000002\n");
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes.ToArray()) };
            response.Headers.ETag = new("\"snapshot\"");
            response.Headers.CacheControl = new() { MaxAge = TimeSpan.FromHours(1) };
            response.Content.Headers.LastModified = at;
            return response;
        }
    }
}
