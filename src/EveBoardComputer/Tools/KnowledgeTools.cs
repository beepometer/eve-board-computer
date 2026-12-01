using EveBoardComputer.Services;
using System.ComponentModel;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using EveBoardComputer.Sde;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>Outside knowledge: CCP news and patch notes, SDE changes per build, and the EVE University wiki.</summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static partial class KnowledgeTools
{
    [McpServerTool(Name = "eve_news"), Description("List official CCP news and patch notes from RSS.")]
    public static Task<string> News(
        IHttpClientFactory httpFactory,
        [Description("Case-insensitive title filter.")] string? filter = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var page = new ReferencePage(new { tool = "eve_news", filter }, limit, cursor, ct);
            using var http = ThirdPartyHttp.Create(httpFactory);
            var xml = await http.GetStringAsync("https://www.eveonline.com/rss", ct);
            var items = Item().Matches(xml).Select(m =>
            {
                string Tag(string name) => Regex.Match(m.Value, $"<{name}>(.*?)</{name}>", RegexOptions.Singleline) is { Success: true } t
                    ? WebUtility.HtmlDecode(t.Groups[1].Value.Replace("<![CDATA[", "").Replace("]]>", "")).Trim() : "";
                var summary = Regex.Replace(WebUtility.HtmlDecode(Tag("description")), "<[^>]*>", " ");
                summary = Regex.Replace(summary, @"\s+", " ").Trim();
                return new
                {
                    title = Tag("title"),
                    date = DateTime.TryParse(Tag("pubDate"), out var d) ? d.ToUniversalTime().ToString("yyyy-MM-dd") : Tag("pubDate"),
                    link = Tag("link"),
                    summary = ToolOutput.Excerpt(summary, 280)
                };
            })
            .Where(i => filter is null || i.title.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .ToArray();
            return page.Rows(items, new { source = "https://www.eveonline.com/news" },
                defaultLimit: 8, untrusted: true, field: "items");
        }, cancellationToken: ct);

    [GeneratedRegex(@"<item>.*?</item>", RegexOptions.Singleline)]
    private static partial Regex Item();

    internal static async Task<object> ReadSdeChanges(IHttpClientFactory httpFactory, SdeService sdeService,
        int? build, string? detail, ReferencePage page, CancellationToken ct)
    {
        if (detail is not (null or "/types_changed" or "/dogma_changed"))
            throw new ArgumentException("Use /types_changed or /dogma_changed.", nameof(detail));
        var sde = await sdeService.GetAsync(ct);
        var requestedBuild = build ?? sde.Build;
        using var http = ThirdPartyHttp.Create(httpFactory);
        var text = await http.GetStringAsync($"https://developers.eveonline.com/static-data/tranquility/changes/{requestedBuild}.jsonl", ct);
        var categories = new Dictionary<string, (int Count, List<long> NumericIds)>();
        object? meta = null;
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            ct.ThrowIfCancellationRequested();
            using var doc = JsonDocument.Parse(line);
            var key = doc.RootElement.GetProperty("_key").GetString() ?? "";
            if (key == "_meta")
            {
                meta = new
                {
                    build = doc.RootElement.GetProperty("buildNumber").GetInt32(),
                    previous_build = doc.RootElement.TryGetProperty("lastBuildNumber", out var lb) ? lb.GetInt32() : (int?)null,
                    released = doc.RootElement.TryGetProperty("releaseDate", out var rd) ? rd.GetString() : null
                };
                continue;
            }
            var ids = new List<long>();
            var count = 0;
            foreach (var prop in doc.RootElement.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Array))
            {
                count += prop.Value.GetArrayLength();
                foreach (var value in prop.Value.EnumerateArray())
                    if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var id))
                        ids.Add(id);
            }
            categories[key] = (count, ids);
        }

        (long Id, SdeType Type, string Kind)[] Named(string category, string kind) =>
            (categories.GetValueOrDefault(category).NumericIds ?? []).Distinct().Order()
                .Where(id => sde.Types.TryGetValue(id, out var type) && type.Published)
                .Select(id => (id, sde.Types[id], kind)).ToArray();
        var types = Named("types", "type");
        var dogma = Named("typeDogma", "dogma");
        var summary = new
        {
            requested_build = requestedBuild,
            names_from_build = sde.Build,
            meta,
            changed_counts = categories.ToDictionary(c => c.Key, c => c.Value.Count),
            detail_fields = new Dictionary<string, int> { ["/types_changed"] = types.Length, ["/dogma_changed"] = dogma.Length },
            note = "Counts include IDs without a published name in the installed data."
        };
        var selected = detail switch
        {
            "/types_changed" => types,
            "/dogma_changed" => dogma,
            _ => types.Concat(dogma)
        };
        var changes = selected.Select(change => new
        {
            kind = change.Kind,
            type_id = change.Id,
            name = change.Type.Name,
            group = sde.Groups.GetValueOrDefault(change.Type.GroupId)?.Name
        }).ToArray();
        return page.Rows(changes, summary, field: "changes");
    }

    [McpServerTool(Name = "eve_wiki"), Description("Search EVE University and optionally read the top match.")]
    public static Task<string> Wiki(
        IHttpClientFactory httpFactory,
        [Description("Search terms or an exact page title")] string query,
        [Description("Read the top match (default true).")] bool read = true,
        [Description("Use /results for matches or /page/text for the extract.")] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (detail is not (null or "/results" or "/page/text") || !read && detail == "/page/text")
                throw new ArgumentException("Use /results, or enable read for /page/text.", nameof(detail));
            var page = new ReferencePage(new { tool = "eve_wiki", query, read, detail }, limit, cursor, ct);
            using var http = ThirdPartyHttp.Create(httpFactory);
            const string api = "https://wiki.eveuniversity.org/api.php";
            var q = Uri.EscapeDataString(query.Trim());

            // Title matches first (opensearch), then full-text search
            var titles = new List<string>();
            using (var open = JsonDocument.Parse(await http.GetStringAsync($"{api}?action=opensearch&search={q}&limit=5&format=json", ct)))
                if (open.RootElement.GetArrayLength() > 1)
                    titles.AddRange(open.RootElement[1].EnumerateArray().Select(t => t.GetString()!).Where(t => t is not null));
            using (var search = JsonDocument.Parse(await http.GetStringAsync($"{api}?action=query&list=search&srsearch={q}&srwhat=text&srlimit=5&format=json", ct)))
                if (search.RootElement.TryGetProperty("query", out var qq))
                    titles.AddRange(qq.GetProperty("search").EnumerateArray().Select(r => r.GetProperty("title").GetString()!));
            titles = titles.Distinct().ToList();
            string? text = null;
            if (read && detail != "/results" && titles.Count > 0)
            {
                var title = Uri.EscapeDataString(titles[0]);
                using var article = JsonDocument.Parse(await http.GetStringAsync($"{api}?action=query&prop=extracts&explaintext=1&redirects=1&titles={title}&format=json", ct));
                foreach (var p in article.RootElement.GetProperty("query").GetProperty("pages").EnumerateObject())
                    if (p.Value.TryGetProperty("extract", out var ex))
                        text = ex.GetString();
                if (text is not null)
                    text = Regex.Replace(text, @"\n{3,}", "\n\n").Trim();
            }
            var result = new
            {
                results = titles.Select(t => new { title = t, url = "https://wiki.eveuniversity.org/" + t.Replace(' ', '_') }).ToArray(),
                page = text is null ? null : new { title = titles[0], text },
                note = "EVE University wiki (CC BY-SA)."
            };
            if (detail == "/page/text" && text is null)
                throw new ArgumentException("No extract is available.", nameof(detail));
            return ToolProjection.Decision(result, page, text is null ? null : "/page/text", "results",
                defaultLimit: 8, untrusted: true, preview: text is null ? null : ["/results"], detailOnly: ["/page/text"]);
        }, cancellationToken: ct);
}

