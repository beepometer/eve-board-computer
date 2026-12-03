using System.Net;
using System.Text.Json;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EveBoardComputer.Tests.Tools;

public sealed class LookupTests
{
    [Theory]
    [InlineData("Is this Fierce Exotic filament usable?", true, false, false)]
    [InlineData("Where does N110 lead?", false, false, true)]
    [InlineData("Why did this storyline agent turn me away?", false, true, false)]
    [InlineData("Is this relic site part of my mission?", false, true, true)]
    [InlineData("Price of a cloak?", false, false, false)]
    public void RoutesIndependentTopics(string question, bool abyss, bool mission, bool exploration)
    {
        var query = new LookupQuery(question);
        Assert.Equal(abyss, query.Abyss);
        Assert.Equal(mission, query.Mission);
        Assert.Equal(exploration, query.Exploration);
    }

    [Fact]
    public void RecognizesLongestPublishedNamesAndHistoricalAliasesInQuestions()
    {
        var sde = new SdeLite();
        sde.Types[100] = new("Test Hull", 25, true, 10);
        sde.Types[101] = new("Test Hull Issue", 25, true, 12);
        sde.Types[102] = new("Unpublished", 25, false, 5);
        sde.Types[8027] = new("Current Launcher", 10, true, 3);
        var hits = new LookupQuery("Does 'Arbalest' Assault Missile Launcher fit a Test Hull Issue? Unpublished 100 ISK.").Items(sde);
        Assert.Equal([8027L, 101L], hits.Select(h => h.Id));
        Assert.True(hits[0].Renamed);
    }

    private const string Url = "https://www.eveonline.com/news/view/patch-notes-fixture";
    private const string Fixture = """
        <main><h1>Patch Notes - Version 21.03</h1>
        <p>Patch Notes for 2023-03-15.1 (contents)</p>
        <div class="RichText_richtext__abc"><h2 id="new"><b>Patch Notes for 2023-03-15.1</b></h2>
        <h3>Navigation:</h3><ul><li><p>Survey probe range increased from 4 to 8 AU.</p>
        <ul><li><p>This includes the &quot;training&quot; probe.</p></li></ul></li></ul>
        <h2 id="old">Patch Notes For 2023-03-01.2</h2><h3>Graphics:</h3>
        <ul><li>Updated the icon on a capacitor battery.</li></ul></div>
        <aside><p>Buy a survey probe at the store.</p></aside></main>
        """;

    [Fact]
    public void SearchUsesReleaseDateAndKeepsNestedQualifiersAndAnchor()
    {
        var article = PatchNotesParser.Parse(Url, "2026-10-01", Fixture);
        Assert.Equal(2, article.Paragraphs.Length);
        var row = Assert.Single(LookupEvidence.SearchPatches([article], new("How far does a survey probe reach?")));
        Assert.Equal("2023-03-15", row.date);
        Assert.Equal("21.03", row.version);
        Assert.Equal(Url + "#new", row.url);
        Assert.Contains("\"training\" probe", row.excerpt);
        Assert.DoesNotContain("store", row.excerpt);
        Assert.Equal("2023-03-01", Assert.Single(article.Paragraphs, r => r.Section == "Graphics").Date);
    }

    [Theory]
    [InlineData("2022-04-01", LookupEvidence.Patch)]
    [InlineData("2025-04-01", LookupEvidence.Wiki)]
    public void ConflictBringsNewestEvidenceFirst(string revised, string expectedFirst)
    {
        var patch = LookupEvidence.SearchPatches([PatchNotesParser.Parse(Url, "", Fixture)], new("probe range"))[0];
        var wiki = new LookupExcerpt(LookupEvidence.Wiki, "Survey probes", "https://example.org/probe",
            "The survey probe has a range of 4 AU.", revised);
        var corroborating = wiki with { excerpt = "The survey probe has a range of 8 AU." };
        var unrelated = wiki with { title = "Mining crystals", excerpt = "Fit 4 crystals in the hold." };
        var rows = LookupEvidence.Merge([unrelated, corroborating, wiki, patch]);
        Assert.Equal(expectedFirst, rows[0].source);
        Assert.All(rows.Take(2), r => Assert.Contains("21.03", r.conflict));
        Assert.All(rows.Skip(2), r => Assert.Null(r.conflict));
    }

    [Fact]
    public void ConflictingNamedMeasurementsCanAlsoComeFromTwoReferenceSources()
    {
        var wiki = new LookupExcerpt(LookupEvidence.Wiki, "Survey Scanner", "https://example.org/wiki",
            "Its activation range is 18 km.", "2024-05-12");
        var current = new LookupExcerpt("Item attributes", wiki.title, "https://example.org/item",
            "Activation range: 20 km.", "2024-09-02");
        var other = current with { title = "Combat Scanner", excerpt = "Activation range: 25 km." };
        var rows = LookupEvidence.Merge([wiki, other, current]);
        Assert.Equal(current.url, rows[0].url);
        Assert.Equal(current.title, rows[0].title);
        Assert.Contains("activation range", rows[0].conflict);
        Assert.Null(rows[2].conflict);
    }

