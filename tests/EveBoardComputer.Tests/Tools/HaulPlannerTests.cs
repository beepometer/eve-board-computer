using System.Collections.Concurrent;
using System.Text.Json;
using System.Web;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Tools;

public sealed class HaulPlannerTests
{
    private const long Aeolis = 36912;
    private const long ShieldReport = 97545;
    private const long Saro = 98137;
    private const long Hardener = 17497;
    private const long Membrane = 18845;

    [Fact]
    public async Task DepthAndSpreadRankingFindsThinDealInDefaultSample()
    {
        // The old full-volume estimate put each copy of the low-margin report ahead of the booster.
        using var replay = new ReplayMarket([Aeolis], 31, ShieldReport);
        using var result = await PlanAsync(replay);
        var root = result.RootElement;

        Assert.Equal(32, root.GetProperty("items_scanned").GetInt32());
        Assert.Equal(30, root.GetProperty("books_checked").GetInt32());
        Assert.Equal(5.85, root.GetProperty("sales_tax_pct").GetDouble());
        var deal = Assert.Single(root.GetProperty("deals").EnumerateArray());
        Assert.Equal(Aeolis, deal.GetProperty("haul_route").GetProperty("TypeId").GetInt64());
        Assert.Equal(4, deal.GetProperty("units").GetInt64());
        Assert.Equal(29_731_000, deal.GetProperty("cost").GetDouble());
        Assert.Equal(2_694_260, deal.GetProperty("profit").GetDouble());
        Assert.True(deal.TryGetProperty("quote_id", out _));
        Assert.False(root.TryGetProperty("no_deal_reason", out _));
        Assert.Equal(60, replay.OrderRequests.Count);
    }

    [Fact]
    public async Task ChecksMorePairsWhenPromisingAggregateAsksAreGone()
    {
        using var replay = new ReplayMarket([Hardener, Membrane, Aeolis]);
        using var result = await PlanAsync(replay, top: 1);
        var root = result.RootElement;

        Assert.Equal(3, root.GetProperty("books_checked").GetInt32());
        Assert.Equal(3, root.GetProperty("books_verified").GetInt32());
        Assert.False(root.TryGetProperty("items_with_incomplete_books", out _));
        Assert.Equal(Aeolis, root.GetProperty("deals")[0].GetProperty("haul_route").GetProperty("TypeId").GetInt64());
        Assert.Equal(new long[] { Hardener, Membrane, Aeolis }, replay.OrderRequests.Distinct());
    }

    [Theory]
    [InlineData(20_000_000, 5000)]
    [InlineData(500_000_000, 2.999)]
    public async Task FillsOnlyWholeUnitsThatFitBudgetAndCargo(double budget, double cargo)
    {
        using var replay = new ReplayMarket([Aeolis]);
        using var result = await PlanAsync(replay, budget, cargo);
        var deal = Assert.Single(result.RootElement.GetProperty("deals").EnumerateArray());
        Assert.Equal(2, deal.GetProperty("units").GetInt64());
        Assert.Equal(13_782_000, deal.GetProperty("cost").GetDouble());
    }

    [Theory]
    [InlineData(40, 1_000_000, "below_margin")]
    [InlineData(8, 3_000_000, "below_profit")]
    [InlineData(10, 3_000_000, "below_margin_and_profit")]
    public async Task EmptyScanReturnsBestExecutableNearMissAndItsThresholds(double margin, double profit, string reason)
    {
        using var replay = new ReplayMarket([Aeolis, Saro]);
        using var result = await PlanAsync(replay, budget: 30_000_000, cargo: 4, minMargin: margin, minProfit: profit);
        var root = result.RootElement;

        Assert.Empty(root.GetProperty("deals").EnumerateArray());
        Assert.Equal("below_thresholds", root.GetProperty("no_deal_reason").GetString());
        Assert.Equal(2, root.GetProperty("books_verified").GetInt32());
        Assert.True(root.GetProperty("rejections").GetProperty(reason).GetInt32() >= 1);
        var miss = root.GetProperty("best_near_miss");
        Assert.Equal(Aeolis, miss.GetProperty("type_id").GetInt64());
        Assert.Equal(2_694_260, miss.GetProperty("profit").GetDouble());
        Assert.Equal(4, miss.GetProperty("units").GetInt64());
        Assert.Equal(reason, miss.GetProperty("reason").GetString());
        Assert.Equal(margin, miss.GetProperty("min_margin_pct").GetDouble());
        Assert.Equal(profit, miss.GetProperty("min_profit").GetDouble());
        Assert.False(miss.TryGetProperty("quote_id", out _));
    }

    [Theory]
    [InlineData(500_000_000, 0.99, "no_eligible_types")]
    [InlineData(5_000_000, 5000, "no_candidate_fits_budget")]
    public async Task ExplainsWhenNoCandidatesCanBeQuoted(double budget, double cargo, string reason)
    {
        using var replay = new ReplayMarket([Aeolis]);
        using var result = await PlanAsync(replay, budget, cargo);

        Assert.Equal(reason, result.RootElement.GetProperty("no_deal_reason").GetString());
        Assert.Empty(replay.OrderRequests);
        Assert.False(result.RootElement.TryGetProperty("best_near_miss", out _));
    }

    [Fact]
    public async Task ShowsDepthRejectionWhenTheOriginAskHasDisappeared()
    {
        using var replay = new ReplayMarket([Hardener, Membrane]);
        using var result = await PlanAsync(replay);
        var root = result.RootElement;

        Assert.Equal("no_executable_load", root.GetProperty("no_deal_reason").GetString());
        Assert.Equal(2, root.GetProperty("rejections").GetProperty("insufficient_depth").GetInt32());
        Assert.False(root.TryGetProperty("best_near_miss", out _));
    }

