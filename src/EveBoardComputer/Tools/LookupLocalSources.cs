using System.IO.Compression;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Services.Abyss;

namespace EveBoardComputer.Tools;

internal static class LookupLocalSources
{
    private const string SdeUrl = "https://sde.evetech.net/tranquility/latest/";
    private const string WormholesUrl = "https://github.com/wormholesystems/wormholesystems/tree/main/data/static";
    private const string AbyssUrl = "https://wiki.eveuniversity.org/Abyssal_Deadspace";

    internal static IEnumerable<LookupExcerpt> Items(LookupQuery query, SdeLite sde, DogmaData? dogma, IReadOnlyList<FitItemResolver.Match> items)
    {
        // Charge group, size and capacity are base attributes. This comparison needs no fitted hull or pilot skills.
        var charges = items.Where(i => sde.Groups.GetValueOrDefault(sde.Types[i.Id].GroupId)?.CategoryId == 8).ToArray();
        var engine = charges.Length > 0 && dogma is not null ? new FitEngine(dogma, sde, 0) : null;
        foreach (var hit in items)
        {
            var type = sde.Types[hit.Id];
            var facts = new List<string> { sde.Groups.GetValueOrDefault(type.GroupId)?.Name ?? "Item" };
            if (hit.Renamed || hit.Converted) facts.Add("current name: " + hit.Name);
            if (type.Volume is { } volume) facts.Add($"volume {volume} m³");
            if (type.PackagedVolume is { } packaged) facts.Add($"packaged {packaged} m³");
            if (sde.PortionSizes.TryGetValue(hit.Id, out var portion) && portion > 1) facts.Add($"portion {portion} units");
            if ((sde.PortionSizes.GetValueOrDefault(hit.Id) > 1 || query.Has("reprocess", "reprocessing", "refine", "refining", "materials"))
                && sde.TypeMaterials.TryGetValue(hit.Id, out var materials))
                facts.Add("full-yield materials per portion: " + string.Join(", ", materials.Select(m => $"{m.Quantity} {sde.TypeName(m.TypeId)}")));
            if (FitParser.SlotOf(dogma, hit.Id) is { } slot) facts.Add("fits " + slot);
            if (dogma?.TypeAttributes.GetValueOrDefault(hit.Id) is { } attrs)
            {
                foreach (var (id, label) in Attributes)
                    if (attrs.TryGetValue(id, out var value)) facts.Add($"{label} {value}");
                var groups = FitCharges.ChargeGroups.Where(attrs.ContainsKey)
                    .Select(id => sde.Groups.GetValueOrDefault((long)attrs[id])?.Name).OfType<string>();
                if (groups.Any()) facts.Add("charge groups: " + string.Join(", ", groups));
                if (attrs.TryGetValue(128, out var size) && size is >= 1 and <= 4)
                    facts.Add("charge size: " + new[] { "small", "medium", "large", "extra large" }[(int)size - 1]);
            }
            if (engine is not null && sde.Groups.GetValueOrDefault(type.GroupId)?.CategoryId == 7)
            {
                var module = engine.Make(hit.Id, ItemKind.Module);
                foreach (var charge in charges)
                {
                    bool fits = FitCharges.Compatible(engine, module, engine.Make(charge.Id, ItemKind.Charge));
                    facts.Add($"{charge.Name}: {(fits ? "compatible" : "incompatible")} charge");
                }
            }
            if (query.Has("skill", "skills", "train", "training", "queue") && sde.Requirements.TryGetValue(hit.Id, out var required))
                facts.Add("prerequisites: " + string.Join(", ", required.Select(r => $"{sde.TypeName(r.SkillId)} {r.Level}")));
            yield return new("CCP item catalog", hit.Name, $"https://everef.net/types/{hit.Id}",
                string.Join("; ", facts), version: sde.Build.ToString());
        }
    }

    private static readonly (int Id, string Label)[] Attributes =
    [
        (14, "high slots"), (13, "mid slots"), (12, "low slots"), (1137, "rig slots"),
        (38, "capacity (m³)"), (48, "CPU output (tf)"), (11, "power output (MW)"),
        (50, "CPU use (tf)"), (30, "power use (MW)"), (114, "EM damage"), (118, "thermal damage"),
        (117, "kinetic damage"), (116, "explosive damage")
    ];

    internal static IEnumerable<LookupExcerpt> Missions(LookupQuery query, SdeLite sde, KeyValuePair<long, SdeMission>[] matches, bool explicitMission)
    {
        foreach (var (id, mission) in matches.DistinctBy(m => (m.Value.Name, m.Value.DungeonId, m.Value.FactionId)).Take(8))
        {
            var dungeon = mission.DungeonId is { } d ? sde.Dungeons.GetValueOrDefault(d) : null;
            var rule = AdvisorTools.ShipRule(sde, dungeon);
            var text = mission.Kind + ". " + (rule is null ? "" : "Ships allowed: " + rule + ". ")
                + (mission.CourierTypeId is { } cargo ? $"Cargo: {mission.CourierQuantity} {sde.TypeName(cargo)}. " : "")
                + (mission.RewardTypeId is { } reward ? $"Reward: {mission.RewardQuantity} {sde.TypeName(reward)}. " : "")
                + (dungeon?.Description ?? mission.Briefing);
            yield return new("CCP mission data", mission.Name, SdeUrl + $"missions/{id}.json", text.Trim(), version: sde.Build.ToString());
        }
        if (explicitMission || query.Mission || matches.Length > 0)
            foreach (var enemy in AdvisorTools.MissionEnemies(query.Words))
                yield return new("Mission damage profiles", enemy.Name, UniversityWiki.Url("NPC damage types"),
                    $"Typical {enemy.Name} NPCs deal {enemy.Deals} and are weak to {enemy.Weak}.");
    }