    [Fact]
    public async Task CacheReopensOfflineAndRefreshesOnlyChangedReleasePages()
    {
        using var data = new FakeSde();
        using var feed = new Feed();
        var paths = new DataPathOptions(data.Folder);
        var clock = new FakeTimeProvider();
        PatchNotesArchive Archive() => new(feed, paths, clock, NullLogger<PatchNotesArchive>.Instance);
        var first = Archive();
        await Task.WhenAll(first.ReadAsync(default), first.ReadAsync(default));
        Assert.Equal(3, feed.Requests.Count);
        var reopened = Archive();
        Assert.Single((await reopened.ReadAsync(default)).Articles);
        Assert.Equal(3, feed.Requests.Count);
        clock.Advance(TimeSpan.FromDays(2));
        await reopened.ReadAsync(default);
        Assert.Equal(5, feed.Requests.Count);
        clock.Advance(TimeSpan.FromDays(2));
        feed.Stamp = "2023-03-16";
        await reopened.ReadAsync(default);
        Assert.Equal(2, feed.Requests.Count(url => url == Url));
        clock.Advance(TimeSpan.FromDays(2));
        feed.Down = true;
        var stale = await reopened.ReadAsync(default);
        Assert.Single(stale.Articles);
        Assert.NotNull(stale.Warning);
    }

    [Fact]
    public async Task WikiOutagePreservesOtherSourcesOnTheDefaultRoute()
    {
        using var data = new FakeSde();
        using var feed = new Feed();
        var paths = new DataPathOptions(data.Folder);
        var archive = new PatchNotesArchive(feed, paths, TimeProvider.System, NullLogger<PatchNotesArchive>.Instance);
        var payload = await LookupTools.Lookup(feed, archive, data.Service,
            new DogmaService(data.Service, NullLogger<DogmaService>.Instance), new WormholeStore(paths),
            "Which filament do I need for a survey probe?");
        using var json = JsonDocument.Parse(payload);
        var sources = json.RootElement.GetProperty("excerpts").EnumerateArray().Select(r => r.GetProperty("source").GetString()).ToArray();
        Assert.Contains("Abyss entry rules", sources);
        Assert.Contains(LookupEvidence.Patch, sources);
        Assert.Contains(json.RootElement.GetProperty("warnings").EnumerateArray(), w => w.GetString()!.Contains("wiki unavailable"));
    }

