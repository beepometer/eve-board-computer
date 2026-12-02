using EveBoardComputer.Auth;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Tray;

/// <summary>Publishes the token store's roster without taking its mutex on the UI thread.</summary>
internal sealed class CharacterRoster(TokenStore store)
{
    internal sealed record Snapshot(IReadOnlyList<StoredCharacter> Characters, string? Recovery);

    private readonly SemaphoreSlim _read = new(1, 1);
    private volatile Snapshot? _current;
    private string? _stamp;

    internal Snapshot? Current => _current;
    internal Dictionary<long, StoredCharacter> PendingSettingsCleanup { get; } = [];

    internal Task RefreshAsync(bool force = false) => Task.Run(async () =>
    {
        await _read.WaitAsync();
        try
        {
            var stamp = FileStamp.Of(store.FilePath);
            if (!force && _current is not null && stamp == _stamp) return;
            var loaded = store.Read();
            var current = _current;
            if (current is null || loaded.Recovery != current.Recovery || !SameCharacters(loaded.Characters, current.Characters))
                _current = new(loaded.Characters.Select(c => c with { RefreshToken = "" }).ToList().AsReadOnly(), loaded.Recovery);
            _stamp = stamp;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _current ??= new([], "EVE logins unavailable");
        }
        finally { _read.Release(); }
    });

    private static bool SameCharacters(IReadOnlyList<StoredCharacter> left, IReadOnlyList<StoredCharacter> right)
        => left.Count == right.Count && left.Zip(right).All(pair =>
            pair.First.CharacterId == pair.Second.CharacterId && pair.First.GrantId == pair.Second.GrantId &&
            pair.First.Name == pair.Second.Name && pair.First.Scopes.SequenceEqual(pair.Second.Scopes));
}
