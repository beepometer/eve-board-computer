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
    public void Key_DependsOnWindowsVoice()
    {
        var a = ClipCache.Key("Microsoft Hazel");
        Assert.Equal(a, ClipCache.Key("Microsoft Hazel"));
        Assert.NotEqual(a, ClipCache.Key("Microsoft George"));

        var cache = new ClipCache(_root);
        Assert.NotEqual(cache.Folder(a), cache.Folder(ClipCache.Key("Microsoft George")));
        // Odd voice names stay inside the cache folder
        Assert.StartsWith(_root, Path.GetFullPath(cache.Folder(ClipCache.Key(@"..\..\evil:voice"))));
    }

    [Fact]
    public void Phrases_CoverTheFightCalls()
    {
        foreach (var s in new[] { "Hull 8 seconds.", "Scram attempt.", "Warp disruption attempt.", "Player.",
                     "Tank thinning.", "Tank fading.", "Cap 7 seconds.", "Neut on you.", "Hits are grazing.",
                     "Contact.", "New wave.", "Likely in falloff.", "Missing a lot." })
            Assert.True(ClipCache.IsKnown(s), s);
        foreach (var s in new[] { "Warp out now.", "Plan exit.", "Pulse the rep.", "Check range.", "Tracking." })
            Assert.False(ClipCache.IsKnown(s), s);
        Assert.False(ClipCache.IsKnown("61 seconds."));
        Assert.False(ClipCache.IsKnown("Hostile Pilot."));
        Assert.Equal(ClipCache.Phrases.Count, ClipCache.Phrases.Distinct().Count());
    }

    [Fact]
    public void CleanCacheOnlyPreRendersCurrentCombatPhrases()
    {
        var cache = new ClipCache(_root);
        var voice = ClipCache.Key("Microsoft Hazel");
        cache.Use(voice);

        var missing = cache.Missing(voice);
        Assert.DoesNotContain("Scrambled.", missing);
        Assert.DoesNotContain("Pointed.", missing);
        Assert.DoesNotContain(missing, text => char.IsAsciiDigit(text[0]));
        Assert.Contains("Scram attempt.", missing);
        Assert.Contains("Warp disruption attempt.", missing);
        Assert.Contains("Cap 12 seconds.", missing);
    }

    [Fact]
    public void Plan_SplicesCachedSentencesWithTheVariableParts()
    {
        Assert.Equal("+Hull 8 seconds.", Show("Hull 8 seconds."));
        Assert.Equal("+Scram attempt.|-Hostile Pilot.", Show("Scram attempt. Hostile Pilot."));
        Assert.Equal("+Warp disruption attempt.|-Hostile Pilot.", Show("Warp disruption attempt. Hostile Pilot."));
        Assert.Equal("+Tank fading.", Show("Tank fading."));
        Assert.Equal("+Cap 9 seconds.", Show("Cap 9 seconds."));
        Assert.Equal("+New wave.|-Three frigates.", Show("New wave. Three frigates."));
        Assert.Equal("+Tank thinning.", Show("Tank thinning."));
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
        var key = ClipCache.Key("Microsoft Hazel");
        var cache = new ClipCache(_root);
        cache.Use(key);
        short[] pcm = [1, -2, 300, short.MaxValue, short.MinValue];

        cache.Put(key, "Hull 8 seconds.", pcm);
        cache.Put(key, "Hostile Pilot.", pcm); // not a known phrase: not stored

        Assert.Equal(pcm, cache.Get(key, "Hull 8 seconds."));
        Assert.Null(cache.Get(key, "Hostile Pilot."));
        Assert.DoesNotContain("Hull 8 seconds.", cache.Missing(key));
        Assert.Contains("Scram attempt.", cache.Missing(key));

        // A fresh instance (next start) loads it from disk
        var again = new ClipCache(_root);
        again.Use(key);
        Assert.Equal(pcm, again.Get(key, "Hull 8 seconds."));
    }

    [Fact]
    public void VoiceChange_UsesAnotherSetOfClips()
    {
        var hazel = ClipCache.Key("Microsoft Hazel");
        var george = ClipCache.Key("Microsoft George");
        var cache = new ClipCache(_root);
        cache.Use(hazel);
        cache.Put(hazel, "Scram attempt.", [5, 6, 7]);

        Assert.True(cache.Use(george));
        Assert.False(cache.Use(george)); // already current
        Assert.Equal(george, cache.Current);
        Assert.Null(cache.Get(george, "Scram attempt."));
        Assert.Equal(ClipCache.Phrases.Count, cache.Missing(george).Count);

        cache.Use(hazel); // switching back finds the old clips again
        Assert.Equal(new short[] { 5, 6, 7 }, cache.Get(hazel, "Scram attempt."));
    }

    [Fact]
    public void CorruptClip_IsIgnored()
    {
        var key = ClipCache.Key("Microsoft Hazel");
        var cache = new ClipCache(_root);
        var path = cache.ClipPath(key, "Player.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]); // odd length: not 16-bit PCM

        cache.Use(key);
        Assert.Null(cache.Get(key, "Player."));
    }
}