/// <summary>Ready-made workflows the user can pick in an MCP client's prompt menu.</summary>
[McpServerPromptType]
public static class EvePrompts
{
    [McpServerPrompt(Name = "sitrep"), Description("Situation report: what needs attention right now and the best next action.")]
    public static string Sitrep() =>
        "Give me a situation report as my EVE board computer. Call eve_briefing and eve_session (live state, session meter, undock briefing), then eve_briefing with view=overview if useful. " +
        "Lead with anything urgent, then wallet trend, training, orders/industry, and finish with the single best next action for this session. " + CatalogueTools.DiscoveryHint;

    [McpServerPrompt(Name = "undock_check"), Description("Is it safe to undock and go where I am heading?")]
    public static string UndockCheck([Description("Destination system (optional)")] string? destination = null) =>
        $"Undock safety check. Use eve_session for where I am and what I fly, eve_briefing with view=overview for pilot status, eve_danger for my system (live kills against its usual level for this hour), eve_hot_systems with scope=nearby (rank by ship and pod kills), " +
        (destination is null ? "" : $"eve_route_danger with view=risk from my system to {destination} (also flag=secure), ") +
        "and eve_computer with action=alerts for recent intel. Give a go/no-go with the reasons and a safer alternative if no-go. " + CatalogueTools.DiscoveryHint;

