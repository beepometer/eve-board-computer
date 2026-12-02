using System.Text.RegularExpressions;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services;

public static partial class MissionPlan
{
    /// <param name="Count">How many spawn (the low end when the wiki gives a range such as "2-3").</param>
    /// <param name="Max">The high end of a range ("2-3" → 3); null for a single number.</param>
    public sealed record Row(string Class, int? Count, string Name, string? Trigger, string? Ewar, string? Note, int? Max = null, string? CountQualifier = null)
    {
        /// <summary>The expected count: the middle of a range ("2-3" → 2.5), else the count.</summary>
        public double? Expected => Count is not { } count ? null : Max is { } m ? (count + (double)m) / 2 : count;

        /// <summary>"4", or "2–3" for a range.</summary>
        public string CountText => Count is null ? "?" : Max is { } m ? $"{Count}–{m}{CountQualifier}" : $"{Count}{CountQualifier}";
    }

    /// <summary>
    /// The wiki's count column: "4", a range "2-3" (also "2 - 3"), "1+" (at least one) or "3?" (unsure).
    /// Null for "?" or nothing: the count is not known.
    /// </summary>
    internal static (int Low, int? High)? ParseCount(string text)
    {
        if (CountCell().Match(text) is not { Success: true } m || !int.TryParse(m.Groups[1].Value, out var low))
            return null;
        if (!m.Groups[2].Success) return (low, null);
        return int.TryParse(m.Groups[2].Value, out var high) && high >= low ? (low, high > low ? high : null) : null;
    }

