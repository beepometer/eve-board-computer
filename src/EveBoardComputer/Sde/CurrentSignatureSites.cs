namespace EveBoardComputer.Sde;

internal static class CurrentSignatureSites
{
    private const string PatchNotes = "https://www.eveonline.com/news/view/patch-notes-version-24-02";
    private const string Objectives = "https://sde.evetech.net/tranquility/latest/militaryCampaignObjectives/";
    private const string DrifterObjective = Objectives + "4295039b-33a9-4b93-8875-b22cf0418fbd.json";
    private const string RogueObjective = Objectives + "e1d2e1c4-dcff-4477-b663-62eeceb40c4a.json";
    private const string Dungeons = "https://sde.evetech.net/tranquility/latest/dungeons/";
    private const string Preview = "https://www.eveonline.com/news/view/fractured-skies-in-focus";

    // Fractured Skies campaign objectives give the site names and specify relic analyzers for both caches.
    internal static readonly IReadOnlyList<WormholeData.Site> All =
    [
        new("Collapsed Drifter Cache", "Relic Site", null, null, [7, 8, 1, 2, 3], DrifterObjective),
        new("Rogue Fabricated Cache", "Relic Site", null, null, [7, 8, 1, 2, 3], RogueObjective,
            ["Fabricated Rogue Cache", "Fabricated Drone Cache"]),
        new("Ambushed Imperial Expedition", "Combat Site", null, null, [7, 8], Dungeons + "14571.json", ["Ambushed Expedition"]),
        new("Ambushed Republic Expedition", "Combat Site", null, null, [7, 8], Dungeons + "14574.json", ["Ambushed Expedition"]),
        new("Ambushed State Expedition", "Combat Site", null, null, [7, 8], Dungeons + "14572.json", ["Ambushed Expedition"]),
        new("Ambushed Federation Expedition", "Combat Site", null, null, [7, 8], Dungeons + "14573.json", ["Ambushed Expedition"]),
        new("SARO Surveillance Outpost", "Data Site", null, null, [7, 8], DrifterObjective, ["SARO Black Site"]),
        new("SARO Lockup", "Combat Site", null, null, [7, 8], PatchNotes, ["SARO Black Site"]),
        new("SARO Ore Holding", "Ore Site", null, null, [7, 8], Dungeons + "14604.json", ["SARO Black Site"]),
        new("Infested Research Facility", "Combat Site", null, null, [], Dungeons + "14618.json"),
        new("Phased Field", "Ore Site", null, null, [7, 9], Preview, ["Phased Fields", "Phased Asteroid Field"])
    ];
}