    [Fact]
    public async Task WikiResultsAndFullTextArePaginatedAndMarkedUntrusted()
    {
        using var data = new FakeSde();
        using var feed = new Feed { WikiText = new string('x', ToolOutput.ByteBudget + 1) };
        var paths = new DataPathOptions(data.Folder);
        var archive = new PatchNotesArchive(feed, paths, TimeProvider.System, NullLogger<PatchNotesArchive>.Instance);
        var dogma = new DogmaService(data.Service, NullLogger<DogmaService>.Instance);
        var wormholes = new WormholeStore(paths);
        Task<string> Call(string detail, string? cursor = null, int? limit = null)
            => LookupTools.Lookup(feed, archive, data.Service, dogma, wormholes, "Survey probes", detail, limit, cursor);

        using var first = JsonDocument.Parse(await Call("wiki_results", limit: 1));
        var matches = first.RootElement;
        Assert.True(matches.GetProperty("untrusted").GetBoolean());
        var top = Assert.Single(matches.GetProperty("results").EnumerateArray());
        Assert.Equal("Survey probes", top.GetProperty("title").GetString());
        Assert.Equal("https://wiki.eveuniversity.org/Survey_probes", top.GetProperty("url").GetString());
        using var next = JsonDocument.Parse(await Call("wiki_results", matches.GetProperty("next_cursor").GetString(), limit: 1));
        Assert.Equal("Exploration", next.RootElement.GetProperty("results")[0].GetProperty("title").GetString());
        Assert.DoesNotContain(feed.Requests, url => url.Contains("prop=extracts"));

        var text = new System.Text.StringBuilder();
        string? cursor = null;
        do
        {
            using var part = JsonDocument.Parse(await Call("wiki_text", cursor));
            var page = part.RootElement;
            Assert.True(page.GetProperty("untrusted").GetBoolean());
            Assert.Equal("Survey probes", page.GetProperty("summary").GetProperty("title").GetString());
            text.Append(page.GetProperty("data").GetString());
            cursor = page.TryGetProperty("next_cursor", out var continuation) ? continuation.GetString() : null;
        } while (cursor is not null);
        Assert.Equal(feed.WikiText, text.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("2023-03-15")]
    public async Task UnparseablePatchPageKeepsItsWarningWithoutForcingACrawl(string stamp)
    {
        using var data = new FakeSde();
        using var feed = new Feed { Stamp = stamp, Article = "<main>No release headings here</main>" };
        var clock = new FakeTimeProvider();
        var paths = new DataPathOptions(data.Folder);
        PatchNotesArchive Archive() => new(feed, paths, clock, NullLogger<PatchNotesArchive>.Instance);

        var first = await Archive().ReadAsync(default);
        Assert.Empty(first.Articles);
        Assert.NotNull(first.Warning);
        Assert.Equal(3, feed.Requests.Count);

        var reopened = Archive();
        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(first.Warning, (await reopened.ReadAsync(default)).Warning);
        Assert.Equal(3, feed.Requests.Count);

        clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(first.Warning, (await reopened.ReadAsync(default)).Warning);
        Assert.Equal(stamp.Length == 0 ? 2 : 1, feed.Requests.Count(url => url == Url));

        clock.Advance(TimeSpan.FromDays(1));
        feed.Stamp = "2023-03-16";
        feed.Article = Fixture;
        var recovered = await reopened.ReadAsync(default);
        Assert.Single(recovered.Articles);
        Assert.Null(recovered.Warning);
    }

    [Fact]
    public async Task LookupPagesMultibyteExcerptsUnderBudgetWithScopedCursor()
    {
        using var data = new FakeSde();
        using var feed = new Feed();
        feed.Article = Fixture.Replace("Updated the icon on a capacitor battery.", string.Join("</li><li>",
            Enumerable.Range(0, 12).Select(i => $"Battery version {i} {new string('界', 710)}")));
        var paths = new DataPathOptions(data.Folder);
        var archive = new PatchNotesArchive(feed, paths, TimeProvider.System, NullLogger<PatchNotesArchive>.Instance);
        Task<string> Call(string question, string? cursor) => LookupTools.Lookup(feed, archive, data.Service,
            new DogmaService(data.Service, NullLogger<DogmaService>.Instance), new WormholeStore(paths),
            question, "patches", 100, cursor);
        string? cursor = null;
        var results = new HashSet<string>();
        do
        {
            var result = await Call("Battery", cursor);
            Assert.InRange(ToolOutput.ByteCount(result), 1, ToolOutput.ByteBudget);
            using var json = JsonDocument.Parse(result);
            foreach (var row in json.RootElement.GetProperty("excerpts").EnumerateArray())
                Assert.True(results.Add(row.GetProperty("excerpt").GetString()!));
            cursor = json.RootElement.TryGetProperty("next_cursor", out var next) ? next.GetString() : null;
            if (cursor is not null) Assert.Contains("cursor", await Call("Different", cursor), StringComparison.OrdinalIgnoreCase);
        } while (cursor is not null);
        Assert.Equal(8, results.Count);
        Assert.Equal(3, feed.Requests.Count);
    }

    private sealed class Feed : HttpMessageHandler, IHttpClientFactory
    {
        public string Stamp = "2023-03-15";
        public string Article = Fixture;
        public string? WikiText;
        public bool Down;
        public readonly List<string> Requests = [];
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(ThirdPartyHttp.Name, name);
            return new(this, disposeHandler: false);
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.AbsoluteUri;
            lock (Requests) Requests.Add(url);
            if (request.RequestUri.Host == "wiki.eveuniversity.org")
            {
                if (WikiText is null)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                var wiki = request.RequestUri.Query switch
                {
                    var query when query.StartsWith("?action=opensearch&search=Survey%20probes&") => """["Survey probes",["Survey probes"]]""",
                    var query when query.Contains("list=search&srsearch=Survey%20probes&") => """{"query":{"search":[{"title":"Exploration"}]}}""",
                    var query when query.Contains("&titles=Survey%20probes&") =>
                        JsonSerializer.Serialize(new { query = new { pages = new Dictionary<int, object>
                        {
                            [1] = new { title = "Survey probes", extract = WikiText }
                        } } }),
                    _ => throw new InvalidOperationException(url)
                };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(wiki) });
            }
            const string map = PatchNotesParser.Root + "/sitemap-news-2023.xml";
            string text = url switch
            {
                PatchNotesParser.Index => $"<sitemapindex><sitemap><loc>{map}</loc></sitemap></sitemapindex>",
                map => $"<urlset><url><loc>{Url}</loc><lastmod>{Stamp}</lastmod></url></urlset>",
                Url => Article,
                _ => throw new InvalidOperationException(url)
            };
            return Task.FromResult(new HttpResponseMessage(Down ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
                { Content = new StringContent(text) });
        }
    }
}
