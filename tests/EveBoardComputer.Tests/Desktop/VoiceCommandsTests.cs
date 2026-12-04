#if WINDOWS
using EveBoardComputer.Esi;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Setup;

namespace EveBoardComputer.Tests.Desktop;

[Trait("Platform", "Windows")]
public sealed class VoiceCommandsTests
{
    [Theory]
    [InlineData("status", "status")]
    [InlineData("computer status report", "status")]
    [InlineData("Computer, how am I doing", "session")]
    [InlineData("is it safe", "danger")]
    [InlineData("mute for ten minutes", "mute")]
    [InlineData("open the pod bay doors", null)]
    public void Phrases_MapToCommands(string said, string? command)
        => Assert.Equal(command, VoiceCommands.Command(said));

    [Theory]
    [InlineData("Ctrl+Alt+Space", 0x3u, 0x20u)]
    [InlineData("shift+F9", 0x4u, 0x78u)]
    [InlineData("Ctrl+Alt+9", 0x3u, 0x39u)]
    [InlineData("Ctrl+0", 0x2u, 0x30u)]
    [InlineData("Ctrl+D1", 0x2u, 0x31u)]
    public void Hotkeys_Parse(string text, uint mods, uint key)
        => Assert.Equal((mods, key), VoiceCommands.ParseHotkey(text));

    [Theory]
    [InlineData("Space")]        // a bare key would steal typing
    [InlineData("Ctrl+Nope")]
    [InlineData("Ctrl+09")]
    [InlineData("Ctrl+LButton")]
    [InlineData("Ctrl+None")]
    [InlineData("Ctrl+ControlKey")]
    [InlineData("Ctrl+ShiftKey, F9")]
    [InlineData("Ctrl+F9+Space")]
    [InlineData("")]
    public void BadHotkeys_AreRejected(string text)
        => Assert.Null(VoiceCommands.ParseHotkey(text));

    [Fact]
    public void MissingMicrophoneDisposesTheRecognizerAndReportsAudioUnavailable()
    {
        var engine = new Recognizer();
        var cause = new InvalidOperationException();
        var failure = Assert.Throws<VoiceCommands.MicrophoneUnavailableException>(() =>
            VoiceCommands.ConfigureRecognizer(engine, _ => { }, _ => throw cause));
        Assert.True(engine.Disposed);
        Assert.Same(cause, failure.InnerException);
        Assert.Equal("No microphone available.", failure.Message);
    }

    [Theory]
    [InlineData(null, false, false, "Jita: activity unavailable.")]
    [InlineData(20, true, true, "Jita: activity unavailable.")]
    [InlineData(0, false, false, "Jita: 0 ship kills in the last hour.")]
    [InlineData(0, true, false, "Jita: 0 ship kills in the last hour, normal for the hour.")]
    [InlineData(20, false, false, "Jita: 20 ship kills in the last hour.")]
    [InlineData(20, true, false, "Jita: 20 ship kills in the last hour, 4 times its usual for this hour.")]
    public async Task DangerReportsOnlyCoveredActivityAndAvailableBaseline(int? kills, bool hasBaseline, bool stale, string expected)
    {
        const long system = 30000142;
        var page = new EsiPage<List<SystemKills>>(kills switch
        {
            null => null,
            0 => [new() { SystemId = 30002187, ShipKills = 12 }],
            _ => [new() { SystemId = system, ShipKills = kills.Value }]
        }, 1)
        {
            ObservedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            FreshUntil = DateTimeOffset.UtcNow.AddMinutes(stale ? -1 : 5)
        };
        var baseline = hasBaseline ? new DangerBaseline { Days = 10, Systems = { [system] = new int[24] } } : null;
        if (baseline is not null) baseline.Systems[system][8] = 50;

        Assert.Equal(expected, await VoiceCommands.DangerReplyAsync("Jita", system, 8, baseline, () => Task.FromResult(page)));
    }

    private sealed class Recognizer : IDisposable
    {
        internal bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }
}
#endif
