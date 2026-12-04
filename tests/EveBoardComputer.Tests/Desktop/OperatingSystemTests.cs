using System.Xml.Linq;
using EveBoardComputer.Computer;
using EveBoardComputer.Desktop;
using EveBoardComputer.Logs;
using EveBoardComputer.Setup;
using EveBoardComputer.Tests.Computer.Replay;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Desktop;

public sealed class OperatingSystemTests
{
    [Theory]
    [InlineData("EVE - Demo Pilot", 7u, 7u, true)]
    [InlineData("EVE - Other Pilot", 7u, 7u, false)]
    [InlineData("EVE", 7u, 7u, false)]
    [InlineData("EVE - Demo Pilot", 7u, 8u, false)]
    [InlineData("EVE - Demo Pilot", 0u, 0u, false)]
    public void AutomaticCopyRequiresFollowedPilotAndForegroundOwner(string title, uint owner, uint foreground, bool valid)
        => Assert.Equal(valid, ClipboardProof.Matches("Demo Pilot", title, owner, foreground));

    [Fact]
    public async Task AutomaticClipboardAnalysisRejectsAReplacementAfterValidation()
    {
        var now = DateTime.UtcNow;
        using var replay = new ReplayEngine(now, new());
        var computer = replay.Get<BoardComputer>();
        computer.UseDemoData();
        computer.Configure(c => c.ClipboardIntel = true);
        var pilot = BoardSample.Pilots(now)[0];
        replay.Pilot.SetWho(pilot);
        replay.Pilot.SetOnline(true);
        replay.Pilot.MoveTo(ReplayEngine.Tama, radius: 1);
        uint sequence = 42;
        int reads = 0;
        var listener = new FollowedClipboard(new(replay.Services, null), () => sequence, () =>
        {
            reads++;
            return "ABC-123\tCosmic Signature\tWormhole\tUnstable Wormhole\t100.0%\t4 AU";
        });
        var scope = new ScanMemory.Scope(pilot.CharacterId, ReplayEngine.Tama);
        await listener.Copied(41, "EVE - Demo Pilot", 7, 7, default);
        await listener.Copied(sequence, "EVE - Other Pilot", 7, 7, default);
        Assert.NotNull(await listener.AnalyzeAsync(() => { }, default));
        await listener.Copied(++sequence, "EVE - Demo Pilot", 7, 8, default);
        Assert.Equal(0, reads);
        Assert.Empty(computer.Scans.Results(scope));
        await listener.Copied(++sequence, "EVE - Demo Pilot", 7, 7, default);
        Assert.Equal("Probe", Assert.Single(computer.Scans.Results(scope)).Kind);
        Assert.Null(await listener.AnalyzeAsync(() => { }, default));
        Assert.Equal(1, reads);
    }

