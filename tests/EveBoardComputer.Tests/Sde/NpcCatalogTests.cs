using System.IO.Compression;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Tests.Sde;

/// <summary>The NPC catalog against CCP's static data (needs the SDE; skips otherwise).</summary>
public sealed class NpcCatalogTests
{
    private static readonly Lazy<NpcCatalog?> Catalog = new(() => File.Exists(TestData.SdeZip) ? NpcCatalog.Build(TestData.SdeZip) : null);

    [Fact]
    public void NewerCatalogCacheIsRebuiltForADifferentArchive()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var archive = Path.Combine(temp.FullName, "sde.zip");
            var cache = Path.Combine(temp.FullName, "npc-catalog.json.gz");

            void WriteArchive(string npcName)
            {
                File.Delete(archive);
                using var zip = ZipFile.Open(archive, ZipArchiveMode.Create);
                var tables = new Dictionary<string, string>
                {
                    ["groups"] = """{"_key":25,"categoryID":11,"name":{"en":"Pirates"}}""",
                    ["types"] = $$$"""{"_key":587,"groupID":25,"name":{"en":"{{{npcName}}}"}}""",
                    ["dogmaEffects"] = "",
                    ["typeDogma"] = """{"_key":587,"dogmaAttributes":[{"attributeID":9,"value":250}]}"""
                };
                foreach (var (table, row) in tables)
                {
                    using var writer = new StreamWriter(zip.CreateEntry(table + ".jsonl").Open());
                    writer.WriteLine(row);
                }
            }

            WriteArchive("First NPC");
            var first = NpcCatalog.Load(cache, archive);
            Assert.NotNull(first.Find("First NPC"));
            Assert.Equal(first.Built, NpcCatalog.Load(cache, archive).Built);

