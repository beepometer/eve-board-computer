using System.Diagnostics;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Desktop;
using EveBoardComputer.Services;
using EveBoardComputer.Setup;
using EveBoardComputer.Tests.Auth;
using EveBoardComputer.Tests.Computer.Replay;
using EveBoardComputer.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Desktop;

[Collection("Avalonia desktop")]
public sealed class SettingsPageTests
{
    private static readonly DateTime Now = new(2026, 11, 30, 8, 19, 0, DateTimeKind.Utc);

    [Fact]
    public Task NavigationPreservesRailLabelsCountsAndSettingsTabs() => OnBoard("settings-characters", window =>
    {
        Assert.Contains(Buttons(window), b => AutomationProperties.GetName(b) == "Trading, 2 to review");
        Assert.Contains(Buttons(window), b => AutomationProperties.GetName(b) == "Timers, 3 to review");
        Assert.Contains(Buttons(window), b => AutomationProperties.GetName(b) == "Settings, selected");
        Assert.All(SettingsPage.Sections, name => Assert.Single(Buttons(window), b => Equals(b.Content, name)));
        Click(window, "Alerts");
        Assert.Contains(Buttons(window), b => AutomationProperties.GetName(b) == "Alerts, selected");
        Click(window, "Intel channels");
        Assert.Contains(Buttons(window), b => Equals(b.Content, "‹ Alerts"));
        Assert.Contains(Buttons(window), b => AutomationProperties.GetName(b) == "Alerts, selected");
    });

    [Fact]
    public Task SettingsAndTradingKeepTheSameCenteredColumnAtWideSizes() => OnBoard("settings-characters", window =>
    {
        foreach (var width in new[] { 888, 1044 })
        {
            window.Width = width;
            window.Navigate("Characters");
            window.UpdateLayout();
            var settings = Assert.Single(window.GetVisualDescendants().OfType<ComboBox>());
            var settingsCard = settings.GetVisualAncestors().OfType<Border>().First(b => b.Bounds.Width == BoardControls.PageWidth);
            window.Navigate("Trading");
            window.UpdateLayout();
            var orders = Assert.Single(window.GetVisualDescendants().OfType<WholeRowListBox>());
            Assert.Equal(settingsCard.Bounds.Width, orders.GetVisualAncestors().OfType<Grid>().First(g => g.Bounds.Width == BoardControls.PageWidth).Bounds.Width);
        }
    });

    [Theory]
    [InlineData("settings-diagnostics-downloading", "Downloading · 42%", 42, false)]
    [InlineData("settings-diagnostics-retry", "Download failed", null, true)]
    [InlineData("settings-diagnostics-ready", "Ready", null, false)]
    public Task ReadinessShowsDownloadRetryAndReady(string sample, string label, int? percent, bool retry) => OnBoard(sample, window =>
    {
        Assert.Contains(label, Labels(window));
        Assert.Equal(retry, Buttons(window).Any(b => Equals(b.Content, "Retry")));
        var meter = window.GetVisualDescendants().OfType<ProgressBar>().Single();
        Assert.Equal(percent is not null, meter.IsVisible);
        if (percent is { } value) Assert.Equal(value, meter.Value);
        Assert.Contains(Buttons(window), b => AutomationProperties.GetName(b) == "Alerts journal");
        Assert.Contains(Buttons(window), b => Equals(b.Content, "Update"));
        Assert.Equal(OperatingSystem.IsWindows(), window.GetVisualDescendants().OfType<CheckBox>().Any(c => Equals(c.Content, "Start with Windows")));
    });

    [Fact]
    public Task MissingLogsShowTheOverrideWithNoSignedInPilot() => OnBoard("settings-diagnostics-no-logs", window =>
    {
        Assert.Contains("Logs folder not found · Set EveLogs__Path", Labels(window));
        Assert.Contains("Combat logs", Labels(window));
    });

