using EveBoardComputer.Computer;

namespace EveBoardComputer.Tests.Computer;

public class VoiceTests
{
    [Fact]
    public void Compose_SpeaksUrgentIndividuallyAndSummarizesTheRest()
    {
        var t = DateTime.UtcNow;
        var batch = new List<SpeechArbiter.Item>
        {
            new("Camp ahead.", 2, "route", t),
            new("Tama gate.", 2, "route", t),
            new("Hold.", 2, "route", t),
            new("Kill 3 jumps out, Tama.", 2, "kill", t),
            new("Kill 2 jumps out, Kedama.", 2, "kill", t),
            new("Kill 4 jumps out, Nourvukaiken.", 2, "kill", t),
            new("Warning. Warp scramble attempt from X.", 2, "combat", t),
            new("Intel. Tama, two jumps out.", 2, "intel", t),
        };

        var lines = SpeechArbiter.Compose(batch);

        Assert.Equal("Warning. Warp scramble attempt from X.", lines[0].Text);
        Assert.Equal(5, lines.Count);
        Assert.Contains("3 kills nearby", lines[4].Text);
        Assert.Contains("Intel. Tama, two jumps out", lines[4].Text);
    }

    [Fact]
    public void Compose_KeepsSmallBatchesAndTestPhrasesVerbatim()
    {
        var t = DateTime.UtcNow;
        var lines = SpeechArbiter.Compose([new("Hello.", 0, "say", t), new("Kill in your system, Amarr.", 2, "kill", t), new("Intel. Sarum Prime, one jump out.", 2, "intel", t)]);

        Assert.Equal(["Hello.", "Kill in your system, Amarr.", "Intel. Sarum Prime, one jump out."], lines.Select(l => l.Text));
    }
}
