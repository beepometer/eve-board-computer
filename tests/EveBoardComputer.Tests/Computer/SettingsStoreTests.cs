using System.Text.Json.Nodes;
using EveBoardComputer.Computer;

namespace EveBoardComputer.Tests.Computer;

public class SettingsStoreTests
{
    [Fact]
    public void Update_SwapsInANewSnapshot_TheOldOneIsUntouched()
    {
        using var store = new SettingsStore(null);
        var before = store.Current;

        var after = store.Update(c => { c.Radius = 12; c.IntelChannels.Add("delve.imperium"); });

        Assert.NotSame(before, after);
        Assert.Same(after, store.Current);
        Assert.Equal(5, before.Radius);
        Assert.Equal(["intel"], before.IntelChannels);
        Assert.Equal(["intel", "delve.imperium"], after.IntelChannels);
    }

    [Fact]
    public void Update_ThatThrows_LeavesTheSettingsAsTheyWere()
    {
        using var store = new SettingsStore(null);
        var changed = 0;
        store.Changed += () => changed++;

        Assert.Throws<InvalidOperationException>(() => store.Update(c =>
        {
            c.Voice = false;
            throw new InvalidOperationException("half way");
        }));

        Assert.True(store.Current.Voice);
        Assert.Equal(0, changed);
    }

    [Fact]
    public void Normalize_ClampsAndCleansEveryPath()
    {
        using var store = new SettingsStore(null);
        var c = store.Update(x =>
        {
            x.Radius = 99; x.Volume = double.NaN; x.SpeakPriority = -3; x.VoiceEngine = "PIPER ";
            x.ContractWatch = "none"; x.ContractMaxPrice = -5; x.VoiceName = "  ";
            x.IntelChannels = ["", " intel ", "INTEL", "fw"];
        });

        Assert.Equal(30, c.Radius);
        Assert.Equal(0.8, c.Volume);
        Assert.Equal(0, c.SpeakPriority);
        Assert.Equal("piper", c.VoiceEngine);
        Assert.Null(c.ContractWatch);
        Assert.Null(c.ContractMaxPrice);
        Assert.Null(c.VoiceName);
        Assert.Equal(["intel", "fw"], c.IntelChannels);
    }

    [Fact]
    public void Apply_ClaudeScope_StrictRefusesTrayOnlyKeys()
    {
        using var store = new SettingsStore(null);

        foreach (var key in new[] { "PushUrl", "HueKey", "ApprovedModules", "OptionalModules", "PiperPath", "WebUi", "WebUiPort" })
            Assert.Throws<ArgumentException>(() => store.Apply(new JsonObject { [key] = JsonValue.Create("x"), ["Radius"] = 9 }, SettingsScope.Claude, strict: true));

        Assert.Equal(5, store.Current.Radius); // all or nothing
    }

    [Fact]
    public void Apply_EventModes_AreCheckedInOnePlace()
    {
        using var store = new SettingsStore(null);

        store.Update(c => c.Events["market"] = new EventRule { Speak = false });
        store.Apply(new JsonObject { ["_events"] = new JsonObject { ["Market"] = "notable", ["kill"] = "urgent" } }, SettingsScope.Claude, strict: true);
        Assert.Equal("notable", EventRule.ModeOf(store.Current.Events["market"]));
        Assert.False(store.Current.Events["market"].Speak);
        Assert.Equal("urgent", EventRule.ModeOf(store.Current.Events["KILL"])); // keys stay case-insensitive

        Assert.Throws<ArgumentException>(() => store.Apply(new JsonObject { ["_events"] = new JsonObject { ["market"] = "loud" } }, SettingsScope.Claude, strict: true));
        Assert.Throws<ArgumentException>(() => store.Apply(new JsonObject { ["_events"] = new JsonObject { ["weather"] = "off" } }, SettingsScope.Claude, strict: true));
        Assert.Equal("notable", EventRule.ModeOf(store.Current.Events["market"]));
        store.Apply(new JsonObject { ["_events"] = new JsonObject { ["market"] = "default" } }, SettingsScope.Claude, strict: true);
        Assert.Equal("default", EventRule.ModeOf(store.Current.Events["market"]));
        Assert.False(store.Current.Events["market"].Speak);
    }