    [McpServerPrompt(Name = "plan_for_ship"), Description("Plan to fly a ship well: skills, time, fit and cost.")]
    public static string PlanForShip([Description("Ship name")] string ship) =>
        $"I want to fly a {ship}. Use eve_skill_plan and eve_ship_mastery for {ship}, eve_remap_plan with that target, " +
        $"propose a fit suited to my skills (check it with eve_fit_stats using skills=trained and eve_fit_check for cost), " +
        "and give the training order, total time, ISK needed and what I can do with it meanwhile. " + CatalogueTools.DiscoveryHint;

    [McpServerPrompt(Name = "check_fit"), Description("Review a fit: numbers, weaknesses, cheaper or better options.")]
    public static string CheckFit([Description("EFT fit text")] string eft, [Description("What it is for (e.g. 'L3 Guristas missions')")] string? purpose = null) =>
        $"Review this fit{(purpose is null ? "" : $" for {purpose}")}. Use eve_fit_stats (skills=mine and all5), eve_fit_check for cost and missing skills" +
        (purpose is null ? "" : ", and the enemy damage profile if it is PvE") +
        ". Point out weaknesses (cap, tank holes, range, fitting) and suggest concrete module swaps, then re-check the improved fit. "
        + CatalogueTools.DiscoveryHint + "\n\n" + eft;

    [McpServerPrompt(Name = "pilot_check"), Description("Who is in Local and how dangerous are they?")]
    public static string PilotCheck([Description("Local member list (copy-paste)")] string local) =>
        "Assess these pilots with eve_intel_pilots. Summarise the threat (groups, likely fleet, cyno/tackle risk) and tell me whether to stay, dock or leave, and which way.\n\n" + local;

    [McpServerPrompt(Name = "money_plan"), Description("Best ways for me to make ISK right now.")]
    public static string MoneyPlan() =>
        "Find my best ISK options right now. Start with eve_opportunities (CCP campaign objectives and freelance jobs paying right now), then consider my ships and skills (eve_me_ships with view=eligibility, eve_me_skills), missions (eve_find_agents, eve_epic_arcs), " +
        "mining (eve_reprocess view=ore_rank), LP (eve_me_activities + eve_lp_store view=ranked), hauling (eve_haul_planner), industry (eve_build_cost for things I can build) " +
        "and my history (eve_history, eve_session for my real ISK/hour). Rank 3 options by ISK/hour, risk and effort, with the first concrete step for each. "
        + CatalogueTools.DiscoveryHint;

    [McpServerPrompt(Name = "post_fight"), Description("Summarize the findings from one recorded encounter.")]
    public static string PostFight([Description("Evidence for the selected encounter")] string evidence) =>
        "Review this EVE Online encounter. Use only the evidence shared for this fight. " +
        "Distinguish logged events, killmail facts and estimates. For a killmail-only record, avoid inferring timing, tackle or escape opportunities. " +
        "Use a fit only if it belongs to this encounter. Report evidence-backed findings and any gaps that affect them.\n\n" + evidence;

    [McpServerPrompt(Name = "where_to_earn"), Description("Where ISK and LP are being paid this week for what my ship can do.")]
    public static string WhereToEarn() =>
        "Use eve_opportunities with fit='solo PvE' for campaigns and kind=freelance for job listings. Compare with an unfiltered search. Use eve_me_ships with view=eligibility and eve_session. " +
        "Tell me which campaign objective or freelance job fits my ship and skills best, where to go (eve_route_danger), what to fit, and what it will pay per hour of play. "
        + CatalogueTools.DiscoveryHint;

    [McpServerPrompt(Name = "weekly_review"), Description("Weekly review: progress, money, losses and goals.")]
    public static string WeeklyReview() =>
        "Weekly review. Use eve_history (days 7 and 30), eve_session (sessions and ISK/hour), eve_me_killmails, eve_me_trading, eve_me_skills (queue) and eve_briefing. " +
        "Report net worth change, ISK by source, SP gained, losses and lessons, and set three goals for next week. " + CatalogueTools.DiscoveryHint;
}
