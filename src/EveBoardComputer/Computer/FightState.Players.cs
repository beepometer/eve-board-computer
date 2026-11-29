using System.Runtime.CompilerServices;

namespace EveBoardComputer.Computer;

/// <summary>What each player in the fight has hit you with: for the duel (which of their fits did this).</summary>
public sealed partial class FightState
{
    /// <summary>A player's fire on you so far this fight.</summary>
    /// <param name="Weapon">The weapon named on most of their hits (null when the log named none).</param>
    /// <param name="TopHit">Their biggest single hit on you.</param>
    public sealed record PlayerFire(string Name, string? Weapon, long TopHit, int Hits, int Misses);

    private readonly Dictionary<string, (Dictionary<string, int> Weapons, long TopHit, int Hits, int Misses)> _playerFire = new(StringComparer.Ordinal);

    private void NotePlayerFire(string who, string weapon, long amount, bool miss)
    {
        if (!_playerFire.TryGetValue(who, out var f))
            f = (new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase), 0, 0, 0);
        if (weapon.Length > 0) f.Weapons[weapon] = f.Weapons.GetValueOrDefault(weapon) + 1;
        _playerFire[who] = (f.Weapons, Math.Max(f.TopHit, amount), f.Hits + (miss ? 0 : 1), f.Misses + (miss ? 1 : 0));
    }

    /// <summary>A player's fire on you this fight (null: they have not shot you).</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public PlayerFire? FireOf(string pilot)
        => _playerFire.TryGetValue(pilot, out var f)
            ? new PlayerFire(pilot, f.Weapons.Count == 0 ? null : f.Weapons.MaxBy(w => w.Value).Key, f.TopHit, f.Hits, f.Misses)
            : null;

    /// <summary>Players shooting you now (the last 30 seconds).</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public int PlayersOnYou(DateTime now) => Attackers(now).Count(a => a.Player);
}
