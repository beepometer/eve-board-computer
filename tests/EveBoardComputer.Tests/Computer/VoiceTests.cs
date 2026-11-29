using EveBoardComputer.Computer;

namespace EveBoardComputer.Tests.Computer;

public class VoiceTests
{
    [Fact]
    public void Compose_SpeaksUrgentIndividuallyAndSummarizesTheRest()
    {
        var batch = new List<(string, int, string)>
        {
            ("Kill 3 jumps out, Tama.", 1, "kill"),
            ("Kill 2 jumps out, Kedama.", 1, "kill"),
            ("Kill 4 jumps out, Nourvukaiken.", 1, "kill"),
            ("Warning. Warp scramble attempt from X.", 2, "combat"),
            ("Intel. Tama, two jumps out.", 1, "intel"),
        };

        var lines = BoardComputer.Compose(batch);

        Assert.Equal("Warning. Warp scramble attempt from X.", lines[0].Text);
        Assert.Equal(2, lines.Count);
        Assert.Contains("3 kills nearby", lines[1].Text);
        Assert.Contains("Intel. Tama, two jumps out", lines[1].Text);
    }

    [Fact]
    public void Compose_KeepsSmallBatchesAndTestPhrasesVerbatim()
    {
        var lines = BoardComputer.Compose([("Hello.", 0, "say"), ("Kill in your system, Amarr.", 2, "kill"), ("Intel. Sarum Prime, one jump out.", 1, "intel")]);

        Assert.Equal(["Hello.", "Kill in your system, Amarr.", "Intel. Sarum Prime, one jump out."], lines.Select(l => l.Text));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 3)]
    public void Chime_HasMoreNotesForHigherPriority(int priority, int notes)
    {
        var pcm = VoiceOutput.Chime(priority);
        Assert.NotEmpty(pcm);
        Assert.True(pcm.Max(s => Math.Abs((int)s)) < short.MaxValue * 0.35); // soft, never clipping
        // Rough note count: duration grows with notes
        Assert.InRange(pcm.Length / 22050.0, 0.2 * notes, 0.36 * notes + 0.1);
    }
}
