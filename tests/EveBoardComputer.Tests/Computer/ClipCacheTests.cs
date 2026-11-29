using EveBoardComputer.Computer;

namespace EveBoardComputer.Tests.Computer;

public sealed class ClipCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "evebc-clips-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    [Fact]
    public void Key_DependsOnEngineVoiceAndRate()
    {
        var a = ClipCache.Key("windows", "Microsoft Hazel", 0);
        Assert.Equal(a, ClipCache.Key("windows", "Microsoft Hazel", 0));
        Assert.NotEqual(a, ClipCache.Key("windows", "Microsoft Hazel", 2));
        Assert.NotEqual(a, ClipCache.Key("windows", "Microsoft George", 0));
        Assert.NotEqual(a, ClipCache.Key("piper", "Microsoft Hazel", 0));

        var cache = new ClipCache(_root);
        Assert.NotEqual(cache.Folder(a), cache.Folder(ClipCache.Key("windows", "Microsoft Hazel", 2)));
        // Odd voice names stay inside the cache folder
        Assert.StartsWith(_root, Path.GetFullPath(cache.Folder(ClipCache.Key("windows", @"..\..\evil:voice", 0))));
    }

    [Fact]
    public void Phrases_CoverTheFightCalls()
    {
        foreach (var s in new[] { "Warp out now.", "Scrambled.", "Pointed.", "Propulsion still works.", "Player.", "Losing.", "Plan exit.",
                     "Tank fading.", "12 seconds.", "Cap 7 seconds.", "Pulse the rep.", "Hits are grazing.", "Check range.",
                     "Combat probes on scan.", "Someone is probing.", "Contact.", "New wave." })
            Assert.True(ClipCache.IsKnown(s), s);
        Assert.False(ClipCache.IsKnown("61 seconds."));
        Assert.False(ClipCache.IsKnown("Hostile Pilot."));
        Assert.Equal(ClipCache.Phrases.Count, ClipCache.Phrases.Distinct().Count());
    }

    [Fact]
    public void Plan_SplicesCachedSentencesWithTheVariableParts()
    {
        Assert.Equal("+Warp out now.", Show("Warp out now."));
        Assert.Equal("+Scrambled.|-Hostile Pilot.", Show("Scrambled. Hostile Pilot."));
        Assert.Equal("+Pointed.|-Hostile Pilot.|+Propulsion still works.", Show("Pointed. Hostile Pilot. Propulsion still works."));
        Assert.Equal("+Tank fading.|+12 seconds.|-Kill Guristas Enforcer, or overheat.", Show("Tank fading. 12 seconds. Kill Guristas Enforcer, or overheat."));
        Assert.Equal("+Cap 9 seconds.|+Pulse the rep.", Show("Cap 9 seconds. Pulse the rep."));
        Assert.Equal("+Trigger down.|-Next wave: 3 frigates.", Show("Trigger down. Next wave: 3 frigates."));
        Assert.Equal("+Losing.|+Plan exit.", Show("Losing. Plan exit."));
    }

    [Fact]
    public void Plan_KeepsUnknownNeighboursTogether()
    {
        // A name with a dot must not be split into two synthesized pieces
        Assert.Equal("+Player.|-Mr. Smith.", Show("Player. Mr. Smith."));
        Assert.Equal("-Kill 3 jumps out, Tama. Two pilots.", Show("Kill 3 jumps out, Tama. Two pilots."));
        Assert.Empty(ClipCache.Plan("   "));
    }

    private static string Show(string text) => string.Join("|", ClipCache.Plan(text).Select(p => (p.Cached ? "+" : "-") + p.Text));

    [Fact]
    public void PutAndGet_RoundTripThroughDisk_AndOnlyForKnownPhrases()
    {
        var key = ClipCache.Key("windows", "Microsoft Hazel", 0);
        var cache = new ClipCache(_root);
        cache.Use(key);
        short[] pcm = [1, -2, 300, short.MaxValue, short.MinValue];

        cache.Put(key, "Warp out now.", pcm);
        cache.Put(key, "Hostile Pilot.", pcm); // not a known phrase: not stored

        Assert.Equal(pcm, cache.Get(key, "Warp out now."));
        Assert.Null(cache.Get(key, "Hostile Pilot."));
        Assert.DoesNotContain("Warp out now.", cache.Missing(key));
        Assert.Contains("Scrambled.", cache.Missing(key));

        // A fresh instance (next start) loads it from disk
        var again = new ClipCache(_root);
        again.Use(key);
        Assert.Equal(pcm, again.Get(key, "Warp out now."));
    }

    [Fact]
    public void VoiceChange_UsesAnotherSetOfClips()
    {
        var hazel = ClipCache.Key("windows", "Microsoft Hazel", 0);
        var george = ClipCache.Key("windows", "Microsoft George", 0);
        var faster = ClipCache.Key("windows", "Microsoft Hazel", 3);
        var cache = new ClipCache(_root);
        cache.Use(hazel);
        cache.Put(hazel, "Scrambled.", [5, 6, 7]);

        Assert.True(cache.Use(george));
        Assert.False(cache.Use(george)); // already current
        Assert.Equal(george, cache.Current);
        Assert.Null(cache.Get(george, "Scrambled."));
        Assert.Null(cache.Get(faster, "Scrambled."));
        Assert.Equal(ClipCache.Phrases.Count, cache.Missing(george).Count);

        cache.Use(hazel); // switching back finds the old clips again
        Assert.Equal(new short[] { 5, 6, 7 }, cache.Get(hazel, "Scrambled."));
    }

    [Fact]
    public void CorruptClip_IsIgnored()
    {
        var key = ClipCache.Key("piper", "en_GB-alan-medium", 0);
        var cache = new ClipCache(_root);
        var path = cache.ClipPath(key, "Player.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]); // odd length: not 16-bit PCM

        cache.Use(key);
        Assert.Null(cache.Get(key, "Player."));
    }
}
