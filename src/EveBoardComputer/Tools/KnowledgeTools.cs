using System.ComponentModel;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using EveBoardComputer.Sde;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>Outside knowledge: CCP news and patch notes, SDE changes per build, and the EVE University wiki.</summary>
[McpServerToolType]
public static partial class KnowledgeTools
{
    [McpServerTool(Name = "eve_news"), Description("Latest official EVE Online news and patch notes from CCP's RSS feed: title, date, link and a short summary. Use to check what changed in the game recently.")]
    public static Task<string> News(
        IHttpClientFactory httpFactory,
        [Description("How many items (default 8)")] int count = 8,
        [Description("Optional: only items whose title contains this (e.g. 'Patch Notes')")] string? filter = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            using var http = httpFactory.CreateClient(nameof(ZkillClient));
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
                    summary = summary.Length > 280 ? summary[..280] + "…" : summary
                };
            })
            .Where(i => filter is null || i.title.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .Take(Math.Clamp(count, 1, 30)).ToList();
            return new { source = "https://www.eveonline.com/news", items };
        });

    [GeneratedRegex(@"<item>.*?</item>", RegexOptions.Singleline)]
    private static partial Regex Item();

    [McpServerTool(Name = "eve_sde_changes"), Description("What CCP changed in the static data in a build (default: the installed one): counts per category and the names of changed items/ships/modules, from CCP's official change lists. Good after a patch to spot rebalanced ships and modules.")]
    public static Task<string> SdeChanges(
        IHttpClientFactory httpFactory,
        SdeService sdeService,
        [Description("Optional: build number (default: installed SDE build)")] int? build = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var b = build ?? sde.Build;
            using var http = httpFactory.CreateClient(nameof(ZkillClient));
            var text = await http.GetStringAsync($"https://developers.eveonline.com/static-data/tranquility/changes/{b}.jsonl", ct);
            var categories = new Dictionary<string, List<long>>();
            object? meta = null;
            foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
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
                foreach (var prop in doc.RootElement.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Array))
                    ids.AddRange(prop.Value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Number).Select(v => v.GetInt64()));
                categories[key] = ids;
            }
            List<string> Named(string cat) => (categories.GetValueOrDefault(cat) ?? [])
                .Select(id => sde.Types.GetValueOrDefault(id)).OfType<SdeType>().Where(t => t.Published)
                .Select(t => $"{t.Name} ({sde.Groups.GetValueOrDefault(t.GroupId)?.Name})").Distinct().Take(60).ToList();
            return new
            {
                meta,
                changed_counts = categories.ToDictionary(c => c.Key, c => c.Value.Count),
                types_changed = Named("types"),
                dogma_changed = Named("typeDogma"),
                note = "typeDogma changes = attribute/bonus changes (rebalances). Compare fits with eve_fit_stats after a patch."
            };
        });

    [McpServerTool(Name = "eve_wiki"), Description("Search the EVE University wiki (the community's main guide) and read a page: give a topic to search, or an exact page title to read its text. Good for mechanics, mission walkthroughs, ship guides, exploration and wormhole guides.")]
    public static Task<string> Wiki(
        IHttpClientFactory httpFactory,
        [Description("Search terms or an exact page title")] string query,
        [Description("Read the best match's text (default true)")] bool read = true,
        [Description("Max characters of page text (default 6000)")] int maxChars = 6000,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            using var http = httpFactory.CreateClient(nameof(ZkillClient));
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
            if (titles.Count == 0)
                return new { query, results = Array.Empty<string>() };

            string? text = null;
            if (read)
            {
                var title = Uri.EscapeDataString(titles[0]);
                using var page = JsonDocument.Parse(await http.GetStringAsync($"{api}?action=query&prop=extracts&explaintext=1&redirects=1&titles={title}&format=json", ct));
                foreach (var p in page.RootElement.GetProperty("query").GetProperty("pages").EnumerateObject())
                    if (p.Value.TryGetProperty("extract", out var ex))
                        text = ex.GetString();
                if (text is not null)
                {
                    text = Regex.Replace(text, @"\n{3,}", "\n\n").Trim();
                    var cap = Math.Clamp(maxChars, 500, 20000);
                    if (text.Length > cap) text = text[..cap] + "…";
                }
            }
            return new
            {
                query,
                results = titles.Take(8).Select(t => new { title = t, url = "https://wiki.eveuniversity.org/" + t.Replace(' ', '_') }).ToList(),
                page = text is null ? null : new { title = titles[0], text },
                note = "EVE University wiki (CC BY-SA)."
            };
        });
}

