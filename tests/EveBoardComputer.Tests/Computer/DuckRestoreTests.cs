using EveBoardComputer.Computer;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Computer;

/// <summary>Restoring EVE's volume after a crash while ducked (pure parts; no audio sessions touched).</summary>
public sealed class DuckRestoreTests
{
    [Fact]
    public void RestoreTarget_SameProcessStillDucked_GetsItsVolumeBack()
    {
        List<Ambient.DuckedSession> saved = [new(100, 0.8f, 0.28f)];

        Assert.Equal(0.8f, Ambient.RestoreTarget(saved, 100, 0.28f));
        Assert.Null(Ambient.RestoreTarget(saved, 100, 0.5f)); // the pilot set it by hand since: leave it
    }

    [Fact]
    public void RestoreTarget_RestartedClientAtTheDuckedLevel_IsRestored()
    {
        List<Ambient.DuckedSession> saved = [new(100, 0.8f, 0.28f), new(200, 1.0f, 0.35f)];

        Assert.Equal(1.0f, Ambient.RestoreTarget(saved, 999, 0.35f)); // Windows kept the turned-down level for the new process
        Assert.Null(Ambient.RestoreTarget(saved, 999, 0.9f));
    }

    [Fact]
    public void DuckedSessions_RoundTrip_AndBadFilesCountAsNone()
    {
        List<Ambient.DuckedSession> saved = [new(100, 0.8f, 0.28f), new(4242, 1.0f, 0.35f)];

        Assert.Equal(saved, Ambient.ParseDucked(Ambient.SerializeDucked(saved)));
        Assert.Empty(Ambient.ParseDucked("not json"));
        Assert.Empty(Ambient.ParseDucked("null"));
        Assert.Empty(Ambient.ParseDucked("""[{"Pid":1,"Original":7,"Ducked":0.2}]""")); // out of range
    }

    [Fact]
    public void RestoreAfterCrash_WithoutAFile_DoesNothing()
    {
        var folder = Path.Combine(Path.GetTempPath(), "evebc-duck-" + Guid.NewGuid().ToString("N"));
        var ambient = new Ambient(NullLogger.Instance, new HttpClient(), folder);

        ambient.RestoreAfterCrash();
        ambient.RestoreEve();

        Assert.False(File.Exists(Path.Combine(folder, "ducked-volumes.json")));
    }
}