    [Fact]
    public async Task BestNearMissForALosingSpreadIsTheSmallestExecutableFill()
    {
        using var replay = new ReplayMarket([Saro]);
        using var result = await PlanAsync(replay);
        var miss = result.RootElement.GetProperty("best_near_miss");

        Assert.Equal(1, miss.GetProperty("units").GetInt64());
        Assert.Equal(-3_980_920, miss.GetProperty("profit").GetDouble());
    }

    [Fact]
    public async Task PartialBooksCannotBecomeNearMissesAndBackfillStaysWithinPageBudget()
    {
        using var replay = new ReplayMarket([Aeolis], 55, Hardener) { TotalPages = 4 };
        using var result = await PlanAsync(replay);
        var root = result.RootElement;

        Assert.Equal(56, root.GetProperty("candidate_types").GetInt32());
        Assert.Equal(50, root.GetProperty("books_checked").GetInt32());
        Assert.Equal(0, root.GetProperty("books_verified").GetInt32());
        Assert.Equal(50, root.GetProperty("items_with_incomplete_books").GetInt32());
        Assert.Equal("no_fresh_books", root.GetProperty("no_deal_reason").GetString());
        Assert.Equal(50, root.GetProperty("rejections").GetProperty("books_unavailable").GetInt32());
        Assert.False(root.TryGetProperty("best_near_miss", out _));
        Assert.Equal(300, replay.OrderRequests.Count);
    }

    private static async Task<JsonDocument> PlanAsync(ReplayMarket replay, double budget = 500_000_000, double cargo = 5000,
        double minMargin = 8, double minProfit = 1_000_000, int top = 15)
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        foreach (var (id, type) in replay.Types)
            sde.Types[id] = new(type.GetProperty("name").GetString()!, 18, true, type.GetProperty("volume").GetDouble());
        sde.Index();

        using var http = replay.CreateClient("ESI");
        using var esi = new EsiClient(http, new EsiClientOptions { CheckRouteHealth = false }, NullLogger<EsiClient>.Instance);
        var market = new MarketService(esi);
        var options = new SsoOptions { ClientId = "test-client", TokenFile = Path.Combine(data.Folder, "tokens") };
        var tokens = new TokenStore(options);
        tokens.Upsert(new(90000001, "Demo Pilot", "refresh", SsoOptions.DefaultReadScopes.ToList(), DateTimeOffset.UtcNow));
        using var ssoHttp = replay.CreateClient("SSO");
        var auth = new EveSsoService(options, tokens, ssoHttp, NullLogger<EveSsoService>.Instance);
        auth.SeedAccessToken(90000001, "access-token", TimeSpan.FromMinutes(20));
        var me = new CharacterDataService(esi, auth, new UniverseService(esi), new SearchService(esi), market);
        var quoteIds = new HaulQuoteIds(new ComputerOptions { DataPath = data.Folder });

        var text = await WorldTools.HaulPlanner(data.Service, market, me, new FuzzworkClient(replay), quoteIds, from: "amarr", to: "jita",
            cargo: cargo, budget: budget, minMargin: minMargin, minProfit: minProfit, top: top);
        return JsonDocument.Parse(text);
    }

    private sealed class ReplayMarket : HttpMessageHandler, IHttpClientFactory
    {
        internal Dictionary<long, JsonElement> Types { get; }
        internal ConcurrentQueue<long> OrderRequests { get; } = new();
        internal int TotalPages { get; init; } = 1;

        internal ReplayMarket(long[] ids, int copies = 0, long copiedType = 0)
        {
            // Real Fuzzwork prices and the leading station tiers from public ESI order books.
            using var file = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Services", "Fixtures", "haul-amarr-jita.json"));
            using var fixture = JsonDocument.Parse(file);
            var recorded = fixture.RootElement.GetProperty("types");
            Types = ids.ToDictionary(id => id, id => recorded.GetProperty(id.ToString()).Clone());
            for (var i = 0; i < copies; i++)
                Types.Add(100_000L + i + copiedType * 100, recorded.GetProperty(copiedType.ToString()).Clone());
        }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath.TrimEnd('/');
            var query = HttpUtility.ParseQueryString(uri.Query);
            string body;
            bool orders = false;
            switch (path)
            {
                case "/aggregates":
                    var hub = query["station"] == "60008494" ? "amarr" : "jita";
                    var requested = query["types"]!.Split(',').Select(long.Parse);
                    body = JsonSerializer.Serialize(requested.ToDictionary(id => id, id => Types[id].GetProperty(hub + "_aggregate")));
                    break;
                case "/characters/90000001/skills":
                    body = """{"skills":[{"skill_id":16622,"active_skill_level":2,"trained_skill_level":2}]}""";
                    break;
                case "/characters/90000001/attributes":
                    body = "{}";
                    break;
                case "/markets/prices":
                    body = JsonSerializer.Serialize(Types.Keys.Select(id => new { type_id = id, average_price = 50_000 }));
                    break;
                case "/markets/10000043/orders":
                case "/markets/10000002/orders":
                    var id = long.Parse(query["type_id"]!);
                    OrderRequests.Enqueue(id);
                    var property = path == "/markets/10000043/orders" ? "amarr_orders" : "jita_orders";
                    body = query["page"] == "1" ? Types[id].GetProperty(property).GetRawText() : "[]";
                    orders = true;
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected replay request {uri}");
            }
            var response = new HttpResponseMessage { Content = new StringContent(body) };
            response.Content.Headers.Expires = DateTimeOffset.UtcNow.AddMinutes(5);
            if (orders) response.Headers.Add("X-Pages", TotalPages.ToString());
            return Task.FromResult(response);
        }
    }
}