/// <summary>Ready-made workflows the user can pick in an MCP client's prompt menu.</summary>
[McpServerPromptType]
public static class EvePrompts
{
    [McpServerPrompt(Name = "sitrep"), Description("Situation report: what needs attention right now and the best next action.")]
    public static string Sitrep() =>
        "Give me a situation report as my EVE board computer. Call eve_briefing, then eve_me_overview if useful. " +
        "Lead with anything urgent, then wallet trend, training, orders/industry, and finish with the single best next action for this session.";

    [McpServerPrompt(Name = "undock_check"), Description("Is it safe to undock and go where I am heading?")]
    public static string UndockCheck([Description("Destination system (optional)")] string? destination = null) =>
        $"Undock safety check. Use eve_me_overview for where I am and what I fly, eve_hot_systems around me (metric ship and pod), " +
        (destination is null ? "" : $"eve_route_danger from my system to {destination} (also flag=secure), ") +
        "and eve_computer alerts for recent intel. Give a go/no-go with the reasons and a safer alternative if no-go.";

    [McpServerPrompt(Name = "plan_for_ship"), Description("Plan to fly a ship well: skills, time, fit and cost.")]
    public static string PlanForShip([Description("Ship name")] string ship) =>
        $"I want to fly a {ship}. Use eve_skill_plan and eve_ship_mastery for {ship}, eve_remap_plan with that target, " +
        $"propose a fit suited to my skills (check it with eve_fit_stats using skills=trained and eve_fit_check for cost), " +
        "and give the training order, total time, ISK needed and what I can do with it meanwhile.";

    [McpServerPrompt(Name = "check_fit"), Description("Review a fit: numbers, weaknesses, cheaper or better options.")]
    public static string CheckFit([Description("EFT fit text")] string eft, [Description("What it is for (e.g. 'L3 Guristas missions')")] string? purpose = null) =>
        $"Review this fit{(purpose is null ? "" : $" for {purpose}")}. Use eve_fit_stats (skills=mine and all5), eve_fit_check for cost and missing skills" +
        (purpose is null ? "" : ", and the enemy damage profile if it is PvE") +
        ". Point out weaknesses (cap, tank holes, range, fitting) and suggest concrete module swaps, then re-check the improved fit.\n\n" + eft;

    [McpServerPrompt(Name = "pilot_check"), Description("Who is in Local and how dangerous are they?")]
    public static string PilotCheck([Description("Local member list (copy-paste)")] string local) =>
        "Assess these pilots with eve_intel_pilots. Summarise the threat (groups, likely fleet, cyno/tackle risk) and tell me whether to stay, dock or leave, and which way.\n\n" + local;

    [McpServerPrompt(Name = "money_plan"), Description("Best ways for me to make ISK right now.")]
    public static string MoneyPlan() =>
        "Find my best ISK options right now. Consider my ships and skills (eve_me_can_fly, eve_me_skills), missions (eve_find_agents, eve_epic_arcs), " +
        "mining (eve_ore_values), LP (eve_me_activities + eve_lp_store), hauling (eve_haul_planner), industry (eve_build_cost for things I can build) " +
        "and my history (eve_history). Rank 3 options by ISK/hour, risk and effort, with the first concrete step for each.";

    [McpServerPrompt(Name = "weekly_review"), Description("Weekly review: progress, money, losses and goals.")]
    public static string WeeklyReview() =>
        "Weekly review. Use eve_history (days 7 and 30), eve_me_killmails, eve_me_trading, eve_me_skills (queue) and eve_briefing. " +
        "Report net worth change, ISK by source, SP gained, losses and lessons, and set three goals for next week.";
}