    [Theory]
    [InlineData("briefing")]
    [InlineData("info")]
    [InlineData("silent")]
    [InlineData("log")]
    public void Apply_RejectsRemovedEventModes(string mode)
    {
        using var store = new SettingsStore(null);
        Assert.Throws<ArgumentException>(() =>
            store.Apply(new JsonObject { ["_events"] = new JsonObject { ["market"] = mode } }, SettingsScope.Claude, strict: true));
        Assert.Empty(store.Current.Events);
    }

    [Fact]
    public void Apply_WebScope_SkipsWhatThePageMayNotChange()
    {
        using var store = new SettingsStore(null);

        store.Apply(new JsonObject { ["Radius"] = 3, ["PushUrl"] = "https://evil.example/x", ["Character"] = "Someone" }, SettingsScope.Web, strict: false);

        Assert.Equal(3, store.Current.Radius);
        Assert.Null(store.Current.PushUrl);
        Assert.Null(store.Current.Character);
    }

    [Fact]
    public void Redacted_HidesSecretsAndApprovalHashes()
    {
        var c = new ComputerConfig { PushUrl = "https://ntfy.sh/topic", HueKey = "abc", ApprovedModules = { ["reader"] = "DEADBEEF" } };

        var r = SettingsStore.Redacted(c);

        Assert.Equal("(set)", r.PushUrl);
        Assert.Equal("(set)", r.HueKey);
        Assert.Equal("(approved)", r.ApprovedModules["READER"]);
        Assert.Equal("https://ntfy.sh/topic", c.PushUrl); // the original is not touched
    }

