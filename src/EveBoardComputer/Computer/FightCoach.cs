using EveBoardComputer.Logs;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Computer;

/// <summary>
/// Summarizes incoming damage by faction and the quality of logged hits.
/// </summary>
public static class FightCoach
{
    /// <summary>NPC name fragments → pirate/empire faction (the name eve_fit_stats' enemy= accepts).</summary>
    private static readonly (string[] Words, string Faction)[] Factions =
    [
        (["Guristas", "Pithi", "Pithum", "Pithior", "Pith ", "Dread Guristas"], "Guristas"),
        (["Serpentis", "Coreli", "Corelum", "Corelior", "Core ", "Shadow Serpentis"], "Serpentis"),
        (["Blood", "Corpii", "Corpum", "Corpior", "Corpus", "Dark Blood"], "Blood Raiders"),
        (["Sansha", "Centii", "Centum", "Centior", "Centus", "True Sansha"], "Sansha"),
        (["Angel", "Gistii", "Gistum", "Gistior", "Gist ", "Domination"], "Angel Cartel"),
        (["Mordu"], "Mordu's Legion"),
        (["Amarr", "Imperial"], "Amarr"),
        (["Caldari", "State "], "Caldari"),
        (["Gallente", "Federation"], "Gallente"),
        (["Minmatar", "Republic"], "Minmatar"),
    ];

    private static readonly Dictionary<string, string> Deals = new()
    {
        ["Guristas"] = "kinetic and thermal", ["Serpentis"] = "kinetic and thermal", ["Blood Raiders"] = "EM and thermal",
        ["Sansha"] = "EM and thermal", ["Angel Cartel"] = "explosive and kinetic", ["Mordu's Legion"] = "kinetic and thermal",
        ["Amarr"] = "EM and thermal", ["Caldari"] = "kinetic and thermal", ["Gallente"] = "thermal and kinetic", ["Minmatar"] = "explosive and kinetic"
    };

    private static readonly HashSet<string> WeakHits = new(StringComparer.OrdinalIgnoreCase) { "Glances Off", "Grazes", "Barely Scratches", "Lightly Hits" };
    private static readonly HashSet<string> GoodHits = new(StringComparer.OrdinalIgnoreCase) { "Wrecks", "Smashes", "Penetrates", "Hits", "Excellent" };

    public static string? FactionOf(string attacker, SdeLite? sde = null)
        => sde?.AbyssFactionByName.GetValueOrDefault(attacker)
            ?? Factions.FirstOrDefault(f => f.Words.Any(w => attacker.Contains(w, StringComparison.OrdinalIgnoreCase))).Faction;

    public static string? DamageOf(string faction) => Deals.GetValueOrDefault(faction);

    public sealed record Review(
        List<(string Faction, long Damage, double Share)> IncomingByFaction,
        string? TankAgainst,
        double? WeakHitShare,
        double? MissShare,
        List<string> Findings);

    public static Review Analyze(GamelogAnalyzer.Summary s, SdeLite? sde = null)
    {
        var byFaction = s.DamageTaken.ByCounterparty
            .GroupBy(kv => FactionOf(kv.Key, sde) ?? "players or other")
            .Select(g => (Faction: g.Key, Damage: g.Sum(kv => kv.Value)))
            .OrderByDescending(f => f.Damage).ToList();
        var total = Math.Max(1, byFaction.Sum(f => f.Damage));
        var incoming = byFaction.Select(f => (f.Faction, f.Damage, Math.Round(100.0 * f.Damage / total, 1))).ToList();
        var top = incoming.FirstOrDefault(f => Deals.ContainsKey(f.Faction));

        var quality = s.DamageDealt.HitQuality;
        var graded = quality.Where(q => WeakHits.Contains(q.Key) || GoodHits.Contains(q.Key)).Sum(q => q.Value);
        double? weak = graded >= 10 ? Math.Round(100.0 * quality.Where(q => WeakHits.Contains(q.Key)).Sum(q => q.Value) / graded, 1) : null;
        var shots = s.DamageDealt.Hits + s.DamageDealt.Misses;
        double? misses = shots >= 10 ? Math.Round(100.0 * s.DamageDealt.Misses / shots, 1) : null;

        var findings = new List<string>();
        if (top.Faction is not null && top.Item3 >= 40)
            findings.Add($"{top.Item3:0}% of incoming damage came from {top.Faction} ({Deals[top.Faction]} damage profile).");
        if (weak is >= 35)
            findings.Add($"{weak:0}% of hits glanced or grazed.");
        if (misses is >= 25)
            findings.Add($"{misses:0}% of shots missed.");
        return new Review(incoming, top.Faction, weak, misses, findings);
    }

    /// <summary>One short spoken line for a session report, or null.</summary>
    public static string? Spoken(Review r)
    {
        var parts = new List<string>();
        if (r.TankAgainst is { } f && r.IncomingByFaction.FirstOrDefault().Share >= 40)
            parts.Add($"Mostly {f}: {Deals[f]} damage");
        if (r.WeakHitShare is >= 35)
            parts.Add($"{r.WeakHitShare:0} percent of your hits were glancing");
        return parts.Count == 0 ? null : string.Join(". ", parts) + ".";
    }
}
