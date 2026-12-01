using EveBoardComputer.Computer;

namespace EveBoardComputer.Tests.Computer;

public sealed class AbyssVisitTests
{
    private static readonly DateTime Entry = new(2026, 1, 2, 15, 58, 55, DateTimeKind.Utc);
    private static GameLogFeature.AbyssVisit Visit() => new(32000042, Entry);

    [Fact]
    public void TimerWarnsOnceAtEachThresholdAndStopsAtDeadline()
    {
        var visit = Visit();
        Assert.Null(visit.Timer(Entry.AddMinutes(15).AddTicks(-1)));
        Assert.Equal((5, 0, Entry.AddMinutes(18)), visit.Timer(Entry.AddMinutes(15)));
        Assert.Null(visit.Timer(Entry.AddMinutes(17)));
        Assert.Equal((2, 1, Entry.AddMinutes(19)), visit.Timer(Entry.AddMinutes(18)));
        Assert.Equal((1, 2, Entry.AddMinutes(20)), visit.Timer(Entry.AddMinutes(19)));
        Assert.Null(visit.Timer(Entry.AddMinutes(20).AddTicks(-1)));
        Assert.Null(visit.Timer(Entry.AddMinutes(20)));
    }

    [Fact]
    public void BoundaryWarnsOnFirstFreshHitAndRearmsAfterThirtySecondsWithoutDamage()
    {
        var visit = Visit();
        var at = Entry.AddSeconds(10);
        Assert.False(visit.Boundary(at, at.AddSeconds(10)));
        Assert.True(visit.Boundary(at.AddSeconds(11), at.AddSeconds(11)));
        Assert.False(visit.Boundary(at.AddSeconds(12), at.AddSeconds(12)));
        Assert.False(visit.Boundary(at.AddSeconds(41), at.AddSeconds(41)));
        Assert.True(visit.Boundary(at.AddSeconds(71), at.AddSeconds(71)));
        Assert.False(visit.Boundary(at.AddSeconds(70), at.AddSeconds(72)));
        Assert.False(visit.Boundary(Entry.AddMinutes(20), Entry.AddMinutes(20)));
    }

    [Fact]
    public void PaceWarnsOncePerRoomWhenThereIsLessThanTwoMinutesPerRemainingRoom()
    {
        var visit = Visit();
        Assert.False(visit.Pace(Entry.AddMinutes(14)));
        Assert.True(visit.Pace(Entry.AddMinutes(14).AddSeconds(1)));
        Assert.False(visit.Pace(Entry.AddMinutes(15)));

        visit.EnterRoom(Entry.AddMinutes(15));
        visit.EnterRoom(Entry.AddMinutes(15));
        Assert.Equal(2, visit.Room);
        Assert.False(visit.Pace(Entry.AddMinutes(16)));
        Assert.True(visit.Pace(Entry.AddMinutes(16).AddSeconds(1)));
        Assert.False(visit.Pace(Entry.AddMinutes(17)));

        visit.EnterRoom(Entry.AddMinutes(17));
        Assert.False(visit.Pace(Entry.AddMinutes(18)));
        Assert.True(visit.Pace(Entry.AddMinutes(18).AddSeconds(1)));
        Assert.False(visit.Pace(Entry.AddMinutes(19)));
    }

    [Fact]
    public void NewRoomNeedsBothAGapAndAChangedHostileRoster()
    {
        var visit = Visit();
        visit.ObserveHostile(Entry.AddSeconds(1), "Ephialtes Lancer");
        visit.ObserveHostile(Entry.AddSeconds(5), "Karybdis Tyrannos");
        visit.ObserveHostile(Entry.AddSeconds(60), "Ephialtes Lancer");
        Assert.Equal(1, visit.Room);

        visit.ObserveHostile(Entry.AddSeconds(61), "Lucid Watchman");
        Assert.Equal(2, visit.Room);
        visit.ObserveHostile(Entry.AddSeconds(65), "Ephialtes Lancer");
        Assert.Equal(2, visit.Room);

        visit.ObserveHostile(Entry.AddSeconds(120), "Devoted Hunter");
        visit.ObserveHostile(Entry.AddSeconds(180), "Devoted Knight");
        Assert.Equal(3, visit.Room);
    }

    [Fact]
    public void AbyssFightStaysInOneRecordingAcrossQuietGaps()
    {
        var fight = new FightState();
        var site = PilotFix.Unknown with { SystemId = 32000042 };
        fight.FeedCombat(Entry, "250 from Ephialtes Lancer - Hits", Entry, site, abyssEntry: Entry);
        var recording = fight.Recording;
        var later = Entry.AddMinutes(4);
        Assert.False(fight.Active(later));
        fight.FeedCombat(later, "300 from Lucid Watchman - Hits", later, site, abyssEntry: Entry);

        Assert.Same(recording, fight.Recording);
        Assert.Equal(Entry, fight.Started);
        Assert.Equal(later, recording.LastCombat);
    }

    [Fact]
    public void LateFirstTimerSaysTheRealMinutesLeft()
    {
        var visit = Visit();
        Assert.Equal((3, 0, Entry.AddMinutes(18)), visit.Timer(Entry.AddMinutes(17)));
        Assert.Equal((2, 1, Entry.AddMinutes(19)), visit.Timer(Entry.AddMinutes(18)));
    }

    [Fact]
    public void ResumedVisitKeepsRecordedEntryAndRoom()
    {
        var roomStart = Entry.AddMinutes(9);
        var visit = new GameLogFeature.AbyssVisit(32000042, Entry, 2, roomStart);
        Assert.Equal(Entry.AddMinutes(20), visit.Deadline);
        Assert.Equal(2, visit.Room);
        Assert.Equal((5, 0, Entry.AddMinutes(18)), visit.Timer(Entry.AddMinutes(15)));
    }

    [Fact]
    public void UnknownRecordedRoomStartsAtRoomOne()
    {
        var visit = new GameLogFeature.AbyssVisit(32000042, Entry, 0, null);
        Assert.Equal(1, visit.Room);
    }
}
