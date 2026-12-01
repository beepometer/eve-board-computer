using EveBoardComputer.Auth;
using EveBoardComputer.Tray;

namespace EveBoardComputer.Tests.Tray;

[Trait("Platform", "Windows")]
public sealed class CharacterRosterTests
{
    [Fact]
    public async Task AContendedRefreshLeavesTheSnapshotReadableAndFileChangesArePublished()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var store = new TokenStore(new() { TokenFile = Path.Combine(temp.FullName, "tokens.bin") });
            var roster = new CharacterRoster(store);
            await roster.RefreshAsync();
            Assert.Empty(roster.Current!.Characters);
            var pilot = new StoredCharacter(42, "Demo Pilot", "demo-token", [], DateTimeOffset.UtcNow);
            store.Upsert(pilot);

            Task refresh;
            using (var locked = new Mutex(true, store.MutexName))
            {
                try
                {
                    refresh = roster.RefreshAsync();
                    Assert.Empty(roster.Current!.Characters);
                    Assert.False(refresh.IsCompleted);
                }
                finally { locked.ReleaseMutex(); }
            }

            await refresh.WaitAsync(TimeSpan.FromSeconds(15));
            var visible = Assert.Single(roster.Current!.Characters);
            Assert.Equal("Demo Pilot", visible.Name);
            Assert.Empty(visible.RefreshToken);
            store.Upsert(pilot with { Scopes = ["esi-location.read_location.v1"] });
            await roster.RefreshAsync();
            Assert.Equal(["esi-location.read_location.v1"], Assert.Single(roster.Current!.Characters).Scopes);
            store.Remove(42);
            await roster.RefreshAsync();
            Assert.Empty(roster.Current!.Characters);
        }
        finally { temp.Delete(recursive: true); }
    }
}