    [Fact]
    public void File_IsWrittenByTheStore_AndReadBack()
    {
        var dir = Path.Combine(Path.GetTempPath(), "evebc-tests", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "computer.json");
        try
        {
            using (var store = new SettingsStore(path, watch: false))
                store.Update(c => { c.Radius = 7; c.Events["kill"] = new EventRule { Priority = 2 }; });

            using var again = new SettingsStore(path, watch: false);
            Assert.Equal(7, again.Current.Radius);
            Assert.Equal("urgent", EventRule.ModeOf(again.Current.Events["KILL"]));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void File_HandEditsAreReloaded_OwnWritesAreNot()
    {
        var dir = Path.Combine(Path.GetTempPath(), "evebc-tests", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "computer.json");
        try
        {
            using var store = new SettingsStore(path, watch: false);
            store.Update(c => c.Radius = 7);
            var changed = 0;
            store.Changed += () => changed++;

            store.Reload(); // our own write: nothing to do
            Assert.Equal(0, changed);

            File.WriteAllText(path, """{"Radius": 250, "Voice": false}""");
            store.Reload();
            Assert.Equal(1, changed);
            Assert.Equal(30, store.Current.Radius); // hand edits are clamped too
            Assert.False(store.Current.Voice);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Freeze_KeepsTheFileUntouched()
    {
        var dir = Path.Combine(Path.GetTempPath(), "evebc-tests", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "computer.json");
        try
        {
            using var store = new SettingsStore(path, watch: false);
            store.Freeze(new ComputerConfig());
            store.Update(c => c.Radius = 9);
            Assert.Equal(9, store.Current.Radius);
            Assert.False(File.Exists(path));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    private static string TempDir() => Path.Combine(Path.GetTempPath(), "evebc-tests", Guid.NewGuid().ToString("N"));

    private static JsonObject ReadObject(string path) => JsonNode.Parse(File.ReadAllText(path))!.AsObject();

    [Fact]
    public void File_OldComputerJson_IsMigratedOnce_SecretsMoveToTheirOwnFile()
    {
        var dir = TempDir();
        var path = Path.Combine(dir, "computer.json");
        var secret = Path.Combine(dir, SettingsStore.PrivateFileName);
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(path, """
                {"Radius": 7, "PushUrl": "https://ntfy.sh/my-topic", "PushIdleMinutes": 3, "HueBridge": "192.168.1.20",
                 "HueKey": "hue-app-key", "HueGroup": "2", "OptionalModules": true, "ApprovedModules": {"reader": "ABC123"}}
                """);

            using (var store = new SettingsStore(path, watch: false))
            {
                Assert.Equal(secret, store.PrivatePath);
                Assert.Equal("https://ntfy.sh/my-topic", store.Current.PushUrl);
                Assert.Equal("192.168.1.20", store.Current.HueBridge);
                Assert.Equal("hue-app-key", store.Current.HueKey);
                Assert.Equal("ABC123", store.Current.ApprovedModules["READER"]);
                Assert.Equal(7, store.Current.Radius);
            }

            var main = ReadObject(path);
            foreach (var key in SettingsStore.PrivateKeys)
                Assert.False(main.ContainsKey(key), $"{key} is still in computer.json");
            Assert.Equal(7, (int)main["Radius"]!);
            Assert.Equal(3, (int)main["PushIdleMinutes"]!); // not a secret: stays
            Assert.Equal("2", (string)main["HueGroup"]!);
            var moved = ReadObject(secret);
            Assert.Equal("https://ntfy.sh/my-topic", (string)moved["PushUrl"]!);
            Assert.Equal("hue-app-key", (string)moved["HueKey"]!);
            Assert.Equal("ABC123", (string)moved["ApprovedModules"]!["reader"]!);

            var mainText = File.ReadAllText(path);
            using (var again = new SettingsStore(path, watch: false))
            {
                Assert.Equal("https://ntfy.sh/my-topic", again.Current.PushUrl);
                Assert.Equal("ABC123", again.Current.ApprovedModules["reader"]);
            }
            Assert.Equal(mainText, File.ReadAllText(path)); // nothing left to migrate: not rewritten
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void File_ChangesToSecrets_AreSavedInThePrivateFileOnly()
    {
        var dir = TempDir();
        var path = Path.Combine(dir, "computer.json");
        try
        {
            using var store = new SettingsStore(path, watch: false);
            store.Update(c => { c.PushUrl = "https://discord.com/api/webhooks/1/x"; c.ApprovedModules["reader"] = "FF"; c.Radius = 4; });

            Assert.DoesNotContain("discord", File.ReadAllText(path));
            Assert.DoesNotContain("ApprovedModules", File.ReadAllText(path));
            Assert.Contains("discord", File.ReadAllText(Path.Combine(dir, SettingsStore.PrivateFileName)));
            Assert.Equal(4, (int)ReadObject(path)["Radius"]!);
            Assert.Equal("(set)", SettingsStore.Redacted(store.Current).PushUrl); // redaction is unchanged
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void File_PrivateFileWins_OverEmptyLeftoversInComputerJson()
    {
        var dir = TempDir();
        var path = Path.Combine(dir, "computer.json");
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, SettingsStore.PrivateFileName), """{"HueKey": "kept", "ApprovedModules": {"reader": "AA"}}""");
            // An older version wrote every property, empty ones too
            File.WriteAllText(path, """{"Radius": 6, "HueKey": null, "PushUrl": "", "ApprovedModules": {}}""");

            using var store = new SettingsStore(path, watch: false);

            Assert.Equal("kept", store.Current.HueKey);
            Assert.Equal("AA", store.Current.ApprovedModules["reader"]);
            Assert.Null(store.Current.PushUrl);
            Assert.False(ReadObject(path).ContainsKey("HueKey"));
            Assert.False(ReadObject(path).ContainsKey("ApprovedModules"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void File_HandEditOfASecretInComputerJson_AppliesAndMoves()
    {
        var dir = TempDir();
        var path = Path.Combine(dir, "computer.json");
        try
        {
            using var store = new SettingsStore(path, watch: false);
            store.Update(c => c.HueKey = "old");
            var changed = 0;
            store.Changed += () => changed++;

            File.WriteAllText(path, """{"Radius": 9, "HueKey": "new"}""");
            store.Reload();

            Assert.Equal(1, changed);
            Assert.Equal("new", store.Current.HueKey);
            Assert.Equal(9, store.Current.Radius);
            Assert.False(ReadObject(path).ContainsKey("HueKey"));
            Assert.Equal("new", (string)ReadObject(Path.Combine(dir, SettingsStore.PrivateFileName))["HueKey"]!);

            store.Reload(); // its own writes: nothing to do
            Assert.Equal(1, changed);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void ClaudeConfigureTool_BuildsAPatchTheStoreAccepts()
    {
        using var store = new SettingsStore(null);
        var patch = EveBoardComputer.Tools.ComputerTools.Patch(radius: 40, intelChannels: "a, b", voiceName: "", events: "market=notable, kill=off",
            contractWatch: "none", contractMaxPrice: 0);

        var c = store.Apply(patch, SettingsScope.Claude, strict: true);

        Assert.Equal(30, c.Radius);
        Assert.Equal(["a", "b"], c.IntelChannels);
        Assert.Null(c.VoiceName);
        Assert.Equal("off", EventRule.ModeOf(c.Events["kill"]));
        Assert.Null(c.ContractWatch);
        Assert.Null(c.ContractMaxPrice);
    }
}
