using System.Formats.Tar;
using System.Net;
using System.Text;
using System.Text.Json;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using EveBoardComputer.Tests.Computer.Replay;
using Microsoft.Extensions.DependencyInjection;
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
        return new(settings, new(new HttpClient(new MockHttpMessageHandler()), folder, TimeProvider.System), cache, TimeProvider.System);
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

    [Fact]
    public async Task DisabledEsiPrefetchIsVisibleInToolAndTradingBoardResults()
    {
        using var data = new FakeSde();
        var (esi, handler) = TestEsiClientFactory.Create();
        using var replay = new ReplayEngine(ScrapeEnd.UtcDateTime, new ComputerConfig { ContractSource = ContractSource.Esi, Enabled = false }, esi);
        var service = replay.Get<ContractService>();
        var me = replay.Get<CharacterDataService>();
        using var result = JsonDocument.Parse(await ContractTools.ContractDeals(service, data.Service, replay.Get<UniverseService>(),
            me, replay.Get<FuzzworkClient>(), hubs: "jita"));
        var json = result.RootElement;
        Assert.Equal("ESI", json.GetProperty("source").GetString());
        var coverage = json.GetProperty("listing_coverage");
        Assert.False(coverage.GetProperty("complete").GetBoolean());
        const string note = "Board paused";
        Assert.Equal(note, coverage.GetProperty("note").GetString());
        var board = await ContractFinder.OpportunitiesAsync(service, await data.Service.GetAsync(), me, replay.Get<MarketService>(),
            TradeHubs.Resolve("jita"), 10000002, "", null, null, null, null, null, default);
        Assert.Equal(note, board.Note);
        Assert.Contains(note, board.Coverage);
        Assert.Empty(board.Rows);
        Assert.Empty(replay.Get<EsiContractCache>().RequestedAreas());
        Assert.Empty(handler.Requests);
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

    private static readonly DateTimeOffset ScrapeEnd = new(2025, 1, 1, 10, 0, 44, TimeSpan.Zero);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EveRefRefreshesFromScrapeEndAcrossReaders(bool sourceTimestamp)
    {
        using var data = new FakeSde();
        var at = ScrapeEnd;
        var time = new FakeTimeProvider(at.AddMinutes(29));
        var bytes = Archive(at);
        var handler = new MockHttpMessageHandler();
        void Queue(HttpMethod method, DateTimeOffset scrapeEnd, byte[] archive)
            => handler.QueueResponse(Response(method, archive, sourceTimestamp ? scrapeEnd : null, time.GetUtcNow()));
        Queue(HttpMethod.Get, at, bytes);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.BeforeResponse = (_, ct) => release.Task.WaitAsync(ct);
        using var http = new HttpClient(handler);
        using var settings = new SettingsStore(null);
        var (esi, esiHttp) = TestEsiClientFactory.Create();
        var cache = new EsiContractCache(esi, data.Folder, NullLogger.Instance, TimeSpan.Zero);
        ContractService Reader() => new(settings, new(http, data.Folder, time), cache, time);
        var reader = Reader();
        var area = new ContractArea([10000002], null, true);
        var cold = reader.ScanAsync(area, _ => true, default);
        var concurrent = Reader().ScanAsync(area, _ => true, default);
        release.SetResult();
        var first = await cold;
        Assert.Equal(at, (await concurrent).SnapshotAt);
        Assert.Equal(29, first.SnapshotAgeMinutes);
        Assert.True(first.ListingsComplete);
        Assert.False(first.Complete); // The auction has no contents in the archive.
        Assert.Equal((3, 2), (first.Listed, first.Known));
        var (contract, items) = Assert.Single(first.Contracts, c => c.Contract.ContractId == 1);
        Assert.Equal("Title, with \"quotes\"", contract.Title);
        Assert.Equal(2, items.Count);
        Assert.Equal(12345678901, items[0].RecordId);
        Assert.False(items[1].IsIncluded);
        Assert.True(items[1].IsBlueprintCopy);
        Assert.Equal(10, items[1].Runs);

        Task<ContractService.Scan> Scan() => Reader().ScanAsync(area, c => c.Type == "item_exchange", default);
        time.Advance(TimeSpan.FromMinutes(4) - TimeSpan.FromSeconds(1));
        var latest = await Scan();
        Assert.True(latest.ListingsComplete);
        Assert.True(latest.Complete);
        Assert.Equal(32, latest.SnapshotAgeMinutes);
        Assert.True(latest.FreshUntil > time.GetUtcNow());
        Assert.Single(handler.Requests);

        time.Advance(TimeSpan.FromSeconds(1));
        Queue(HttpMethod.Head, at, bytes); // Upload delayed. The CDN fill time has changed.
        Assert.Equal(at, (await Scan()).SnapshotAt);
        Assert.Equal(at, (await Scan()).SnapshotAt);
        time.Advance(TimeSpan.FromMinutes(4));
        Queue(HttpMethod.Head, at, bytes);
        var delayed = await Scan();
        Assert.False(delayed.ListingsComplete);
        Assert.False(delayed.Complete);
        Assert.Equal((2, 2), (delayed.Known, delayed.Listed));
        Assert.True(delayed.FreshUntil <= time.GetUtcNow());
        Assert.Equal(37, delayed.SnapshotAgeMinutes);
        Assert.False((await reader.ScanAsync(new([10000043], null, true), _ => true, default)).ListingsComplete);

        var next = at.AddMinutes(30);
        var updated = Archive(next, "Sale of a fitted ship at Jita IV - Moon 4 - Caldari Navy Assembly Plant");
        time.Advance(TimeSpan.FromMinutes(2));
        Queue(HttpMethod.Head, next, updated);
        Queue(HttpMethod.Get, next, updated);
        var refreshed = await Scan();
        Assert.Equal(next, refreshed.SnapshotAt);
        Assert.Equal(9, refreshed.SnapshotAgeMinutes);
        Assert.True(refreshed.Complete);
        Assert.Equal(new[] { HttpMethod.Get, HttpMethod.Head, HttpMethod.Head, HttpMethod.Head, HttpMethod.Get }, handler.Requests.Select(r => r.Method));
        Assert.All(handler.Requests, r =>
        {
            Assert.Equal("data.everef.net", r.RequestUri!.Host);
            Assert.Empty(r.Headers.IfNoneMatch);
            Assert.Null(r.Headers.IfModifiedSince);
        });

        settings.Apply(ComputerTools.Patch(contractSource: "esi"), SettingsScope.Claude, true);
        Assert.False((await reader.ScanAsync(area, _ => true, default)).ListingsComplete);
        Assert.Empty(esiHttp.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallerCancelledDownloadCanRetryImmediately(bool hasArchive)
    {
        using var data = new FakeSde();
        var time = new FakeTimeProvider(ScrapeEnd);
        using var caller = new CancellationTokenSource();
        var handler = new MockHttpMessageHandler();
        using var http = new HttpClient(handler);
        var source = new EveRefContracts(http, data.Folder, time);
        var archive = Archive(ScrapeEnd);
        if (hasArchive)
        {
            handler.QueueResponse(Response(HttpMethod.Get, archive, ScrapeEnd, time.GetUtcNow()));
            await source.GetAsync(default);
            time.Advance(TimeSpan.FromMinutes(33));
        }
        handler.QueueResponse(HttpStatusCode.OK);
        handler.BeforeResponse = (_, ct) =>
        {
            caller.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.GetAsync(caller.Token));
        handler.BeforeResponse = null;
        var method = hasArchive ? HttpMethod.Head : HttpMethod.Get;
        handler.QueueResponse(Response(method, archive, ScrapeEnd, time.GetUtcNow()));
        var other = new EveRefContracts(http, data.Folder, time);
        Assert.Equal(ScrapeEnd, (await other.GetAsync(default)).At);
        Assert.Equal(method, handler.LastRequest.Method);
        Assert.Equal(hasArchive ? 3 : 2, handler.Requests.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TimeoutOrTransportFailureRetriesAfterTwoMinutes(bool timeout)
    {
        using var data = new FakeSde();
        var time = new FakeTimeProvider(ScrapeEnd);
        var handler = new MockHttpMessageHandler().QueueResponse(HttpStatusCode.OK);
        handler.BeforeResponse = (_, _) => Task.FromException(timeout
            ? new TaskCanceledException("Simulated HTTP timeout", new TimeoutException())
            : new HttpRequestException("Simulated transport failure"));
        using var http = new HttpClient(handler);
        var source = new EveRefContracts(http, data.Folder, time);
        if (timeout) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.GetAsync(default));
        else await Assert.ThrowsAsync<HttpRequestException>(() => source.GetAsync(default));
        var other = new EveRefContracts(http, data.Folder, time);
        var wait = await Assert.ThrowsAsync<UpstreamUnavailableException>(() => other.GetAsync(default));
        Assert.Equal(TimeSpan.FromMinutes(2), wait.RetryAfter);
        time.Advance(TimeSpan.FromMinutes(2));
        handler.BeforeResponse = null;
        handler.QueueResponse(Response(HttpMethod.Get, Archive(ScrapeEnd), ScrapeEnd, time.GetUtcNow()));
        Assert.Equal(ScrapeEnd, (await other.GetAsync(default)).At);
    }

    [Theory]
    [InlineData(false, 30)]
    [InlineData(true, 45)]
    public async Task ServerBackoffIsSharedAcrossReaders(bool rateLimited, int minutes)
    {
        using var data = new FakeSde();
        var time = new FakeTimeProvider(ScrapeEnd);
        var handler = new MockHttpMessageHandler();
        if (rateLimited) handler.Queue429(TimeSpan.FromMinutes(minutes));
        else handler.Queue500();
        using var http = new HttpClient(handler);
        Task<EveRefContracts.Snapshot> Fetch() => new EveRefContracts(http, data.Folder, time).GetAsync(default);
        await Assert.ThrowsAsync<HttpRequestException>(Fetch);
        var wait = await Assert.ThrowsAsync<UpstreamUnavailableException>(Fetch);
        Assert.Equal(TimeSpan.FromMinutes(minutes), wait.RetryAfter);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstWatchReportsSnapshotFreshness(bool expired)
    {
        using var data = new FakeSde();
        var (esi, esiHttp) = TestEsiClientFactory.Create();
        esiHttp.QueueJsonResponse(new { solar_system_id = ReplayEngine.Jita });
        var start = ScrapeEnd.AddMinutes(expired ? 32 : 28);
        var archive = Archive(ScrapeEnd);
        var handler = new MockHttpMessageHandler().QueueResponse(Response(HttpMethod.Get, archive, ScrapeEnd, start));
        if (expired) handler.QueueResponse(Response(HttpMethod.Head, archive, ScrapeEnd, start.AddMinutes(4)));
        using var http = new HttpClient(handler);
        var prices = new MockHttpMessageHandler().QueueJsonResponse(new { });
        using var replay = new ReplayEngine(start.UtcDateTime,
            new ComputerConfig { ContractWatch = "Rifter", ContractMaxPrice = 20 }, esi, b =>
            {
                b.Services.AddSingleton(sp => new EveRefContracts(http, data.Folder, sp.GetRequiredService<TimeProvider>()));
                b.Services.AddSingleton(new UniverseService(esi, data.Tables, data.Service));
                b.Services.AddHttpClient(ThirdPartyHttp.Name).ConfigurePrimaryHttpMessageHandler(() => prices);
            });
        replay.Pilot.SetSde(await data.Service.GetAsync());
        var pilot = new StoredCharacter(77, "Pilot", "refresh", SsoOptions.DefaultReadScopes.ToList(), ScrapeEnd);
        replay.Get<TokenStore>().Upsert(pilot);
        replay.Get<EveSsoService>().SeedAccessToken(77, "pilot", TimeSpan.FromHours(1));
        await replay.Get<EveRefContracts>().GetAsync(default);
        var watch = replay.Get<ContractWatchFeature>();
        var raised = new TaskCompletionSource<Alert>(TaskCreationOptions.RunContinuationsAsynchronously);
        replay.Get<AlertBus>().Raised += alert => raised.TrySetResult(alert);
        using var stop = new CancellationTokenSource();
        var worker = watch.RunAsync(stop.Token);
        try
        {
            replay.Time.Advance(TimeSpan.FromMinutes(4));
            var alert = await raised.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var matches = Assert.Single(watch.Matches());
            Assert.Equal(expired ? "partial" : "ready", matches.State);
            Assert.Equal(expired ? null : replay.Time.GetUtcNow().UtcDateTime, matches.LastSuccess);
            Assert.Equal(3, Assert.Single(matches.Items).ContractId);
            Assert.Single(replay.Get<AlertBus>().Recent(10));
            Assert.Equal(expired ? "contract.find" : "contract.first", alert.RuleId);
            if (!expired) Assert.Equal(1, alert.Payload!.Value.GetProperty("count").GetInt32());
            Assert.Equal(expired ? 2 : 1, handler.Requests.Count);
        }
        finally
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker);
        }
    }

    private static HttpResponseMessage Response(HttpMethod method, byte[] archive, DateTimeOffset? modified, DateTimeOffset fillTime)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(method == HttpMethod.Head ? [] : archive)
        };
        response.Content.Headers.ContentLength = archive.Length;
        response.Content.Headers.LastModified = fillTime;
        response.Headers.CacheControl = new() { MaxAge = TimeSpan.FromSeconds(120) };
        if (modified is { } at)
            response.Headers.Add("x-bz-info-src_last_modified_millis", at.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
        return response;
    }

    private static byte[] Archive(DateTimeOffset at, string title = "")
    {
        using var bytes = new MemoryStream();
        using (var zip = new BZip2OutputStream(bytes) { IsStreamOwner = false })
        using (var tar = new TarWriter(zip, TarEntryFormat.Ustar, leaveOpen: true))
        {
            void Entry(string name, string text)
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
                tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, name) { DataStream = stream, ModificationTime = at });
            }
            Entry("contract_items.csv", "is_included,quantity,record_id,type_id,contract_id,material_efficiency,is_blueprint_copy,runs\n"
                + "true,5,12345678901,34,1,,,\nfalse,1,22,35,1,4,true,10\ntrue,1,23,587,3,,,\n");
            Entry("meta.json", $$"""{"datasource":"tranquility","scrape_end":"{{at:O}}"}""");
            Entry("contracts.csv", "contract_id,type,start_location_id,issuer_id,price,reward,buyout,title,volume,date_issued,date_expired,region_id\n"
                + $"1,item_exchange,60003760,1,10,0,,\"Title, with \"\"quotes\"\"\",0,{at:O},{at.AddDays(1):O},10000002\n"
                + $"2,auction,60003760,1,20,0,50,,0,{at:O},{at.AddDays(1):O},10000002\n"
                + $"3,item_exchange,60003760,1,9,0,,{title},0,{at:O},{at.AddDays(1):O},10000002\n");
        }
        return bytes.ToArray();
    }
}