    [Theory]
    [InlineData(0u, false, false)]
    [InlineData(41u, false, true)]
    [InlineData(41u, true, true)]
    [InlineData(42u, false, false)]
    public void AutomaticCopyRejectsReplacementBeforeOrDuringRead(uint sequence, bool replace, bool readExpected)
    {
        uint current = 41;
        bool read = false;
        var result = ClipboardProof.Read(sequence, () => current, () => { read = true; if (replace) current++; return "copy"; });
        Assert.Equal(readExpected, read);
        Assert.Equal(sequence == current ? "copy" : null, result.Text);
        Assert.Equal(sequence == current ? null : "Clipboard changed", result.Error);
        Assert.Equal("Clipboard busy", ClipboardProof.Read(1, () => 1, () => throw new UnauthorizedAccessException()).Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrDeniedNotificationsKeepStopInBanner(bool denied)
    {
        var notice = BoardNotice.From(BoardSample.Reroute("auto"));
        var calls = 0;
        await DesktopNotifications.Deliver(denied ? new Denied() : null, (shown, invoke, _) =>
        {
            Assert.Same(notice, shown);
            Assert.Equal("Stop", shown.Button);
            invoke();
            return Task.CompletedTask;
        }, notice, () => calls++, CancellationToken.None, NullLogger.Instance);
        Assert.Equal(1, calls);
    }

    private sealed class Denied : IDesktopAlerts
    {
        public Task ShowAsync(BoardNotice notice, Action invoke, CancellationToken stop) => throw new UnauthorizedAccessException();
    }

    [Fact]
    public void NotificationStopRetainsThePilotAndRouteOnSaveFailure()
    {
        var cue = BoardSample.Reroute("auto");
        var notice = BoardNotice.From(cue);
        var retry = notice.TryStop((_, _) => throw new RouteFeature.StopSaveException(new IOException()));
        Assert.Equal("Stop not saved. Retry.", retry!.Detail);
        Assert.Equal("Stop", retry.Button);
        (long Pilot, Guid Id)? stopped = null;
        Assert.Null(retry.TryStop((pilot, id) => stopped = (pilot, id)));
        Assert.Equal((cue.PilotId, cue.StopRouteId!.Value), stopped);
        Assert.Null(notice.TryStop((_, _) => throw new InvalidOperationException())!.Button);
        Assert.Null(BoardNotice.From(BoardSample.Reroute("stopped")).Button);
    }

    [Theory]
    [InlineData(false, "Mute 30 min")]
    [InlineData(true, "Resume alerts")]
    public void TrayCommandsFollowMuteState(bool muted, string mute) =>
        Assert.Equal(["Open", "Analyze clipboard", "Fights", mute, "Pair phone", "Quit"], BoardTray.Labels(muted));

    [Fact]
    public void VoiceCommandSettingBindsOnlyWhenAnAdapterExists()
    {
        using var absent = new DesktopVoice(null, NullLogger.Instance);
        absent.Update(true);
        absent.Update(false);
        VoiceBinding? binding = null;
        using var voice = new DesktopVoice(() => binding = new(), NullLogger.Instance);
        voice.Update(false);
        Assert.Null(binding);
        voice.Update(true);
        voice.Update(true);
        Assert.Equal(1, binding!.Rebinds);
        voice.Update(false);
        Assert.True(binding.Disposed);
    }

    private sealed class VoiceBinding : IVoiceCommands
    {
        internal int Rebinds;
        internal bool Disposed;
        public void Rebind() => Rebinds++;
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void AutostartKeepsLiteralArgumentsAndCanBeRemoved()
    {
        string[] args = ["/dir with $x/50%/dotnet", "/x & y/\"quotes\".dll", "--desktop"];
        var plist = XDocument.Parse(UnixAutostart.Plist(args));
        Assert.Equal(args, plist.Descendants("array").Elements("string").Select(e => e.Value));
        var entry = UnixAutostart.DesktopEntry(args);
        Assert.Contains($"Icon={BoardIdentity.Id}\nTerminal=false\n", entry);
        Assert.Contains("Exec=\"/dir with \\\\$x/50%%/dotnet\" \"/x & y/\\\\\"quotes\\\\\".dll\" \"--desktop\"", entry);
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(folder.FullName, "startup", "app.desktop");
            var adapter = new UnixAutostart(file, entry);
            Assert.False(adapter.Enabled);
            adapter.Enabled = true;
            Assert.Equal(entry, File.ReadAllText(file));
            Assert.True(adapter.Enabled);
            adapter.Enabled = false;
            Assert.False(File.Exists(file));
            File.WriteAllText(file, "blocked");
            var blocked = new UnixAutostart(Path.Combine(file, "app.desktop"), entry);
            Assert.ThrowsAny<IOException>(() => blocked.Enabled = true);
            Assert.False(blocked.Enabled);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void LinuxDiscoversSecondarySteamLibraryWineAndExplicitOverride()
    {
        var home = Directory.CreateTempSubdirectory();
        try
        {
            var steam = Directory.CreateDirectory(Path.Combine(home.FullName, ".local/share/Steam/steamapps"));
            var library = Path.Combine(home.FullName, "Games Library");
            File.WriteAllText(Path.Combine(steam.FullName, "libraryfolders.vdf"), $"\"path\" \"{library.Replace("\\", "\\\\")}\"");
            var logs = Directory.CreateDirectory(Path.Combine(library, "steamapps/compatdata/8500/pfx/drive_c/users/steamuser/Documents/EVE/logs"));
            Assert.Equal(logs.FullName, LinuxLogDiscovery.Resolve(home.FullName, null, null));
            var wine = Path.Combine(home.FullName, "custom");
            var custom = Directory.CreateDirectory(Path.Combine(wine, "drive_c/users/pilot/Documents/EVE/logs"));
            Assert.Equal(custom.FullName, LinuxLogDiscovery.Resolve(home.FullName, wine, null));
            Assert.Equal("override", new EveLogOptions { Path = "override" }.ResolvedPath);
        }
        finally { home.Delete(true); }
    }

    [Fact]
    public void MissingPlayerAndIdleAdaptersHideTheirOptions()
    {
        Assert.False(SpeechPlayers.Linux(_ => null).Available);
        Assert.Equal(["George", "Nicole"], SpeechPlayers.Linux(n => n == "aplay" ? "/bin/aplay" : null).Choices);
        Assert.Equal(["System"], SpeechPlayers.Linux(n => n == "espeak-ng" ? "/bin/espeak-ng" : null).Choices);
        Assert.Null(LinuxInputIdle.Hint("unavailable"));
        Assert.Equal(TimeSpan.Zero, LinuxInputIdle.Hint("no"));
        Assert.Equal(TimeSpan.FromMinutes(5), LinuxInputIdle.Hint("yes"));
    }
}
