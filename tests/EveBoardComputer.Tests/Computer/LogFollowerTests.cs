using EveBoardComputer.Computer;

namespace EveBoardComputer.Tests.Computer;

/// <summary>Following active log files instead of listing the folder every second (issue #19).</summary>
public sealed class LogFollowerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "evebc-follower-" + Guid.NewGuid().ToString("N"));

    public LogFollowerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string Write(string name, string text = "line\n")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void RescanDue_OnTheIntervalOrACreatedEvent()
    {
        var t = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        Assert.False(LogFollower.RescanDue(t, t.AddSeconds(5), created: false));
        Assert.True(LogFollower.RescanDue(t, t.AddSeconds(5), created: true));
        Assert.True(LogFollower.RescanDue(t, t + LogFollower.RescanEvery, false));
        Assert.InRange(LogFollower.RescanEvery, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void Expired_OnlyWhenNeitherTheFolderNorTheFollowerSawItWritten()
    {
        var now = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(LogFollower.Expired(now.AddHours(-13), now.AddHours(-13), now));
        // A long session: the folder's write time lags for a file EVE holds open, but it kept growing
        Assert.False(LogFollower.Expired(now.AddHours(-13), now.AddMinutes(-1), now));
        Assert.False(LogFollower.Expired(now.AddHours(-1), now.AddHours(-13), now));
    }

    [Fact]
    public void FirstListing_TracksRecentFiles_FromTheirEnd_AndSkipsOldOnes()
    {
        Write("recent.txt");
        var old = Write("old.txt");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-13));
        using var f = new LogFollower(_dir);
        var added = new List<LogFollower.Tracked>();
        var files = f.Poll(DateTime.UtcNow, added);
        var t = Assert.Single(files);
        Assert.Equal("recent.txt", t.File.Name);
        Assert.False(t.FromStart);
        Assert.Single(added);
    }

    [Fact]
    public void BetweenListings_OnlyTrackedFilesAreLookedAt()
    {
        Write("a.txt");
        using var f = new LogFollower(_dir);
        var now = DateTime.UtcNow;
        f.Poll(now);
        File.AppendAllText(Path.Combine(_dir, "a.txt"), "more\n"); // growth: no Created event, no listing
        f.Poll(now.AddSeconds(1));
        f.Poll(now.AddSeconds(10));
        Assert.Equal(1, f.Scans);
        f.Poll(now + LogFollower.RescanEvery);
        Assert.Equal(2, f.Scans);
    }

    [Fact]
    public void AFileCreatedLater_IsReadFromItsStart()
    {
        Write("a.txt");
        using var f = new LogFollower(_dir);
        var now = DateTime.UtcNow;
        f.Poll(now);
        Write("login.txt", "header\n");
        var added = new List<LogFollower.Tracked>();
        f.Poll(now + LogFollower.RescanEvery, added); // found by the watcher or the periodic listing at the latest
        var t = Assert.Single(added);
        Assert.Equal("login.txt", t.File.Name);
        Assert.True(t.FromStart);
    }

    [Fact]
    public void FilesNotWrittenFor12Hours_AndDeletedFiles_AreDropped()
    {
        var a = Write("a.txt");
        var b = Write("b.txt");
        using var f = new LogFollower(_dir);
        var now = DateTime.UtcNow;
        Assert.Equal(2, f.Poll(now).Count);
        File.SetLastWriteTimeUtc(a, now.AddHours(-1)); // stale on disk, but this follower saw it at "now"
        File.Delete(b);
        var dropped = new List<string>();
        var files = f.Poll(now.AddHours(13), dropped: dropped);
        Assert.Empty(files);
        Assert.Equal(2, dropped.Count);
        Assert.Contains(a, dropped, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Grew_NotesGrowthOfARefreshedFile()
    {
        var a = Write("a.txt");
        using var f = new LogFollower(_dir);
        var t = Assert.Single(f.Poll(DateTime.UtcNow));
        t.File.Refresh();
        Assert.False(LogFollower.Grew(t, DateTime.UtcNow));
        File.AppendAllText(a, "more\n");
        t.File.Refresh();
        Assert.True(LogFollower.Grew(t, DateTime.UtcNow));
    }
}
