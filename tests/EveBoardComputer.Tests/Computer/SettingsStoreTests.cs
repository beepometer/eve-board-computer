using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Tests.Computer;

public class SettingsStoreTests
{
    [Fact]
    public void RoutePreferencePersistsForThePilotWhoChoseIt()
    {
        var folder = Directory.CreateTempSubdirectory("evebc-route-preference-");
        var path = Path.Combine(folder.FullName, "computer.json");
        try
        {
            using (var store = new SettingsStore(path, watch: false))
            {
                Assert.Equal(Galaxy.RoutePreference.Safer, RouteService.Preference(store.Current, 11));
                store.Update(c => c.ShortestRoutePilots.Add(11));
            }

            using var reopened = new SettingsStore(path, watch: false);
            Assert.Equal(Galaxy.RoutePreference.Shortest, RouteService.Preference(reopened.Current, 11));
            Assert.Equal(Galaxy.RoutePreference.Safer, RouteService.Preference(reopened.Current, 12));
        }
        finally { folder.Delete(recursive: true); }
    }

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
        var before = store.Current;
        var changed = 0;
        store.Changed += () => changed++;

        Assert.Throws<InvalidOperationException>(() => store.Update(c =>
        {
            c.Voice = true;
            throw new InvalidOperationException("half way");
        }));