            WriteArchive("Replacement NPC");
            File.SetLastWriteTimeUtc(archive, File.GetLastWriteTimeUtc(cache).AddDays(-1));
            var replacement = NpcCatalog.Load(cache, archive);
            Assert.Null(replacement.Find("First NPC"));
            Assert.NotNull(replacement.Find("Replacement NPC"));
            Assert.Equal(replacement.Built, NpcCatalog.Load(cache, archive).Built);
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public async Task CombatLookupDoesNotWaitForColdCatalogBuild()
    {
        var buildStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishBuild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new NpcCatalog();
        var store = new NpcCatalogStore(() => typeof(NpcCatalogTests).Assembly.Location, () =>
        {
            buildStarted.SetResult();
            finishBuild.Task.GetAwaiter().GetResult();
            return catalog;
        });
        NpcCatalog? Ready() => store.Ready(load =>
        {
            _ = Task.Run(load);
            return true;
        });
        var fight = new FightState { Npcs = name => Ready()?.Find(name) };
        var time = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

        Assert.Null(Ready());
        try
        {
            await buildStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Run(() => fight.Feed($"[ {time:yyyy.MM.dd HH:mm:ss} ] (combat) 30 from Raider - Hits", time))
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(Ready());
        }
        finally { finishBuild.TrySetResult(); }
        Assert.Same(catalog, await Task.Run(() => store.Catalog).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(catalog, Ready());
    }

    [SdeFact]
    public void Breaker_FiresMissiles_ScramsAndWebs()
    {
        var n = Catalog.Value?.Find("Gistum Breaker") ?? throw TestData.NoData();
        Assert.True(n.Damage[3] > n.Damage[2] && n.Damage[2] > 0, "explosive/kinetic missiles");
        Assert.Equal(0, n.Damage[0]);
        Assert.True(n.Scram);
        Assert.True(n.Web);
        Assert.Equal(3500, n.Orbit);
        Assert.Equal(0.46, n.Resonance[0][0]); // shield EM
    }

    [SdeFact]
    public void Nullifier_Jams_AndEngraver_FiresLasers()
    {
        var c = Catalog.Value ?? throw TestData.NoData();
        Assert.True(c.Find("Pithum Nullifier")!.Jam);
        var engraver = c.Find("Corpum Arch Engraver")!;
        Assert.True(engraver.Damage[0] > 0 && engraver.Damage[1] > 0, "EM/thermal");
        Assert.False(engraver.Scram);
        Assert.True(engraver.Ehp([0.5, 0.5, 0, 0]) > engraver.Hp.Sum(), "resists make EHP larger than raw HP");
    }

    [SdeFact]
    public void FireCadence_IsKnownPerWeapon()
    {
        var c = Catalog.Value ?? throw TestData.NoData();
        var breaker = c.Find("Gistum Breaker")!;   // turrets every 5 s and missiles every 7.5 s
        Assert.Equal(5, breaker.TurretCycle);
        Assert.Equal(7.5, breaker.MissileCycle);
        Assert.False(string.IsNullOrEmpty(breaker.MissileName));
        Assert.Equal(7.5, breaker.CycleFor(breaker.MissileName));
        Assert.Equal(5, breaker.CycleFor(null));
        Assert.Equal(breaker.Dps, breaker.StreamDamage(true).Sum() + breaker.StreamDamage(false).Sum(), 1);
        Assert.Equal(225, breaker.CruiseSpeed);
        var herald = c.Find("Corpii Herald")!;
        Assert.Equal((2.5, 0.0), (herald.TurretCycle, herald.MissileCycle));
    }

    [SdeFact]
    public void MissionSentriesAndStructures_ResolveFromTheWikisShortNames()
    {
        var c = Catalog.Value ?? throw TestData.NoData();
        // Category 11 holds the mission sentries with their weapons
        var battery = c.Find("Sansha Light Missile Battery")!;
        Assert.True(battery.Dps > 0 && battery.MissileCycle == 20, $"{battery.Dps} dps every {battery.MissileCycle} s");
        Assert.True(c.Find("Angel Light Missile Battery") is { Dps: > 0 });
        Assert.Equal("Sansha Stasis Tower", Assert.Single(c.Resolve("Starbase Stasis Tower", ["Sansha"])).Name);
        Assert.True(c.Find("Sansha Stasis Tower")!.Web);
        Assert.Equal("Blood Heavy Missile Battery", Assert.Single(c.Resolve("Heavy Missile Launcher Battery", ["Blood"])).Name);
        Assert.Equal("Tower Sentry Bloodraider I", Assert.Single(c.Resolve("Light Sentry", ["Blood"])).Name);
        Assert.Equal("Angel Light Missile Battery", Assert.Single(c.Resolve("Light Missile Battery", NpcCatalog.FactionsIn("Striking Down Two Flies With One Swing (Angel Catel & Mercenaries)"))).Name);
        // No faction known: every faction's tower
        Assert.True(c.Resolve("Stasis Tower").Count >= 5);
        Assert.Equal("Corpii Herald", Assert.Single(c.Resolve("Corpii Herald", ["Sansha"])).Name);
    }

    [SdeFact]
    public void TowerSentries_HaveThreeSizedTiers_ForEveryFaction()
    {
        var c = Catalog.Value ?? throw TestData.NoData();
        // The tokens the mapping writes: every one has I, II and III, all in the sentry gun group, and they grow
        // like light, medium and heavy turrets (signature, hit points and damage up with the tier)
        foreach (var token in new[] { "Amarr", "Ammatar", "Angel", "Bloodraider", "Caldari", "Drone", "Gallente", "Guristas", "Minmatar", "Sansha", "Serpentis" })
        {
            var tiers = new[] { "I", "II", "III" }.Select(t => c.Find($"Tower Sentry {token} {t}") ?? throw new Xunit.Sdk.XunitException($"Tower Sentry {token} {t} missing")).ToList();
            Assert.All(tiers, s => Assert.Equal("Destructible Sentry Gun", s.Group));
            Assert.All(tiers, s => Assert.True(s.Dps > 0 && s.TurretCycle > 0, $"{s.Name} shoots"));
            Assert.True(tiers[0].Signature < tiers[1].Signature && tiers[1].Signature < tiers[2].Signature, token);
            Assert.True(tiers[0].Hp.Sum() < tiers[1].Hp.Sum() && tiers[1].Hp.Sum() < tiers[2].Hp.Sum(), token);
            Assert.True(tiers[0].Dps < tiers[1].Dps && tiers[1].Dps < tiers[2].Dps, token);
        }
        // There is no light, medium or heavy sentry in the static data: the short names need the mapping
        Assert.DoesNotContain(c.ByName.Keys, k => System.Text.RegularExpressions.Regex.IsMatch(k, @"\b(Light|Medium|Heavy) Sentry\b"));
    }

    [SdeTheory]
    [InlineData("Light Sentry", "Sansha", "Tower Sentry Sansha I")]
    [InlineData("Medium Sentry", "Angel", "Tower Sentry Angel II")]
    [InlineData("Heavy Sentry", "Blood", "Tower Sentry Bloodraider III")]
    [InlineData("Tower Sentry Sansha III", "Sansha", "Tower Sentry Sansha III")]
    // The wiki's own spellings: "Blood Raider" and "Blood" for the static data's "Bloodraider", and no faction at all
    [InlineData("Tower Sentry Blood Raider II", null, "Tower Sentry Bloodraider II")]
    [InlineData("Tower Sentry Blood I", null, "Tower Sentry Bloodraider I")]
    [InlineData("Tower Sentry III", "Angel", "Tower Sentry Angel III")]
    public void SentryNames_FromTheWiki_ResolveToTheStaticData(string wiki, string? faction, string expected)
    {
        var c = Catalog.Value ?? throw TestData.NoData();
        Assert.Equal(expected, Assert.Single(c.Resolve(wiki, faction is null ? null : [faction])).Name);
    }

    [Fact]
    public void FactionsIn_ReadsTheMissionTitle()
    {
        Assert.Equal(["Sansha"], NpcCatalog.FactionsIn("The Blockade (Sansha's Nation) (Level 3)"));
        Assert.Equal(["Blood"], NpcCatalog.FactionsIn("The Blockade (Blood Raiders) (Level 2)"));
        Assert.Equal(["Amarr", "Caldari"], NpcCatalog.FactionsIn("Surprise Surprise (Amarr & Caldari)"));
        Assert.Empty(NpcCatalog.FactionsIn(null));
    }

    [SdeFact]
    public void ManyNpcs_AreKnown()
    {
        var c = Catalog.Value ?? throw TestData.NoData();
        Assert.True(c.ByName.Count > 5000, $"{c.ByName.Count} NPCs");
    }
}