    internal static IEnumerable<LookupExcerpt> Exploration(LookupQuery query, WormholeData? wh, SdeLite? sde)
    {
        foreach (var word in query.Words)
        {
            if (wh?.SystemsByName.GetValueOrDefault(word) is { } sys)
                yield return new("WormholeSystems", sys.Name, WormholesUrl, $"{wh.Area(sys.Class)}. Effect: {sys.Effect ?? "none"}. Statics: {string.Join(", ", sys.Statics)}.");
        }
        if (sde is not null && query.Exploration)
            foreach (var (id, hole) in sde.Wormholes.Where(w => query.Has(w.Value.Code)))
                yield return new("CCP wormhole data", hole.Code, SdeUrl + $"types/{id}.json",
                    $"Destination {NavTools.ClassName(hole.TargetClass)}. Nominal lifetime {hole.LifetimeHours} h, total mass {hole.TotalMass} kg, single jump {hole.JumpMass} kg.",
                    version: sde.Build.ToString());

        int source = Enumerable.Range(1, 6).FirstOrDefault(c => query.Has("c" + c));
        int destination = query.Has("highsec", "high sec") ? 7 : query.Has("lowsec", "low sec") ? 8 : query.Has("nullsec", "null sec") ? 9 : 0;
        if (wh is not null)
            foreach (var h in wh.Holes.Values.Where(h => query.Has(h.Code) || source > 0 && h.Static && h.Sources.Contains(source)
                && (destination == h.Destination || destination == 0 && query.Has("static", "statics"))).Take(10))
                yield return new("WormholeSystems", h.Code, WormholesUrl, $"{(h.Static ? "Static. " : "")}From {string.Join(", ", h.Sources.Select(wh.Area))} to {wh.Area(h.Destination)}. Nominal lifetime {h.LifetimeHours} h, total mass {h.TotalMass} kg, single jump {h.JumpMass} kg.");

        var sites = NavTools.SignatureSites(wh).Select(s => (Site: s, Named: query.Mentions(s.Name) || s.Aliases?.Any(query.Mentions) == true))
            .Where(s => s.Named || query.Exploration && s.Site.WormholeCode is null && (source == 0 || s.Site.SpawnAreas.Contains(source))
                && query.Mentions(s.Site.Category.Replace(" Site", "", StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(s => s.Named).ThenBy(s => s.Site.Name, StringComparer.Ordinal).Take(10);
        foreach (var (site, _) in sites)
            yield return new("Exploration sites", site.Name, site.Source ?? WormholesUrl,
                $"{site.Category}. Spawn areas: {string.Join(", ", site.SpawnAreas.Select(NavTools.ClassName))}.");
    }

    internal static LookupExcerpt AbyssRules()
    {
        var tiers = AbyssData.Tiers.Select((name, tier) => $"T{tier} {name}");
        var rules = AbyssTrace.All.Select(t => $"{t.Name} trace: {t.Filaments} matching filament(s) in the activating ship, " +
            $"1–{t.MaxShips} ship(s)" + (t.RequiresFleet ? ", activate for fleet (can be a fleet of one)" : ""));
        return new("Abyss entry rules", "Trace activation and time limit", AbyssUrl,
            string.Join(". ", rules) + $". Run timer {AbyssSimulation.Budget / 60} minutes. " + string.Join(", ", tiers) + ".");
    }

    internal static IEnumerable<LookupExcerpt> AbyssHulls(IReadOnlyList<FitItemResolver.Match> items, SdeLite sde, string zipPath)
    {
        var hulls = items.Where(i => sde.Groups.GetValueOrDefault(sde.Types[i.Id].GroupId)?.CategoryId == 6).ToArray();
        if (hulls.Length == 0) yield break;
        using var file = SdeService.OpenArchive(zipPath);
        if (FileStamp.OfOpenFile(file) != sde.Source) throw new SdeGenerationChangedException();
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        foreach (var hull in hulls)
        {
            var allowed = AbyssData.AllowedTraces(zip, hull.Id, sde.Types[hull.Id].GroupId);
            if (allowed.Count == 0)
                yield return new("CCP Abyss hull lists", hull.Name, "https://developers.eveonline.com/static-data",
                    $"{hull.Name} is ineligible for all Abyss traces.", version: sde.Build.ToString());
            foreach (var trace in AbyssTrace.All.Where(t => allowed.Contains(t.Name)))
                yield return new("CCP Abyss hull lists", hull.Name, SdeUrl + $"typeLists/{trace.HullList}.json",
                    $"{hull.Name} is eligible for the {trace.Name} trace.", version: sde.Build.ToString());
        }
    }
}