    [GeneratedRegex(@"^\s*(\d+)\s*(?:[-–]\s*(\d+))?\s*[?+]?\s*$")]
    private static partial Regex CountCell();
    public sealed record Wave(string Pocket, string Title, List<Row> Rows);
    public sealed record Plan(string Title, string Url, List<Wave> Waves, string? Ewar, string? Blitz)
    {
        internal int? Level { get; init; }
        internal string? Faction { get; init; }
    }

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
                // Counts are often ranges ("2-3", "0-1"): kept, with the middle as the expected count
                if (positional.Count >= 3)
                {
                    var countText = positional[1];
                    var count = ParseCount(countText);
                    current.Rows.Add(new Row(positional[0], count?.Low, positional[2], Named("trigger"), Named("ewar"),
                        Named("note"), count?.High, countText.EndsWith('?') || countText.EndsWith('+') ? countText[^1..] : null));
                }
            }
        }
        string? Field(string name) => Regex.Match(wikitext, $@"\|\s*{name}\s*=\s*([^\n|]*)") is { Success: true } m && m.Groups[1].Value.Trim() is { Length: > 0 } v ? v : null;
        var blitz = Regex.Match(wikitext, @"'''Blitz:\s*(.+?)'''") is { Success: true } b ? b.Groups[1].Value.Trim() : null;
        return new Plan(title, "https://wiki.eveuniversity.org/" + Uri.EscapeDataString(title.Replace(' ', '_')),
            waves.Where(w => w.Rows.Count > 0).ToList(), Field("EWAR"), blitz)
        {
            Level = int.TryParse(Field("Level"), out var level) ? level : null,
            Faction = Field("Faction") ?? (string.Join(", ", new[] { Field("Faction1"), Field("Faction2"), Field("Faction3") }
                .OfType<string>()) is { Length: > 0 } factions ? factions : null)
        };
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

    /// <summary>
    /// The NPCs a table row can be (averaged when the spawn picks one of several). Structures and sentries
    /// the wiki names without their faction ("Stasis Tower") resolve through the mission's factions.
    /// </summary>
    internal static List<NpcInfo> Resolve(string name, NpcCatalog catalog, IReadOnlyCollection<string>? factions = null)
        => Variants(name).SelectMany(v => catalog.Resolve(v, factions)).Distinct().ToList();

    private static List<string> Args(string template)
    {
        var inner = template.Trim().TrimStart('{').TrimEnd('}');
        var parts = inner.Split('|').Skip(1).Select(p => p.Trim()).ToList();
        return parts;
    }

    [GeneratedRegex(@"^={2,4}\s*(.+?)\s*={2,4}$")]
    private static partial Regex Heading();

    /// <param name="npcs">The NPC catalog (the engine's own); null = the registered one.</param>
    internal static async Task<object> AnalyzeAsync(Plan plan, DogmaService dogma, SdeService sdeService, CharacterDataService me, Auth.StoredCharacter who, CancellationToken ct,
        NpcCatalogStore? npcs = null)
    {
        var catalog = await Task.Run(() => (npcs ?? NpcCatalogStore.Shared).Catalog, ct) ?? throw new InvalidOperationException("The NPC catalog needs CCP's static data (first start downloads it).");
        var prepare = await new FitAnalysisService(dogma, sdeService, me).PrepareAsync(
            new FitAnalysisRequest("current", "mine", Character: who.CharacterId.ToString()), requireLogin: true, ct);
        var fit = await prepare("current");
        var stats = FitStats.Compute(fit.BuildChosen(fit.Fit), null);
        var myMix = stats.Damage.ByTypeDps.Shares() ?? [0.25, 0.25, 0.25, 0.25];
        return AssessWaves(plan, catalog, Tank, stats.Damage.Dps, myMix);

        (double Ehp, double Reps) Tank(double[] weights)
        {
            ct.ThrowIfCancellationRequested();
            var tank = FitStats.Compute(fit.BuildChosen(fit.Fit, weights), weights).Tank;
            return (tank.Ehp, tank.ActiveRepEhpPerSecond);
        }
    }

    internal static object AssessWaves(Plan plan, NpcCatalog catalog, Func<double[], (double Ehp, double Reps)> tank,
        double myDps, double[] myMix)
    {
        var factions = NpcCatalog.FactionsIn(plan.Title);
        var missionDamage = new double[4];
        var waves = plan.Waves.Select(w =>
        {
            var rows = w.Rows.Select(row =>
            {
                var variants = Variants(row.Name).Select(name => catalog.Resolve(name, factions)).ToList();
                var infos = variants.SelectMany(v => v).Distinct().ToList();
                return (Row: row, Infos: infos, Info: infos.FirstOrDefault(), StatsMissing: variants.Any(v => v.Count == 0));
            }).ToList();
            var partial = rows.Any(x => x.Row.Expected is null || x.Row.CountQualifier is not null || (x.StatsMissing && x.Row.Expected > 0));
            // Paper damage, averaging variants and count ranges.
            var damage = Enumerable.Range(0, 4).Select(i => rows.Sum(x =>
                x.Infos.Count == 0 ? 0 : x.Infos.Average(npc => npc.Damage[i]) * (x.Row.Expected ?? 0))).ToArray();
            for (var i = 0; i < damage.Length; i++) missionDamage[i] += damage[i];
            var incoming = damage.Sum();
            var (ehp, reps) = partial ? (0d, 0d) : tank(Weights(damage));
            var clearS = myDps > 0 ? rows.Sum(x => (x.Infos.Count == 0 ? 0 : x.Infos.Average(i => i.Ehp(myMix))) * (x.Row.Expected ?? 0)) / myDps
                : double.PositiveInfinity;
            var tankS = incoming - reps > 1 ? ehp / (incoming - reps) : double.PositiveInfinity;
            var ewar = rows.Where(x => x.Info is { } i && i.Ewar.Length > 0 || x.Row.Ewar is not null)
                .Select(x => $"{x.Row.CountText}× {x.Row.Name} ({x.Row.Ewar ?? x.Info!.Ewar})").Distinct().ToList();
            // Kill order: tackle and ewar first, then damage per effective HP, the trigger last
            var order = rows.Where(x => x.Info is not null)
                .OrderBy(x => x.Row.Trigger is not null ? 1 : 0)
                .ThenByDescending(x => (x.Info!.Scram ? 1000 : 0) + (x.Info.Web ? 300 : 0) + (x.Info.Neut ? 200 : 0) + (x.Info.Jam ? 150 : 0)
                                       + x.Info.Dps / Math.Max(1, x.Info.Ehp(myMix)) * 1000)
                .Select(x => x.Row.Name).Distinct().ToList();
            var verdict = partial ? null : double.IsInfinity(tankS) ? "your repairs hold"
                : tankS > 1.5 * clearS ? "comfortable"
                : tankS > clearS ? "tight: watch your armor"
                : "dangerous: your tank breaks before the wave dies (pull range, take groups one at a time, or overheat)";
            return new
            {
                pocket = w.Pocket, wave = w.Title, partial,
                npcs = rows.Select(x => $"{x.Row.CountText}× {x.Row.Name}{(x.Row.Trigger is { } t ? $" [trigger: {t}]" : "")}{(x.StatsMissing ? " (missing stats)" : "")}").ToList(),
                incoming_dps_paper = partial ? (double?)null : Math.Round(incoming),
                clear_s = partial || double.IsInfinity(clearS) ? (double?)null : Math.Round(clearS),
                tank_lasts_s = partial || double.IsInfinity(tankS) ? (double?)null : Math.Round(tankS),
                verdict, ewar = ewar.Count > 0 ? ewar : null, kill_order = order.Take(5).ToList(),
                trigger = w.Rows.Where(x => x.Trigger is not null).Select(x => $"{x.Name}: {x.Trigger}").FirstOrDefault(),
                Danger = double.IsInfinity(tankS) ? 0 : clearS / tankS
            };
        }).ToList();

        var planPartial = waves.Any(w => w.partial);
        var worst = waves.OrderByDescending(w => w.Danger).First();
        var weights = Weights(missionDamage);
        var (ehp, reps) = planPartial ? (0d, 0d) : tank(weights);
        return new
        {
            mission = plan.Title, source = plan.Url, blitz = plan.Blitz, ewar = plan.Ewar, partial = planPartial,
            your_fit = new { ehp_vs_this_mission = planPartial ? (double?)null : Math.Round(ehp), repairs_ehp_per_s = planPartial ? (double?)null : Math.Round(reps), dps = Math.Round(myDps) },
            enemy_damage_mix = planPartial ? null : new { em = Math.Round(weights[0], 3), thermal = Math.Round(weights[1], 3), kinetic = Math.Round(weights[2], 3), explosive = Math.Round(weights[3], 3) },
            waves = waves.Select(w => new { w.pocket, w.wave, w.partial, w.npcs, w.incoming_dps_paper, w.clear_s, w.tank_lasts_s, w.verdict, w.ewar, w.kill_order, w.trigger }),
            most_likely_trouble = planPartial ? null
                : waves.All(w => w.verdict == "your repairs hold") ? "Your repairs hold in every wave."
                : worst.verdict == "comfortable" && worst.tank_lasts_s is { } tankSeconds && worst.clear_s is { } clearSeconds
                    ? $"No wave looks dangerous on paper. The tightest is {worst.wave} (tank about {tankSeconds} s against {clearSeconds} s to clear it)."
                    : $"{worst.wave} ({worst.pocket}): {worst.verdict}.",
            note = "Estimates assume all ships fire and hit fully. Spawn ranges use their midpoint. Source: EVE University (CC BY-SA)."
        };

        static double[] Weights(double[] damage)
        {
            var total = damage.Sum();
            return total > 0 ? damage.Select(d => d / total).ToArray() : [0.25, 0.25, 0.25, 0.25];
        }
    }
}
