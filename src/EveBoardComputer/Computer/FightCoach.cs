using EveBoardComputer.Sde;

namespace EveBoardComputer.Computer;

/// <summary>
/// Summarizes logged incoming damage by NPC faction for Fights.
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

    public static string? FactionOf(string attacker, SdeLite? sde = null)
        => sde?.AbyssFactionByName.GetValueOrDefault(attacker)
            ?? Factions.FirstOrDefault(f => f.Words.Any(w => attacker.Contains(w, StringComparison.OrdinalIgnoreCase))).Faction;

    internal static string? IncomingFaction(IEnumerable<FightState.Attacker> attackers, SdeLite? sde)
    {
        var byFaction = attackers.GroupBy(a => a.Player ? null : FactionOf(a.Name, sde))
            .Select(g => (Faction: g.Key, Damage: g.Sum(a => a.Damage))).ToList();
        var total = byFaction.Sum(f => f.Damage);
        var top = byFaction.Where(f => f.Faction is not null).OrderByDescending(f => f.Damage).FirstOrDefault();
        if (total == 0 || top.Faction is not { } faction || top.Damage < 0.4 * total) return null;
        var profile = Deals.TryGetValue(faction, out var damage) ? $" ({damage})" : "";
        return $"{top.Damage / (double)total:P0} from {faction}{profile}";
    }
}
