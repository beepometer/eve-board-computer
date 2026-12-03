using System.ComponentModel;
using System.Text.Json;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
internal static class LookupTools
{
    [McpServerTool(Name = "eve_lookup"), Description("Find citable excerpts from CCP patch history, EVE University, item attributes, missions, exploration and Abyss/fitting rules. Search and read EVE University wiki articles.")]
    public static Task<string> Lookup(IHttpClientFactory httpFactory, PatchNotesArchive archive, SdeService sdeService,
        DogmaService dogmaService, WormholeStore wormholes,
        [Description("Player's question, or search terms or a page title for wiki_results and wiki_text.")] string question,
        [Description("Source filter: patches, wiki, items, missions, exploration or abyss. Use wiki_results for titles or wiki_text for the full top article extract.")] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null, CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (string.IsNullOrWhiteSpace(question) || question.Length > 2000)
                throw new ArgumentException("Give a question of 1–2000 characters.", nameof(question));
            if (detail is not (null or "patches" or "wiki" or "wiki_results" or "wiki_text" or "items" or "missions" or "exploration" or "abyss"))
                throw new ArgumentException("Use patches, wiki, wiki_results, wiki_text, items, missions, exploration or abyss.", nameof(detail));
            var page = new ReferencePage(new { tool = "eve_lookup", question, detail }, limit, cursor, ct);
            if (detail is "wiki_results" or "wiki_text")
                return await ReadWiki(httpFactory, question, detail == "wiki_text", page, ct);

            var query = new LookupQuery(question);
            var jobs = new List<Task<LookupExcerpt[]>>();
            var warnings = new System.Collections.Concurrent.ConcurrentQueue<string>();
            bool Want(string source) => detail is null || detail == source;
            if (Want("patches"))
                jobs.Add(Check("CCP patch notes", async () =>
                {
                    var (articles, warning) = await archive.ReadAsync(ct);
                    if (warning is not null) warnings.Enqueue(warning);
                    return LookupEvidence.SearchPatches(articles, query);
                }));

            SdeLite? sde = null;
            IReadOnlyList<FitItemResolver.Match> items = [];
            KeyValuePair<long, SdeMission>[] missions = [];
            if (detail != "patches")
            {
                try
                {
                    sde = await sdeService.GetCurrentAsync(ct);
                    items = query.Items(sde);
                    if (Want("missions") || Want("wiki"))
                        missions = sde.Missions.Where(m => query.Mentions(m.Value.Name))
                            .OrderByDescending(m => m.Value.Name.Length).ToArray();
                }
                catch (Exception ex) when (Recoverable(ex, ct)) { warnings.Enqueue("Local CCP static data unavailable."); }
            }

            if (Want("wiki"))
                jobs.Add(Check("EVE University wiki", () => Wiki(httpFactory, query, items, missions.FirstOrDefault().Value?.Name, ct)));
            if (Want("abyss") && (query.Abyss || detail == "abyss"))
            {
                jobs.Add(Task.FromResult<LookupExcerpt[]>([LookupLocalSources.AbyssRules()]));
                if (sde is not null && items.Count > 0)
                    jobs.Add(Check("Abyss hull lists", () => Task.Run(() => LookupLocalSources.AbyssHulls(items, sde, sdeService.ZipPath).ToArray(), ct)));
            }
            if (Want("items") && sde is not null && items.Count > 0)
                jobs.Add(Check("Item catalog", async () =>
                {
                    DogmaData? dogma = null;
                    try { dogma = await dogmaService.GetAsync(sde, ct); }
                    catch (Exception ex) when (Recoverable(ex, ct)) { warnings.Enqueue("Fitting attributes unavailable."); }
                    return LookupLocalSources.Items(query, sde, dogma, items).ToArray();
                }));
            if (Want("missions") && sde is not null)
                jobs.Add(Check("Mission data", () => Task.Run(() => LookupLocalSources.Missions(query, sde, missions, detail == "missions").DistinctBy(r => (r.title, r.excerpt)).ToArray(), ct)));
            if (Want("exploration"))
                jobs.Add(Check("Exploration data", () => Task.Run(() =>
                {
                    var wh = wormholes.Data;
                    if (wh is null && query.Exploration) warnings.Enqueue("Downloaded WormholeSystems tables unavailable.");
                    return LookupLocalSources.Exploration(query, wh, sde).ToArray();
                }, ct)));

            var evidence = (await Task.WhenAll(jobs)).SelectMany(r => r);
            var rows = LookupEvidence.Merge(evidence.OrderBy(r => r.source switch
            {
                LookupEvidence.Patch when query.Has("patch", "patches", "changes", "changed", "update", "updated") => 0,
                LookupEvidence.Patch => 2,
                LookupEvidence.Wiki => 3,
                _ => 1
            }));
            return page.Rows(rows.Select(r => r with { excerpt = LookupEvidence.Excerpt(r.excerpt, query) }).ToArray(),
                new { warnings = warnings.IsEmpty ? null : warnings.Distinct().Order().ToArray() },
                defaultLimit: 10, untrusted: true, field: "excerpts");

            async Task<LookupExcerpt[]> Check(string source, Func<Task<LookupExcerpt[]>> fetch)
            {
                try { return await fetch(); }
                catch (Exception ex) when (Recoverable(ex, ct))
                {
                    warnings.Enqueue(source + " unavailable.");
                    return [];
                }
            }
        }, cancellationToken: ct);

    private static bool Recoverable(Exception ex, CancellationToken ct) => !ct.IsCancellationRequested
        && ex is HttpRequestException or IOException or OperationCanceledException or JsonException or InvalidDataException
            or ArgumentException or UnauthorizedAccessException;

    private static async Task<ToolOutput.PagePayload> ReadWiki(IHttpClientFactory factory, string question,
        bool fullText, ReferencePage page, CancellationToken ct)
    {
        using var http = ThirdPartyHttp.Create(factory);
        var titles = await UniversityWiki.Search(http, question, ct);
        const string note = "EVE University wiki (CC BY-SA).";
        if (!fullText)
            return page.Rows(titles.Select(title => new { title, url = UniversityWiki.Url(title) }).ToArray(),
                new { note }, defaultLimit: 8, untrusted: true, field: "results");

        var article = titles.Length > 0 ? (await UniversityWiki.Read(http, titles[0], ct)).FirstOrDefault() : null;
        if (article is null)
            throw new ArgumentException("No extract is available.");
        return page.Text(article.Text, new { title = article.Title, url = UniversityWiki.Url(article.Title), date = article.Revised, note },
            untrusted: true);
    }

    private static async Task<LookupExcerpt[]> Wiki(IHttpClientFactory factory, LookupQuery query,
        IReadOnlyList<FitItemResolver.Match> items, string? mission, CancellationToken ct)
    {
        using var http = ThirdPartyHttp.Create(factory);
        var queries = query.WikiQueries(items, mission);
        var searches = await Task.WhenAll(queries.Select(q => UniversityWiki.Search(http, q, ct)));
        if (searches.All(result => result.Length == 0))
        {
            var fallback = query.Words.Where(w => LookupQuery.Tokens(w).Count > 0 && !queries.Contains(w))
                .Distinct().OrderByDescending(w => w.Length).Take(2);
            searches = await Task.WhenAll(fallback.Select(q => UniversityWiki.Search(http, q, ct)));
        }
        var titles = searches.SelectMany(s => s.Take(1)).Concat(searches.SelectMany(s => s.Skip(1).Take(1))).Distinct().Take(4);
        var articles = await Task.WhenAll(titles.Select(title => UniversityWiki.Read(http, title, ct)));
        var rows = articles.SelectMany(a => a).SelectMany(article =>
        {
            var paragraphs = article.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return paragraphs.Where(p => p.Length >= 35 && !p.StartsWith("==", StringComparison.Ordinal)).Select(text =>
                (Score: LookupQuery.Tokens(text).Count(query.Terms.Contains),
                 Row: new LookupExcerpt(LookupEvidence.Wiki, article.Title, UniversityWiki.Url(article.Title),
                     LookupEvidence.Excerpt(text, query), article.Revised)))
                .OrderByDescending(r => r.Score).Take(3);
        });
        return rows.Where(r => r.Score > 0).OrderByDescending(r => r.Score).Select(r => r.Row).Distinct().ToArray();
    }
}
