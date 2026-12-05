using System.IO.Compression;
using System.Text.Json;
using EveBoardComputer.Sde;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests;

/// <summary>A tiny sde.zip with a handful of records, for tests that need static data without CCP's 100 MB export.</summary>
public sealed class FakeSde : IDisposable
{
    public string Folder { get; } = Path.Combine(Path.GetTempPath(), "evebc-fakesde-" + Guid.NewGuid().ToString("N"));
    public SdeService Service { get; }
    public SdeTables Tables { get; }

    public FakeSde(double tamaSecurity = 0.3)
    {
        DataPathOptions.CreatePrivateDirectory(Folder);
        var zipPath = Path.Combine(Folder, "sde.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            foreach (var (table, rows) in Data(tamaSecurity))
            {
                var entry = zip.CreateEntry(table + ".jsonl");
                using var w = new StreamWriter(entry.Open());
                foreach (var row in rows)
                    w.WriteLine(JsonSerializer.Serialize(row));
            }
        Service = new SdeService(new SdeOptions { Path = Folder }, NullLogger<SdeService>.Instance);
        Tables = new SdeTables(Service);
    }

    public void Dispose()
    {
        try { Directory.Delete(Folder, recursive: true); } catch (IOException) { }
    }

    private static Dictionary<string, object> En(string text) => new() { ["en"] = text, ["de"] = text };

    private static IEnumerable<(string, object[])> Data(double tamaSecurity)
    {
        yield return ("_sde", [new { buildNumber = 1 }]);
        // The Lite loader opens these tables even when the fixture has no rows for them.
        foreach (var table in new[] { "cloneGrades", "npcCorporationDivisions", "agentTypes", "typeLists",
                     "dungeons", "missions", "typeMaterials", "blueprints", "certificates", "masteries", "npcCharacters" })
            yield return (table, []);

        yield return ("mapRegions", [
            new Dictionary<string, object> { ["_key"] = 10000002, ["name"] = En("The Forge"), ["description"] = En("Caldari heartland"), ["constellationIDs"] = new[] { 20000020 } },
            new Dictionary<string, object> { ["_key"] = 10000043, ["name"] = En("Domain"), ["constellationIDs"] = new[] { 20000322 } }]);
        yield return ("mapConstellations", [
            new Dictionary<string, object> { ["_key"] = 20000020, ["name"] = En("Kimotoro"), ["regionID"] = 10000002, ["solarSystemIDs"] = new[] { 30000142 } }]);
        yield return ("mapSolarSystems", [
            new Dictionary<string, object> { ["_key"] = 30000142, ["name"] = En("Jita"), ["constellationID"] = 20000020, ["regionID"] = 10000002, ["securityStatus"] = 0.945913, ["securityClass"] = "B", ["starID"] = 40009076, ["planetIDs"] = new[] { 40009077 }, ["stargateIDs"] = new[] { 50001248 } },
            new Dictionary<string, object> { ["_key"] = 30002813, ["name"] = En("Tama"), ["constellationID"] = 20000020, ["regionID"] = 10000002, ["securityStatus"] = tamaSecurity, ["planetIDs"] = Array.Empty<int>() }]);
        yield return ("mapStars", [
            new Dictionary<string, object> { ["_key"] = 40009076, ["solarSystemID"] = 30000142, ["typeID"] = 45041, ["radius"] = 63350000, ["statistics"] = new Dictionary<string, object> { ["spectralClass"] = "K7 V", ["temperature"] = 3500.0 } }]);
        yield return ("mapPlanets", [
            new Dictionary<string, object> { ["_key"] = 40009077, ["solarSystemID"] = 30000142, ["celestialIndex"] = 4, ["typeID"] = 11, ["moonIDs"] = new[] { 40009081 }, ["asteroidBeltIDs"] = Array.Empty<int>() }]);
        yield return ("mapMoons", [
            new Dictionary<string, object> { ["_key"] = 40009081, ["solarSystemID"] = 30000142, ["celestialIndex"] = 4, ["orbitIndex"] = 4 }]);
        yield return ("mapStargates", [
            new Dictionary<string, object> { ["_key"] = 50001248, ["solarSystemID"] = 30000142, ["typeID"] = 29635, ["destination"] = new Dictionary<string, object> { ["solarSystemID"] = 30002813, ["stargateID"] = 50001249 } }]);
        yield return ("npcStations", [
            new Dictionary<string, object> { ["_key"] = 60003760, ["solarSystemID"] = 30000142, ["celestialIndex"] = 4, ["orbitIndex"] = 4, ["orbitID"] = 40009081, ["ownerID"] = 1000035, ["operationID"] = 26, ["typeID"] = 1529, ["useOperationName"] = true, ["reprocessingEfficiency"] = 0.5 }]);
        yield return ("npcCorporations", [
            new Dictionary<string, object> { ["_key"] = 1000035, ["name"] = En("Caldari Navy") }]);
        yield return ("stationOperations", [
            new Dictionary<string, object> { ["_key"] = 26, ["operationName"] = En("Assembly Plant"), ["services"] = new[] { 1 } }]);
        yield return ("stationServices", [
            new Dictionary<string, object> { ["_key"] = 1, ["serviceName"] = En("Bounty Missions") }]);
        yield return ("types", [
            new Dictionary<string, object> { ["_key"] = 34, ["name"] = En("Tritanium"), ["description"] = En("The main building block in space structures."), ["groupID"] = 18, ["published"] = true, ["volume"] = 0.01, ["portionSize"] = 1 },
            new Dictionary<string, object> { ["_key"] = 587, ["name"] = En("Rifter"), ["groupID"] = 25, ["published"] = true, ["mass"] = 1067000.0, ["volume"] = 27289.0 },
            new Dictionary<string, object> { ["_key"] = 3393, ["name"] = En("Repair Systems"), ["groupID"] = 269, ["published"] = true },
            new Dictionary<string, object> { ["_key"] = 13283, ["name"] = En("Limited Ocular Filter"), ["groupID"] = 175, ["published"] = true }]);
        yield return ("typeDogma", [
            new Dictionary<string, object> { ["_key"] = 587, ["dogmaAttributes"] = new[] { new { attributeID = 9, value = 350.0 } }, ["dogmaEffects"] = new[] { new { effectID = 5779, isDefault = false } } }]);
        yield return ("groups", [
            new Dictionary<string, object> { ["_key"] = 18, ["name"] = En("Mineral"), ["categoryID"] = 4, ["published"] = true },
            new Dictionary<string, object> { ["_key"] = 25, ["name"] = En("Frigate"), ["categoryID"] = 6, ["published"] = true }]);
        yield return ("categories", [
            new Dictionary<string, object> { ["_key"] = 4, ["name"] = En("Material"), ["published"] = true },
            new Dictionary<string, object> { ["_key"] = 6, ["name"] = En("Ship"), ["published"] = true }]);
        yield return ("factions", [
            new Dictionary<string, object> { ["_key"] = 500001, ["name"] = En("Caldari State"), ["description"] = En("The Caldari State"), ["corporationID"] = 1000035, ["uniqueName"] = true },
            new Dictionary<string, object> { ["_key"] = 500003, ["name"] = En("Amarr Empire"), ["description"] = En("The Amarr Empire") }]);
        yield return ("races", [
            new Dictionary<string, object> { ["_key"] = 4, ["name"] = En("Amarr"), ["description"] = En("Holy") }]);
        yield return ("bloodlines", [
            new Dictionary<string, object> { ["_key"] = 5, ["name"] = En("Amarr"), ["raceID"] = 4, ["corporationID"] = 1000066, ["charisma"] = 3, ["intelligence"] = 7, ["memory"] = 6, ["perception"] = 4, ["willpower"] = 10 }]);
        yield return ("ancestries", [
            new Dictionary<string, object> { ["_key"] = 1, ["name"] = En("Liberal Holders"), ["bloodlineID"] = 5, ["shortDescription"] = "Progressive" }]);
    }
}
