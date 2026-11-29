using System.ComponentModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// A mission planned before undocking (flight assistant phase C): the waves and NPCs from the EVE
/// University wiki's mission tables (CC BY-SA), each NPC's real stats from CCP's static data, and
/// the pilot's current fit through the fitting engine. Per wave: what hits you and how hard, how
/// long your tank lasts against how long the wave takes to clear, ewar, kill order, the trigger.
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static partial class MissionTools
{
    public sealed record Row(string Class, int Count, string Name, string? Trigger, string? Ewar, string? Note);
    public sealed record Wave(string Pocket, string Title, List<Row> Rows);
    public sealed record Plan(string Title, string Url, List<Wave> Waves, string? Ewar, string? Blitz);

    /// <summary>The wiki's NPC tables: {{NPCTableHead|title}} then {{NPCTableRow|class|count|name|trigger=…|ewar=…}}.</summary>
    internal static Plan Parse(string title, string wikitext)
    {
        var waves = new List<Wave>();
        var pocket = "Pocket";
        Wave? current = null;
        foreach (var raw in wikitext.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (Heading().Match(line) is { Success: true } h)
            {
                pocket = h.Groups[1].Value.Trim();
                continue;
            }
            if (line.StartsWith("{{NPCTableHead", StringComparison.OrdinalIgnoreCase))
            {
                current = new Wave(pocket, Args(line).FirstOrDefault() ?? "Group", []);
                waves.Add(current);
                continue;
            }
            if (current is not null && line.StartsWith("{{NPCTableRow", StringComparison.OrdinalIgnoreCase))
            {
                var args = Args(line);
                var positional = args.Where(a => !a.Contains('=')).ToList();
                string? Named(string key) => args.FirstOrDefault(a => a.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase)) is { } kv
                    ? kv[(kv.IndexOf('=') + 1)..].Trim() is { Length: > 0 } v ? v : null : null;
                if (positional.Count >= 3 && int.TryParse(positional[1], out var count))
                    current.Rows.Add(new Row(positional[0], count, positional[2], Named("trigger"), Named("ewar"), Named("note")));
            }
        }
        string? Field(string name) => Regex.Match(wikitext, $@"\|\s*{name}\s*=\s*([^\n|]*)") is { Success: true } m && m.Groups[1].Value.Trim() is { Length: > 0 } v ? v : null;
        var blitz = Regex.Match(wikitext, @"'''Blitz:\s*(.+?)'''") is { Success: true } b ? b.Groups[1].Value.Trim() : null;
        return new Plan(title, "https://wiki.eveuniversity.org/" + title.Replace(' ', '_'), waves.Where(w => w.Rows.Count > 0).ToList(), Field("EWAR"), blitz);
    }

    /// <summary>
    /// "Gist Commander/General/War General" → Gist Commander, Gist General, Gist War General:
    /// the wiki's way of writing "one of these" (the spawn picks one). Later names reuse the first
    /// name's leading words.
    /// </summary>
    internal static List<string> Variants(string name)
    {
        var parts = name.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 1) return [name.Trim()];
        var words = parts[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var prefix = string.Join(' ', words.Take(Math.Max(1, words.Length - 1)));
        return [parts[0], .. parts.Skip(1).Select(p => $"{prefix} {p}")];
    }

    /// <summary>The NPCs a table row can be (averaged when the spawn picks one of several).</summary>
    internal static List<NpcInfo> Resolve(string name, NpcCatalog catalog)
        => Variants(name).Select(catalog.Find).Where(i => i is not null).Select(i => i!).ToList();

    private static List<string> Args(string template)
    {
        var inner = template.Trim().TrimStart('{').TrimEnd('}');
        var parts = inner.Split('|').Skip(1).Select(p => p.Trim()).ToList();
        return parts;
    }

    [GeneratedRegex(@"^={2,4}\s*(.+?)\s*={2,4}$")]
    private static partial Regex Heading();

    private static NpcCatalog? _catalog;
    private static readonly object CatalogGate = new();

    /// <summary>The NPC catalog, loaded on first use (retried later if the static data was not there yet).</summary>
    private static NpcCatalog? Catalog
    {
        get
        {
            lock (CatalogGate)
            {
                if (_catalog is not null) return _catalog;
                var zip = Path.Combine(DataPaths.Sde, "sde.zip");
                return _catalog = File.Exists(zip) ? NpcCatalog.Load(Path.Combine(DataPaths.Sde, "npc-catalog.json.gz"), zip) : null;
            }
        }
    }

    [McpServerTool(Name = "eve_mission_plan"), ToolSafety(ToolSafety.LocalChange), Description("Plan a mission before undocking: its waves and NPCs from the EVE University wiki mission page, each NPC's real stats from CCP's static data (damage per type, range, orbit, ewar, hit points), against your current fit: per wave the incoming damage vs your repairs, how long your tank lasts vs how long the wave takes to clear (all aggressive at once, paper numbers), ewar, a kill order and the trigger. Ends with the most likely way it goes wrong. Give the mission name with level (and faction for missions with several). Also arms the board computer's flight assistant with the waves, so it calls them during the fight.")]
    public static Task<string> PlanMission(
        MissionService missions,
        [Description("Mission name, e.g. 'The Blockade'")] string name,
        [Description("Mission level 1-5")] int level = 0,
        [Description("Optional: enemy faction for missions with several, e.g. 'Blood Raiders'")] string? faction = null,
        [Description("Optional: character name or ID")] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            // Also arms the board computer's flight assistant, as the phone page does
            var result = await missions.ArmAsync(name, level, faction, character, ct);
            var node = JsonSerializer.SerializeToNode(result.Analysis, ToolRunner.OutputOptions)!.AsObject();
            node["flight_assistant"] = result.Armed
                ? "armed: the board computer calls each wave and its trigger in the fight"
                : $"not armed ({result.Problem}); the plan above still holds";
            return node;
        });

    internal static async Task<Plan> FetchAsync(IHttpClientFactory httpFactory, string name, int level, string? faction, CancellationToken ct)
    {
        using var http = ThirdPartyHttp.Create(httpFactory);
        const string api = "https://wiki.eveuniversity.org/api.php";
        var query = name.Trim() + (faction is { Length: > 0 } f ? $" ({f.Trim()})" : "") + (level > 0 ? $" (Level {level})" : "");
        var titles = new List<string>();
        using (var open = JsonDocument.Parse(await http.GetStringAsync($"{api}?action=opensearch&search={Uri.EscapeDataString(query)}&limit=10&format=json", ct)))
            if (open.RootElement.GetArrayLength() > 1)
                titles.AddRange(open.RootElement[1].EnumerateArray().Select(t => t.GetString()!).Where(t => t is not null));
        if (titles.Count == 0)
            using (var open = JsonDocument.Parse(await http.GetStringAsync($"{api}?action=opensearch&search={Uri.EscapeDataString(name.Trim())}&limit=10&format=json", ct)))
                if (open.RootElement.GetArrayLength() > 1)
                    titles.AddRange(open.RootElement[1].EnumerateArray().Select(t => t.GetString()!).Where(t => t is not null));
        var pick = titles.FirstOrDefault(t => (level <= 0 || t.Contains($"Level {level}")) && (faction is null || t.Contains(faction.Trim(), StringComparison.OrdinalIgnoreCase)))
                   ?? throw new ArgumentException($"No mission page for '{query}'" + (titles.Count > 0 ? $". Close: {string.Join("; ", titles.Take(5))}" : "."));
        using var doc = JsonDocument.Parse(await http.GetStringAsync($"{api}?action=parse&page={Uri.EscapeDataString(pick)}&prop=wikitext&redirects=1&format=json&formatversion=2", ct));
        var text = doc.RootElement.GetProperty("parse").GetProperty("wikitext").GetString() ?? "";
        var plan = Parse(pick, text);
        if (plan.Waves.Count == 0) throw new ArgumentException($"'{pick}' has no NPC tables to plan from.");
        return plan;
    }

    internal static async Task<object> AnalyzeAsync(Plan plan, DogmaService dogma, SdeService sdeService, CharacterDataService me, string? character, CancellationToken ct)
    {
        var catalog = Catalog ?? throw new InvalidOperationException("The NPC catalog needs CCP's static data (first start downloads it).");
        var who = me.ResolveCharacter(character);
        // The mission's overall damage mix, to fit your tank numbers against it
        var all = plan.Waves.SelectMany(w => w.Rows).Select(r => (r, info: Resolve(r.Name, catalog).FirstOrDefault())).Where(x => x.info is not null).ToList();
        var mix = Enumerable.Range(0, 4).Select(i => all.Sum(x => x.info!.Damage[i] * x.r.Count)).ToArray();
        var total = mix.Sum();
        var weights = total > 0 ? mix.Select(m => Math.Round(m / total, 3)).ToArray() : [0.25, 0.25, 0.25, 0.25];
        var json = await FitTools.FitStatsTool(dogma, sdeService, me, "current", "mine", enemy: string.Join(",", weights.Select(w => w.ToString(System.Globalization.CultureInfo.InvariantCulture))), character: who.Name, ct: ct);
        using var doc = ToolRunner.ParseOutput(json);
        var stats = doc.RootElement.GetProperty("fit").GetProperty("stats");
        var ehp = stats.GetProperty("tank").GetProperty("ehp").GetDouble();
        var reps = stats.GetProperty("tank").TryGetProperty("active_rep_ehp_per_s", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetDouble() : 0;
        var myDps = stats.GetProperty("damage").GetProperty("dps").GetDouble();
        var byType = stats.GetProperty("damage").GetProperty("by_type_dps");
        var myMixRaw = new[] { "em", "thermal", "kinetic", "explosive" }.Select(t => byType.GetProperty(t).GetDouble()).ToArray();
        var myMix = myMixRaw.Sum() > 0 ? myMixRaw.Select(x => x / myMixRaw.Sum()).ToArray() : [0.25, 0.25, 0.25, 0.25];

        var waves = plan.Waves.Select(w =>
        {
            var rows = w.Rows.Select(x => (Row: x, Infos: Resolve(x.Name, catalog))).Select(x => (x.Row, x.Infos, Info: x.Infos.FirstOrDefault())).ToList();
            var incoming = rows.Sum(x => (x.Infos.Count == 0 ? 0 : x.Infos.Average(i => i.Dps)) * x.Row.Count);
            var clearS = myDps > 0 ? rows.Sum(x => (x.Infos.Count == 0 ? 0 : x.Infos.Average(i => i.Ehp(myMix))) * x.Row.Count) / myDps : double.PositiveInfinity;
            var tankS = incoming - reps > 1 ? ehp / (incoming - reps) : double.PositiveInfinity;
            var ewar = rows.Where(x => x.Info is { } i && i.Ewar.Length > 0 || x.Row.Ewar is not null)
                .Select(x => $"{x.Row.Count}× {x.Row.Name} ({x.Row.Ewar ?? x.Info!.Ewar})").Distinct().ToList();
            // Kill order: tackle and ewar first, then damage per effective HP, the trigger last
            var order = rows.Where(x => x.Info is not null)
                .OrderBy(x => x.Row.Trigger is not null ? 1 : 0)
                .ThenByDescending(x => (x.Info!.Scram ? 1000 : 0) + (x.Info.Web ? 300 : 0) + (x.Info.Neut ? 200 : 0) + (x.Info.Jam ? 150 : 0)
                                       + x.Info.Dps / Math.Max(1, x.Info.Ehp(myMix)) * 1000)
                .Select(x => x.Row.Name).Distinct().ToList();
            var verdict = double.IsInfinity(tankS) ? "your repairs hold"
                : tankS > 1.5 * clearS ? "comfortable"
                : tankS > clearS ? "tight: watch your armor"
                : "dangerous: your tank breaks before the wave dies (pull range, take groups one at a time, or overheat)";
            return new
            {
                pocket = w.Pocket, wave = w.Title,
                npcs = rows.Select(x => $"{x.Row.Count}× {x.Row.Name}{(x.Row.Trigger is { } t ? $" [trigger: {t}]" : "")}{(x.Info is null ? " (no stats)" : "")}").ToList(),
                incoming_dps_paper = Math.Round(incoming),
                clear_s = double.IsInfinity(clearS) ? (double?)null : Math.Round(clearS),
                tank_lasts_s = double.IsInfinity(tankS) ? (double?)null : Math.Round(tankS),
                verdict, ewar = ewar.Count > 0 ? ewar : null, kill_order = order.Take(5).ToList(),
                trigger = w.Rows.Where(x => x.Trigger is not null).Select(x => $"{x.Name}: {x.Trigger}").FirstOrDefault(),
                Danger = double.IsInfinity(tankS) ? 0 : clearS / tankS
            };
        }).ToList();

        var worst = waves.OrderByDescending(w => w.Danger).First();
        return new
        {
            mission = plan.Title, source = plan.Url, blitz = plan.Blitz, ewar = plan.Ewar,
            your_fit = new { ehp_vs_this_mission = Math.Round(ehp), repairs_ehp_per_s = Math.Round(reps), dps = Math.Round(myDps) },
            enemy_damage_mix = new { em = weights[0], thermal = weights[1], kinetic = weights[2], explosive = weights[3] },
            waves = waves.Select(w => new { w.pocket, w.wave, w.npcs, w.incoming_dps_paper, w.clear_s, w.tank_lasts_s, w.verdict, w.ewar, w.kill_order, w.trigger }),
            most_likely_trouble = worst.verdict.StartsWith("dangerous") || worst.verdict.StartsWith("tight")
                ? $"{worst.wave} ({worst.pocket}): {worst.verdict}."
                : $"No wave looks dangerous on paper; the tightest is {worst.wave} (tank about {worst.tank_lasts_s} s against {worst.clear_s} s to clear it).",
            note = "Paper numbers: every NPC in the wave shooting at once and hitting fully, your guns hitting fully. Waves and NPCs from the EVE University wiki (CC BY-SA)."
        };
    }
}