        Assert.Same(before, store.Current);
        Assert.False(store.Current.Voice);
        Assert.Equal(0, changed);
    }

    [Fact]
    public void Normalize_ClampsAndCleansEveryPath()
    {
        using var store = new SettingsStore(null);
        var c = store.Update(x =>
        {
            x.Radius = 99; x.Volume = double.NaN; x.IntelExpiryMinutes = 500;
            x.ContractWatch = "none"; x.ContractMaxPrice = -5;
            x.IntelChannels = ["", " intel ", "INTEL", "fw"];
        });

        Assert.Equal(30, c.Radius);
        Assert.Equal(0.8, c.Volume);
        Assert.Equal(120, c.IntelExpiryMinutes);
        Assert.Null(c.ContractWatch);
        Assert.Null(c.ContractMaxPrice);
        Assert.Equal(["intel", "fw"], c.IntelChannels);
    }

    [Fact]
    public void Apply_RefusesDesktopOnlyKeysAtomically()
    {
        using var store = new SettingsStore(null);

        foreach (var key in new[] { "PushUrl", "ApprovedModules", "OptionalModules", "Voice", "SpeechVoice", "Volume", "WebUi", "WebUiPort" })
            Assert.Throws<ArgumentException>(() => store.Apply(new JsonObject { [key] = JsonValue.Create("x"), ["Radius"] = 9 }));

        Assert.Equal(5, store.Current.Radius); // all or nothing
    }

    [Theory]
    [InlineData("  nIcOlE ", "Nicole")]
    [InlineData("system", "System")]
    [InlineData("GEORGE", "George")]
    [InlineData("", "George")]
    [InlineData("Microsoft Zira Desktop", "George")]
    [InlineData(null, "George")]
    public void SpeechVoiceDefaultsAndSanitizesOnLoadAndUpdate(string? input, string expected)
    {
        var folder = Directory.CreateTempSubdirectory("evebc-speech-settings-");
        var path = Path.Combine(folder.FullName, "computer.json");
        try
        {
            File.WriteAllText(path, """{"Voice":true}""");
            using (var existing = new SettingsStore(path, watch: false))
            {
                Assert.True(existing.Current.Voice);
                Assert.Equal("George", existing.Current.SpeechVoice);
                existing.Update(c => c.SpeechVoice = input!);
                Assert.Equal(expected, existing.Current.SpeechVoice);
            }

            using (var reopened = new SettingsStore(path, watch: false))
                Assert.Equal(expected, reopened.Current.SpeechVoice);
            File.WriteAllText(path, new JsonObject { ["SpeechVoice"] = JsonValue.Create(input) }.ToJsonString());
            using var edited = new SettingsStore(path, watch: false);
            Assert.Equal(expected, edited.Current.SpeechVoice);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void Apply_EventModes_AreCheckedInOnePlace()
    {
        using var store = new SettingsStore(null);

        store.Update(c => c.Events["market"] = new EventRule { Speak = false });
        store.Apply(new JsonObject { ["_events"] = new JsonObject { ["Market"] = "notable", ["kill"] = "urgent" } });
        Assert.Equal("notable", EventRule.ModeOf(store.Current.Events["market"]));
        Assert.False(store.Current.Events["market"].Speak);
        Assert.Equal("urgent", EventRule.ModeOf(store.Current.Events["KILL"])); // keys stay case-insensitive

        Assert.Throws<ArgumentException>(() => store.Apply(new JsonObject { ["_events"] = new JsonObject { ["market"] = "loud" } }));
        Assert.Throws<ArgumentException>(() => store.Apply(new JsonObject { ["_events"] = new JsonObject { ["weather"] = "off" } }));
        Assert.Throws<ArgumentException>(() => store.Apply(
            new JsonObject { ["_events"] = new JsonObject { ["market"] = "off", ["Market"] = "urgent" } }));
        Assert.Equal("notable", EventRule.ModeOf(store.Current.Events["market"]));
        store.Apply(new JsonObject { ["_events"] = new JsonObject { ["market"] = "default" } });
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
            store.Apply(new JsonObject { ["_events"] = new JsonObject { ["market"] = mode } }));
        Assert.Empty(store.Current.Events);
    }

    [Fact]
    public void Redacted_HidesSecretsAndApprovalHashes()
    {
        var c = new ComputerConfig { PushUrl = "https://ntfy.sh/topic", ApprovedModules = { ["reader"] = "DEADBEEF" } };

        var r = SettingsStore.Redacted(c);

        Assert.Equal("(set)", r.PushUrl);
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

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void StartupReadFailureBlocksWritesUntilBothFilesLoad(bool privateFile, bool unreadable)
    {
        const string main = """{"Radius":7}""";
        const string secret = """{"ApprovedModules":{"reader":"AA"}}""";
        const string badJson = "{";
        var dir = Directory.CreateTempSubdirectory("evebc-settings-");
        var publicPath = Path.Combine(dir.FullName, "computer.json");
        var privatePath = Path.Combine(dir.FullName, SettingsStore.PrivateFileName);
        var (badPath, repaired) = privateFile ? (privatePath, secret) : (publicPath, main);
        var (otherPath, preserved) = privateFile ? (publicPath, main) : (privatePath, secret);
        try
        {
            File.WriteAllText(otherPath, preserved);
            if (unreadable) Directory.CreateDirectory(badPath);
            else File.WriteAllText(badPath, badJson);
            using var store = new SettingsStore(publicPath, watch: false);

            var error = Assert.ThrowsAny<IOException>(() => store.Update(c => c.Radius = 10));
            if (!unreadable)
                Assert.Contains("Fix computer.json or computer-private.json and save it; changes apply automatically.", error.Message);
            Assert.Equal(preserved, File.ReadAllText(otherPath));
            if (unreadable) Assert.True(Directory.Exists(badPath));
            else Assert.Equal(badJson, File.ReadAllText(badPath));

            if (unreadable) Directory.Delete(badPath);
            File.WriteAllText(badPath, repaired);
            store.Update(c =>
            {
                Assert.Equal(7, c.Radius);
                c.Radius = 10;
            });
            Assert.Equal(10, (int)ReadObject(publicPath)["Radius"]!);
            Assert.Equal("AA", (string?)ReadObject(privatePath)["ApprovedModules"]!["reader"]);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("startup")]
    [InlineData("reload")]
    [InlineData("update")]
    public void UpdateRetriesAfterAFileLockWithoutADiskChange(string stage)
    {
        var dir = Directory.CreateTempSubdirectory("evebc-settings-");
        var path = Path.Combine(dir.FullName, "computer.json");
        try
        {
            File.WriteAllText(path, """{"Radius":7}""");
            using var beforeLock = stage == "startup" ? null : new SettingsStore(path, watch: false);
            using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
            using var duringLock = beforeLock is null ? new SettingsStore(path, watch: false) : null;
            var store = beforeLock ?? duringLock!;
            if (stage == "reload") store.Reload();
            if (stage == "update") Assert.ThrowsAny<IOException>(() => store.Update(c => c.Radius = 10));
            locked.Dispose();

            store.Update(c =>
            {
                Assert.Equal(7, c.Radius);
                c.Radius = 10;
            });
            Assert.Equal(10, (int)ReadObject(path)["Radius"]!);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void UpdatePreservesMalformedHandEditBeforeWatcherReloads()
    {
        var dir = Directory.CreateTempSubdirectory("evebc-settings-");
        var path = Path.Combine(dir.FullName, "computer.json");
        try
        {
            using var store = new SettingsStore(path, watch: false);
            store.Update(c => c.Radius = 7);
            File.WriteAllText(path, "{");

            Assert.ThrowsAny<IOException>(() => store.Update(c => c.Radius = 10));
            Assert.Equal("{", File.ReadAllText(path));
            Assert.Equal(7, store.Current.Radius);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DuplicateEventsAreReportedAndTheNextValidEditLoads(bool atStartup)
    {
        const string bad = """{"Radius":2,"Events":{"kill":{"Priority":2},"Kill":{"Priority":0}}}""";
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "computer.json");
        try
        {
            File.WriteAllText(path, atStartup ? bad : """{"Radius":7}""");
            var logger = new SettingsLogger();
            using var store = new SettingsStore(path, logger);
            var before = store.Current;
            if (!atStartup)
                File.WriteAllText(path, bad);
            var problem = await logger.Problem.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("Duplicate event setting", problem.Message);
            Assert.Equal(atStartup ? new ComputerConfig().Radius : 7, store.Current.Radius);
            Assert.Same(before, store.Current);
            Assert.Equal(bad, File.ReadAllText(path));
            Assert.ThrowsAny<IOException>(() => store.Update(c => c.Radius = 10));
            Assert.Equal(bad, File.ReadAllText(path));

            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            store.Changed += () => changed.TrySetResult();
            File.WriteAllText(path, """{"Radius":9,"Events":{"kill":{"Priority":2}}}""");
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(9, store.Current.Radius);
            Assert.Equal("urgent", EventRule.ModeOf(store.Current.Events["KILL"]));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void FailedPrivateWriteRollsBackPublicWriteAndRevocationCanBeRetried()
    {
        var dir = TempDir();
        var path = Path.Combine(dir, "computer.json");
        try
        {
            using var store = new SettingsStore(path, watch: false);
            var before = store.Update(c => { c.ApprovedModules["reader"] = "AA"; c.Radius = 4; });
            var changed = 0;
            store.Changed += () => changed++;
#if WINDOWS
            using (File.Open(store.PrivatePath!, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.Throws<IOException>(SaveRevocation);
#else
            // Unix can replace an open file. Block the private stage after the public write.
            var blocked = Directory.CreateDirectory($"{store.PrivatePath}.{Environment.ProcessId}.tmp");
            try { Assert.Throws<IOException>(SaveRevocation); }
            finally { blocked.Delete(); }
#endif

            void SaveRevocation() => store.Update(c => { c.ApprovedModules.Remove("reader"); c.Radius = 10; });

            Assert.Same(before, store.Current);
            Assert.Equal(0, changed);
            using (var restarted = new SettingsStore(path, watch: false))
            {
                Assert.Equal(4, restarted.Current.Radius);
                Assert.Equal("AA", restarted.Current.ApprovedModules["reader"]);
            }

            store.Update(c => { c.ApprovedModules.Remove("reader"); c.Radius = 10; });
            Assert.Equal(1, changed);
            using var after = new SettingsStore(path, watch: false);
            Assert.Empty(after.Current.ApprovedModules);
            Assert.Equal(10, after.Current.Radius);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyTheOwningEngineRecoversAnInterruptedTwoFileSave(bool privateWriteFinished)
    {
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "computer.json");
        var secretPath = Path.Combine(dir, SettingsStore.PrivateFileName);
        var journalPath = path + ".pending";
        const string oldPublic = """{"Radius":4}""";
        const string oldPrivate = """{"ApprovedModules":{"reader":"AA"}}""";
        const string newPrivate = """{"ApprovedModules":{}}""";
        try
        {
            File.WriteAllText(path, """{"Radius":10}""");
            File.WriteAllText(secretPath, privateWriteFinished ? newPrivate : oldPrivate);
            File.WriteAllText(journalPath, JsonSerializer.Serialize(new
            {
                PreviousPublic = oldPublic,
                PrivateHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(newPrivate)))
            }));

            using var restarted = new SettingsStore(path, watch: false, engineOwned: true);
            var before = restarted.Current;
            restarted.Reload();
            Assert.Same(before, restarted.Current);
            Assert.Equal("""{"Radius":10}""", File.ReadAllText(path));
            Assert.True(File.Exists(journalPath));

            Assert.True(await restarted.Ownership.RunAsync(ProcessMutex.LocalName($"evebc-settings-test-{Guid.NewGuid():N}"),
                TimeSpan.FromSeconds(30), restarted.LoadForOwner, _ =>
                {
                    Assert.Equal(privateWriteFinished ? 10 : 4, restarted.Current.Radius);
                    Assert.Equal(!privateWriteFinished, restarted.Current.ApprovedModules.ContainsKey("reader"));
                    Assert.False(File.Exists(journalPath));
                    return Task.CompletedTask;
                }, default));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task ReloadCannotPublishAnOlderRadiusAfterAnUpdate()
    {
        var dir = TempDir();
        var path = Path.Combine(dir, "computer.json");
        Directory.CreateDirectory(dir);
        try
        {
            using var store = new SettingsStore(path, watch: false);
            store.Update(c => c.Radius = 5);
            File.WriteAllText(path, """{"Radius":2}""");
            var timeout = TimeSpan.FromSeconds(30);
            var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var updateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var resume = new ManualResetEventSlim();
            var reload = RunWorker(() => store.Reload(() =>
            {
                read.SetResult();
                // Only the test can release the reload while it is checking the overlapping update.
                resume.Wait();
            }));
            Task? update = null;
            try
            {
                await read.Task.WaitAsync(timeout);
                update = RunWorker(() =>
                {
                    updateStarted.SetResult();
                    store.Update(c => c.Radius = 10);
                });
                await updateStarted.Task.WaitAsync(timeout);
                Assert.NotSame(update, await Task.WhenAny(update, Task.Delay(250)));
            }
            finally
            {
                resume.Set();
                await (update is null ? reload : Task.WhenAll(reload, update)).WaitAsync(timeout);
            }

            store.Update(c => c.Character = "Pilot");
            Assert.Equal(10, store.Current.Radius);
            using var restarted = new SettingsStore(path, watch: false);
            Assert.Equal(10, restarted.Current.Radius);
        }
        finally { Directory.Delete(dir, true); }

        // The two workers block on a signal or lock, so keep them off the shared test thread pool.
        static Task RunWorker(Action action)
            => Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private sealed class SettingsLogger : ILogger
    {
        public TaskCompletionSource<Exception> Problem { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (exception is not null) Problem.TrySetResult(exception);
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
    public void File_OnlyThePrivateFileCanGrantModuleApproval()
    {
        var dir = TempDir();
        var path = Path.Combine(dir, "computer.json");
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(path, """{"Radius":6,"ApprovedModules":{"untrusted":"AA"}}""");
            File.WriteAllText(Path.Combine(dir, SettingsStore.PrivateFileName), """{"ApprovedModules":{"reader":"BB"}}""");

            using var store = new SettingsStore(path, watch: false);

            Assert.Equal(6, store.Current.Radius);
            Assert.Equal("BB", store.Current.ApprovedModules["reader"]);
            Assert.False(store.Current.ApprovedModules.ContainsKey("untrusted"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ClaudeConfigureTool_BuildsAPatchTheStoreAccepts()
    {
        using var store = new SettingsStore(null);
        var patch = EveBoardComputer.Tools.ComputerTools.Patch(radius: 40, intelChannels: "a, b", events: "market=notable, kill=off",
            contractWatch: "none", contractMaxPrice: 0);

        var c = store.Apply(patch);

        Assert.Equal(30, c.Radius);
        Assert.Equal(["a", "b"], c.IntelChannels);
        Assert.Equal("off", EventRule.ModeOf(c.Events["kill"]));
        Assert.Null(c.ContractWatch);
        Assert.Null(c.ContractMaxPrice);
    }
}