    [Fact]
    public async Task AppLogOpensFromTheApplicationRootWithSeparateComputerData()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopBoardTests));
        await session.Dispatch(() =>
        {
            using var temp = new TempData();
            var paths = new DataPathOptions(temp.Folder.FullName);
            using var replay = new ReplayEngine(Now, new(), configure: b => b.AddWebUi().Services.AddSingleton(paths));
            var data = new BoardData(replay.Services, "settings-diagnostics-ready");
            Assert.NotEqual(paths.Root, data.Computer.DataFolder);
            var window = new Window();
            var context = new SettingsContext(data, window, _ => { }, _ => { }, _ => { }, CancellationToken.None);
            var opened = new List<string>();
            window.Content = new DiagnosticsPage(context, opened.Add).View;
            window.Show();
            try
            {
                Click(window, "App log");
                Click(window, "Data folder");
                Assert.Equal(new[] { Path.Combine(paths.Root, "app.log"), data.Computer.DataFolder }, opened);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public Task VoiceCommandsShowTheConfiguredWindowsHotkey() => OnBoard("settings-alerts-voice-commands", window =>
    {
        var toggle = Assert.Single(window.GetVisualDescendants().OfType<CheckBox>(),
            check => Equals(check.Content, "Voice commands · Ctrl+Alt+Space"));
        Assert.True(toggle.IsChecked);
    });

    [Fact]
    public Task FirstRunLinksToCharactersPhoneAndAssistant() => OnBoard("first-run", window =>
    {
        window.Navigate("Ship");
        window.UpdateLayout();
        Assert.Contains("Setup", Labels(window));
        Assert.Contains("Downloading · 42%", Labels(window));
        Click(window, "Connect EVE");
        Assert.Contains(Buttons(window), b => AutomationProperties.GetName(b) == "Characters, selected");
        Assert.Single(Buttons(window), b => Equals(b.Content, "Connect EVE"));
        window.Navigate("Ship");
        window.UpdateLayout();
        Click(window, "Pair");
        Assert.Contains(Buttons(window), b => AutomationProperties.GetName(b) == "Phone, selected");
        Assert.Contains(Buttons(window), b => Equals(b.Content, "Pair phone"));
        window.Navigate("Ship");
        window.UpdateLayout();
        Click(window, "Set up");
        Assert.Contains(Buttons(window), b => AutomationProperties.GetName(b) == "Assistant, selected");
        Assert.Contains("Claude Code", Labels(window));
    });

    [Fact]
    public Task SignedOutCharactersAndShipUseTheConnectEveLabel() => OnBoard("first-run", window =>
    {
        window.Navigate("Ship");
        window.UpdateLayout();
        Assert.Single(Buttons(window), b => Equals(b.Content, "Connect EVE"));
        window.Navigate("Characters");
        window.UpdateLayout();
        Assert.Single(Buttons(window), b => Equals(b.Content, "Connect EVE"));
        Assert.DoesNotContain(Buttons(window), b => Equals(b.Content, "Remove"));
    });

    [Fact]
    public Task TimersDataAccessOpensTheCharacterGrants() => OnBoard("timers-limited-access", window =>
    {
        window.Navigate("Timers");
        window.UpdateLayout();
        Click(window, "Data access");
        Assert.Contains(Buttons(window), b => AutomationProperties.GetName(b) == "Characters, selected");
        Assert.True(Assert.Single(Buttons(window), b => AutomationProperties.GetName(b) == "Data access · Demo Trader").IsEnabled);
    });

    [Theory]
    [InlineData("Characters")]
    [InlineData("Route")]
    [InlineData("Mission")]
    [InlineData("Trading")]
    public async Task SignedOutDestinationsUseSharedSignInFeedback(string page)
    {
        using var replay = Replay();
        Assert.False(replay.Get<EveSsoService>().Configured);
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopBoardTests));
        await session.Dispatch(async () =>
        {
            var window = new BoardWindow(replay.Services, page: page);
            try
            {
                window.Show();
                window.UpdateLayout();
                Click(window, "Connect EVE");
                await WaitForLabel(window, text => text == "Set EveSso__ClientId, then sign in again.");
            }
            finally { window.Stop(); window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task TradingContractSearchUsesTheSourceSavedInCharacters()
    {
        using var staticData = new FakeSde();
        var (esi, requests) = TestEsiClientFactory.Create();
        using var eveRef = new MockHttpMessageHandler();
        using var http = new HttpClient(eveRef);
        using var replay = new ReplayEngine(Now, new() { Enabled = false }, esi, configure: b =>
        {
            b.AddWebUi();
            b.Services.AddSingleton(staticData.Service);
            b.Services.AddSingleton(sp => new EveRefContracts(http, staticData.Folder, sp.GetRequiredService<TimeProvider>()));
        });
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopBoardTests));
        await session.Dispatch(async () =>
        {
            var window = new BoardWindow(replay.Services, page: "Characters");
            try
            {
                window.Show();
                window.UpdateLayout();
                var picker = Assert.Single(window.GetVisualDescendants().OfType<ComboBox>(),
                    box => AutomationProperties.GetName(box) == "Contract source");
                Assert.Equal("EVE Ref", picker.SelectedItem);
                picker.SelectedItem = "ESI";
                Assert.Equal(ContractSource.Esi, replay.Get<BoardComputer>().Config.ContractSource);

                window.Navigate("Trading");
                window.UpdateLayout();
                Click(window, "Opportunities");
                Click(window, "Contracts");
                Click(window, "Search");
                await WaitForLabel(window, text => text.Contains("Board paused", StringComparison.Ordinal));
                Assert.Empty(eveRef.Requests);
                Assert.Empty(requests.Requests);
            }
            finally { window.Stop(); window.Close(); }
        }, CancellationToken.None);
    }

    private static async Task WaitForLabel(BoardWindow window, Func<string, bool> match)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!Labels(window).Any(match))
        {
            await Task.Delay(15, timeout.Token);
            window.UpdateLayout();
        }
    }

    [Fact]
    public void RosterMarksFollowedTradingAndScopedAccessSeparately()
    {
        var pilots = BoardSample.SettingsCharacters("settings-characters-limited-access", Now);
        var config = new ComputerConfig { Character = "demo trader", TradingAlts = [2], ContractSource = ContractSource.Esi };
        var state = CharactersProjection.Build(pilots, config, null);
        Assert.Equal("Add character", state.ConnectLabel);
        Assert.Equal(ContractSource.Esi, state.ContractSource);
        Assert.True(state.Rows[1].Following);
        Assert.True(state.Rows[1].TradingAlt);
        Assert.True(state.Rows[1].HasOrderAccess);
        Assert.False(state.Rows[2].HasOrderAccess);
        Assert.True(state.Rows[0].HasDataAccess);
        Assert.False(state.Rows[1].HasDataAccess);
        Assert.False(state.Rows[2].HasDataAccess);
        var readOnly = pilots[0] with { Scopes = SsoOptions.DefaultReadScopes.ToList() };
        Assert.False(Assert.Single(CharactersProjection.Build([readOnly], config, null).Rows).HasDataAccess);
        Assert.True(CharactersProjection.Build([], config, "Keychain locked", true).SecretUnavailable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LogoutCleansSettingsOnlyAfterRemovalAndHandlesAStaleRow(bool alreadyRemoved)
    {
        using var temp = new TempData();
        var options = new SsoOptions { TokenFile = Path.Combine(temp.Folder.FullName, "tokens.json") };
        var secrets = new FakeLoginSecrets();
        var store = new TokenStore(options, secrets);
        using var http = new HttpClient(new MockHttpMessageHandler());
        var sso = new EveSsoService(options, store, http, NullLogger<EveSsoService>.Instance);
        var pilot = new StoredCharacter(42, "Pilot", "refresh", [], Now);
        store.Upsert(pilot);
        var roster = new CharacterRoster(store);
        await roster.RefreshAsync();
        var config = new ComputerConfig { Character = pilot.Name, TradingAlts = [pilot.CharacterId] };
        var stale = Assert.Single(roster.Current!.Characters);
        bool Cleanup(StoredCharacter removed) { CharactersProjection.Cleanup(config, removed); return true; }
        if (alreadyRemoved) Assert.True(sso.Logout(pilot.CharacterId));
        else
        {
            secrets.Denied = true;
            await Assert.ThrowsAsync<LoginSecretUnavailableException>(() => CharactersPage.RemoveAsync(sso, roster, stale, Cleanup, default));
            Assert.Equal(pilot.Name, config.Character);
            Assert.Contains(pilot.CharacterId, config.TradingAlts);
            Assert.Equal(stale, Assert.Single(roster.Current!.Characters));
            secrets.Denied = false;
            Assert.Single(store.Load());
        }
        await CharactersPage.RemoveAsync(sso, roster, stale, Cleanup, default);
        Assert.Empty(roster.Current!.Characters);
        Assert.Null(config.Character);
        Assert.Empty(config.TradingAlts);
    }

    [Fact]
    public async Task ContendedRosterKeepsThePublishedSnapshotAndRefreshesGrants()
    {
        using var temp = new TempData();
        var store = new TokenStore(new() { TokenFile = Path.Combine(temp.Folder.FullName, "tokens.json") }, new FakeLoginSecrets());
        var roster = new CharacterRoster(store);
        await roster.RefreshAsync();
        var pilot = new StoredCharacter(42, "Pilot", "refresh", [], Now);
        store.Upsert(pilot);
        Task refresh;
        using (var locked = ProcessMutex.Open(store.MutexName))
        {
            Assert.True(locked.WaitOne(TimeSpan.FromSeconds(10)));
            try
            {
                refresh = roster.RefreshAsync();
                Assert.Empty(roster.Current!.Characters);
                Assert.False(refresh.IsCompleted);
            }
            finally { locked.ReleaseMutex(); }
        }
        await refresh.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Empty(Assert.Single(roster.Current!.Characters).RefreshToken);
        store.Upsert(pilot with { Scopes = [TradingOrderService.OrdersScope] });
        await roster.RefreshAsync();
        Assert.Equal([TradingOrderService.OrdersScope], Assert.Single(roster.Current!.Characters).Scopes);
    }

    [Fact]
    public Task AFailedSpeechVoiceSaveRestoresTheLastSuccessfulSelection() => OnBoard("settings-voice", _ =>
    {
        using var temp = new TempData();
        using var settings = new SettingsStore(Path.Combine(temp.Folder.FullName, "computer.json"), watch: false);
        var picker = SettingsControls.SavedPicker("Voice", ["George", "Nicole", "System"], () => settings.Current.SpeechVoice, name =>
        {
            if (name == "System") return false;
            settings.Update(c => c.SpeechVoice = name);
            return true;
        }, 108);
        Assert.Equal("George", picker.SelectedItem);
        picker.SelectedItem = "Nicole";
        Assert.Equal("Nicole", settings.Current.SpeechVoice);
        picker.SelectedItem = "System";
        Assert.Equal("Nicole", picker.SelectedItem);
        Assert.Equal("Nicole", settings.Current.SpeechVoice);
    });

    [Fact]
    public Task PushSetupHasDirectTestAndSavingLeavesThePhoneListenerOff() => OnBoard("settings-alerts-setup", window =>
    {
        Assert.True(Assert.Single(Buttons(window), b => Equals(b.Content, "Send test")).IsEnabled);
        Assert.DoesNotContain(Buttons(window), b => Equals(b.Content, "Preview test"));
        Click(window, "Save");
        Assert.Contains(Buttons(window), b => Equals(b.Content, "Edit ntfy"));
        Assert.Contains("ntfy.sh", Labels(window));
        var config = new ComputerConfig();
        AlertsProjection.SaveTopic(config, "https://ntfy.sh/test", AwayAlerts.Gate);
        Assert.False(config.WebUi);
        Assert.False(AlertsProjection.CanSaveTopic(config.PushUrl!, AwayAlerts.None));
    });

    [Fact]
    public async Task PhoneTracksReadinessAndUpdatesAgeOnTheSameLabel()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopBoardTests));
        await session.Dispatch(() =>
        {
            using var replay = Replay();
            replay.Get<BoardComputer>().UseDemoData();
            var owner = new Window();
            using var phone = new PhonePage(new BoardData(replay.Services, "settings-phone-paired"), owner, _ => { }, default, () => { });
            owner.Content = phone.View;
            owner.Show();
            try
            {
                phone.Refresh();
                var age = Assert.Single(owner.GetVisualDescendants().OfType<TextBlock>(), l => l.Text?.StartsWith("Last seen", StringComparison.Ordinal) == true);
                var before = age.Text;
                replay.Time.Advance(TimeSpan.FromMinutes(10));
                phone.Refresh();
                Assert.Contains(age, owner.GetVisualDescendants().OfType<TextBlock>());
                Assert.NotEqual(before, age.Text);
                Assert.Contains("Sharing on", Labels(owner));
                Assert.Equal("Unavailable", PhoneProjection.Build(true, true, false, "Port unavailable", null, null, null).Status);
            }
            finally { owner.Close(); }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("settings-intel-channels-test", "Urgent", false)]
    [InlineData("settings-intel-channels-cooldown", "Cooldown", false)]
    [InlineData("settings-intel-channels-expired", "Expired line", true)]
    public Task IntelShowsThePasteResultAndLastMatchingLines(string sample, string delivery, bool expired) => OnBoard(sample, window =>
    {
        var labels = Labels(window);
        Assert.Contains("Last matching lines", labels);
        Assert.Contains("Kedama Intel", labels);
        Assert.Contains("Expired", labels);
        if (expired)
        {
            Assert.DoesNotContain("Hostiles reported", labels);
            Assert.Contains(delivery, labels);
        }
        else
        {
            Assert.Contains("Hostiles reported", labels);
            Assert.Contains("Clear report", labels);
            Assert.Contains(delivery, labels);
        }
    });

    [Fact]
    public void AssistantUsesDistinctLastUseLabelsAndShowsClientsInOrder()
    {
        var rows = AssistantProjection.Rows(BoardSample.SettingsClients());
        Assert.Equal(["Claude Code", "Claude Desktop", "Codex", "MCP Inspector", "Other MCP client"], rows.Select(r => r.Name));
        Assert.Equal("Awaiting first use", rows[0].LastUsed);
        Assert.Equal("—", rows[1].LastUsed);
        Assert.Equal("Nov 30, 09:44", rows[2].LastUsed);
    }

    [Fact]
    public void AssistantUsesTheCurrentHostAndPassesEveryArgumentSeparately()
    {
        var windows = AssistantSetup.ForLaunch(true, "app.exe", null, @"C:\Apps\100%PATH%! & EVE\eve-board-computer-mcp.exe");
        var cmd = AssistantSetup.StartInfo(@"C:\Apps\codex.cmd", windows, claude: false);
        Assert.Equal(windows.Executable, cmd.Environment["EVEBC_SETUP_EXE"]);
        Assert.Contains("\"%EVEBC_SETUP_EXE%\"", cmd.Arguments);
        var windowsClaude = AssistantSetup.StartInfo(@"C:\Apps\claude.exe", windows, claude: true);
        Assert.Equal(["mcp", "add", "--scope", "user", "eve-board-computer", "--", windows.Executable], windowsClaude.ArgumentList);

        var root = Path.GetTempPath();
        var dll = Path.Combine(root, "EVE ' & test", "eve-board-computer.dll");
        var managed = AssistantSetup.ForLaunch(false, "/opt/dotnet", dll, "");
        Assert.Equal("/opt/dotnet", managed.Executable);
        Assert.Equal([dll, "--mcp"], managed.Arguments);
        Assert.Contains("'\\''", managed.ShellText);
        var claude = AssistantSetup.StartInfo("/usr/local/bin/claude", managed, claude: true);
        Assert.Equal(["mcp", "add", "--scope", "user", "eve-board-computer", "--", "/opt/dotnet", dll, "--mcp"], claude.ArgumentList);
        var selfContained = AssistantSetup.ForLaunch(false, "/opt/eve-board-computer", null, "");
        Assert.Equal("'/opt/eve-board-computer' --mcp", selfContained.ShellText);
        Assert.Equal(["mcp", "add", "eve-board-computer", "--", "/opt/eve-board-computer", "--mcp"],
            AssistantSetup.StartInfo("/opt/codex", selfContained, claude: false).ArgumentList);
    }

    [Fact]
    public async Task AssistantCommandExchangesMcpMessagesWhileInputStaysOpen()
    {
        using var temp = new TempData();
        var app = typeof(BoardWindow).Assembly.Location;
        var host = Path.Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? "/usr/local/share/dotnet", "dotnet");
        var executable = Path.Combine(Path.GetDirectoryName(app)!, "eve-board-computer");
        if (OperatingSystem.IsWindows()) executable += ".exe";
        var command = AssistantSetup.ForLaunch(OperatingSystem.IsWindows(), File.Exists(host) ? host : executable, app,
            AssistantSetup.LauncherPath);
        var start = new ProcessStartInfo(command.Executable)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in command.Arguments) start.ArgumentList.Add(argument);
        start.Environment["EVEBC_DATA"] = temp.Folder.FullName;
        using var process = Process.Start(start)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var stderr = process.StandardError.ReadToEndAsync(limit.Token);
        try
        {
            const string initialize = """
                {"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"Settings test","version":"1"}}}
                """;
            await process.StandardInput.WriteLineAsync(initialize.AsMemory(), limit.Token);
            var first = await process.StandardOutput.ReadLineAsync(limit.Token);
            Assert.NotNull(first);
            using var initialized = JsonDocument.Parse(first);
            Assert.Equal("2025-06-18", initialized.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());

            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""".AsMemory(), limit.Token);
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"ping"}""".AsMemory(), limit.Token);
            var second = await process.StandardOutput.ReadLineAsync(limit.Token);
            Assert.NotNull(second);
            using var pong = JsonDocument.Parse(second);
            Assert.Equal(1, pong.RootElement.GetProperty("id").GetInt32());
            process.StandardInput.Close();
            await process.WaitForExitAsync(limit.Token);
            Assert.True(process.ExitCode == 0, await stderr);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    [Fact]
    public void PromptPreviewRequiresTheSameFieldsAsTheMcpPrompt()
    {
        var simple = AssistantQuestions.Prompts[0];
        Assert.StartsWith("Give me a situation report", AssistantProjection.Prompt(simple, AssistantProjection.Fields(simple), []));
        var eft = AssistantQuestions.Prompts.Single(p => p.ToString() == "Check Fit");
        var fields = AssistantProjection.Fields(eft);
        Assert.Contains(fields, field => field is { Label: "EFT", Required: true, Multiline: true });
        Assert.Null(AssistantProjection.Prompt(eft, fields, new string?[fields.Length]));
    }

    [Fact]
    public void KillAlertsOfferOnlyTheVerifiedKillLink()
    {
        var alert = new Alert(Now, 2, "kill", "Nearby kill", "https://zkillboard.com/kill/123/");
        Assert.Equal(alert.Url, TimerEventProjection.Build(alert).KillLink?.AbsoluteUri);
        Assert.Null(TimerEventProjection.Build(alert with { Url = "https://example.com/kill/123/" }).KillLink);
    }

    [Fact]
    public void ClaudeDesktopUsesThePackageForItsPlatform()
    {
        var client = AssistantProjection.Rows([]).Single(c => c.Name == "Claude Desktop");
        Assert.Equal(OperatingSystem.IsWindows() ? "Download .mcpb" : "Copy command", client.Action);
    }

    [Fact]
    public void OptionalModuleApprovalIsBoundToTheFileHash()
    {
        var config = new ComputerConfig();
        var module = BoardSample.SettingsModules()[0];
        ModuleSetting.From(module, config).Apply(config);
        Assert.True(ModuleSetting.From(module, config).Approved);
        Assert.False(ModuleSetting.From(module with { Sha256 = "replaced" }, config).Approved);
        ModuleSetting.From(module, config).Apply(config);
        Assert.False(ModuleSetting.From(module, config).Approved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadCannotDismissUntilTheWorkExits(bool cancel)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var work = new DownloadOperation(async stop =>
        {
            started.SetResult();
            await release.Task;
            if (cancel) Assert.True(stop.IsCancellationRequested);
        }, default);
        await started.Task;
        if (cancel)
        {
            Assert.False(work.RequestClose());
            Assert.True(work.Cancelling);
            Assert.False(work.Work.IsCompleted);
        }
        release.SetResult();
        await work.Work;
        Assert.True(work.RequestClose());
        Assert.Equal(cancel, work.Cancelling);
    }

    private static ReplayEngine Replay() => new(Now, new(), configure: b => b.AddWebUi());

    private static async Task OnBoard(string sample, Action<BoardWindow> check)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopBoardTests));
        await session.Dispatch(() =>
        {
            using var replay = Replay();
            replay.Get<BoardComputer>().UseDemoData();
            var window = new BoardWindow(replay.Services, sample, "Settings");
            try
            {
                window.Show();
                window.UpdateLayout();
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                check(window);
            }
            finally { window.Stop(); window.Close(); }
        }, CancellationToken.None);
    }

    private static IEnumerable<Button> Buttons(Window window) => window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible);
    private static string[] Labels(Window window) => window.GetVisualDescendants().OfType<TextBlock>().Where(b => b.IsEffectivelyVisible)
        .Select(b => b.Text).OfType<string>().ToArray();
    private static void Click(Window window, string label)
    {
        Assert.Single(Buttons(window), b => Equals(b.Content, label)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.UpdateLayout();
    }

    private sealed class TempData : IDisposable
    {
        internal DirectoryInfo Folder { get; } = Directory.CreateTempSubdirectory("evebc-settings-");
        public void Dispose() => Folder.Delete(recursive: true);
    }
}
