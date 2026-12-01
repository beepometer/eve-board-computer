using EveBoardComputer.Tray;

namespace EveBoardComputer.Tests.Tray;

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
    public void Hotkeys_Parse(string text, uint mods, uint key)
        => Assert.Equal((mods, key), VoiceCommands.ParseHotkey(text));

    [Theory]
    [InlineData("Space")]        // a bare key would steal typing
    [InlineData("Ctrl+Nope")]
    [InlineData("")]
    public void BadHotkeys_AreRejected(string text)
        => Assert.Null(VoiceCommands.ParseHotkey(text));
}
