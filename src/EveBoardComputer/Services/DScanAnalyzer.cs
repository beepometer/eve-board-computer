using EveBoardComputer.Sde;

namespace EveBoardComputer.Services;

/// <summary>The overall read of a scan, most urgent first.</summary>
public enum DScanVerdict { NoShips, Capitals, Bubbles, FleetSized, Cloaky, Quiet }

public sealed record DScanThreat(string Threat, int Count, List<string> Types);

public sealed record DScanClass(string Class, int Count, List<string> Types);

/// <summary>A d-scan analyzed: ships by class, threats, what is on grid, structures, and the overall read.</summary>
public sealed record DScanReport(DScanVerdict Verdict, string Read, int Ships, int ShipsOnGrid, List<DScanThreat> Threats, List<DScanClass> ByClass,
    int PilotNamedShips, List<string> Structures, double? NearestShipAu, List<string>? UnknownTypes)
{
    /// <summary>Capitals, bubbles, a fleet or hot-drop capable ships: worth saying right away.</summary>
    public bool Urgent => Verdict is DScanVerdict.Capitals or DScanVerdict.Bubbles or DScanVerdict.FleetSized or DScanVerdict.Cloaky;
}

/// <summary>D-scan analysis (ship classes, threats, tackle, capitals, probes, bubbles); shared by eve_dscan and the clipboard intel.</summary>
public static class DScanAnalyzer
{
    private static readonly Dictionary<string, string> ThreatGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Interdictor"] = "bubbles (interdictor)",
        ["Heavy Interdiction Cruiser"] = "bubbles/point (HIC)",
        ["Mobile Warp Disruptor"] = "warp bubble deployed",
        ["Force Recon Ship"] = "cloaky recon (cyno/neuts/jams)",
        ["Combat Recon Ship"] = "recon (neuts/jams/webs)",
        ["Stealth Bomber"] = "bombers",
        ["Covert Ops"] = "covert scanner (probes)",
        ["Black Ops"] = "black ops (cloaky hot-drop)",
        ["Scanner Probe"] = "probes out: someone is scanning",
        ["Interceptor"] = "fast tackle",
        ["Electronic Attack Ship"] = "EWAR frigates",
        ["Dreadnought"] = "CAPITALS", ["Carrier"] = "CAPITALS", ["Force Auxiliary"] = "CAPITALS",
        ["Supercarrier"] = "SUPERCAPITALS", ["Titan"] = "SUPERCAPITALS", ["Lancer Dreadnought"] = "CAPITALS",
        ["Strategic Cruiser"] = "T3 cruisers",
        ["Command Ship"] = "command ships (fleet boosts)",
        ["Logistics"] = "logistics (organized fleet)",
    };

    /// <exception cref="ArgumentException">No d-scan line could be read.</exception>
    public static DScanReport Analyze(string scan, SdeLite sde)
    {
        var entries = DScanParser.Parse(scan).Select(e =>
        {
            long? typeId = sde.TypeByName.TryGetValue(e.Type, out var tid) ? tid : null;
            var group = typeId is { } t && sde.Types.TryGetValue(t, out var ty) ? sde.Groups.GetValueOrDefault(ty.GroupId) : null;
            return (e.Name, e.Type, TypeId: typeId, Group: group?.Name ?? "", Category: group?.CategoryId ?? 0, DistanceKm: e.Km);
        }).ToList();
        if (entries.Count == 0)
            throw new ArgumentException("Could not read any d-scan lines (expected tab-separated columns).");

        var ships = entries.Where(e => e.Category == 6).ToList();
        const double au = DScanParser.KmPerAu;
        var onGrid = ships.Where(e => e.DistanceKm is < 1_000_000).ToList(); // ~ within 0.007 AU
        var threats = entries.Where(e => ThreatGroups.ContainsKey(e.Group))
            .GroupBy(e => ThreatGroups[e.Group]).Select(g => new DScanThreat(g.Key, g.Count(), g.Select(x => x.Type).Distinct().Take(5).ToList()))
            .OrderByDescending(t => t.Count).ToList();

        var verdict = ships.Count == 0 ? DScanVerdict.NoShips
            : threats.Any(t => t.Threat.Contains("CAPITAL")) ? DScanVerdict.Capitals
            : threats.Any(t => t.Threat.Contains("bubble")) ? DScanVerdict.Bubbles
            : ships.Count >= 15 ? DScanVerdict.FleetSized
            : threats.Any(t => t.Threat.Contains("cloaky") || t.Threat.Contains("black ops")) ? DScanVerdict.Cloaky
            : DScanVerdict.Quiet;
        var read = verdict switch
        {
            DScanVerdict.NoShips => "No ships on scan.",
            DScanVerdict.Capitals => "Capitals on scan: leave or dock unless you are part of it.",
            DScanVerdict.Bubbles => "Bubbles/interdictors on scan: likely a camp; do not warp to gates in line.",
            DScanVerdict.FleetSized => $"Fleet-sized presence ({ships.Count} ships).",
            DScanVerdict.Cloaky => "Cloaky/hot-drop capable ships present.",
            _ => $"{ships.Count} ships, no obvious tackle or capitals."
        };

        return new DScanReport(
            verdict,
            read,
            ships.Count,
            onGrid.Count,
            threats,
            ships.GroupBy(e => e.Group).Select(g => new DScanClass(g.Key, g.Count(), g.GroupBy(x => x.Type).OrderByDescending(x => x.Count()).Take(4).Select(x => $"{x.Key} x{x.Count()}").ToList()))
                .OrderByDescending(g => g.Count).ToList(),
            ships.Count(s => !s.Name.Equals(s.Type, StringComparison.OrdinalIgnoreCase)),
            entries.Where(e => e.Category is 65 or 23 or 40).GroupBy(e => e.Type).Select(g => $"{g.Key} x{g.Count()}").ToList(),
            ships.Where(s => s.DistanceKm is not null).Select(s => (double?)Math.Round(s.DistanceKm!.Value / au, 2)).DefaultIfEmpty(null).Min(),
            entries.Where(e => e.TypeId is null).Select(e => e.Type).Distinct().Take(10).ToList() is { Count: > 0 } u ? u : null);
    }
}
