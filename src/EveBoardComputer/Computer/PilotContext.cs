using System.Threading.Channels;
using EveBoardComputer.Auth;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Computer;

/// <summary>
/// Where the followed pilot is, as one immutable value: who, which system, online, the systems
/// within the alert radius (jumps), and the static data it was worked out with. Replaced whole on
/// every change, so a reader that holds one sees fields that agree with each other.
/// </summary>
public sealed record PilotFix(StoredCharacter? Who, long SystemId, bool Online, IReadOnlyDictionary<long, int> Near, SdeLite? Sde)
{
    public static readonly PilotFix Unknown = new(null, 0, false, new Dictionary<long, int>(), null);

    /// <summary>The current system's name (null when unknown).</summary>
    public string? SystemName => Sde?.Systems.GetValueOrDefault(SystemId)?.Name;
}

/// <summary>What the features read about the pilot (the position feature writes it through <see cref="PilotTracker"/>).</summary>
public interface IPilotContext
{
    /// <summary>The latest fix: read it once into a local when several fields must agree.</summary>
    PilotFix Now { get; }

    /// <summary>Jumps from the pilot to a system, up to 12 (null: farther or unknown).</summary>
    int? JumpsTo(long systemId);
}

/// <summary>The one writer of the <see cref="PilotFix"/> (copy-on-write: readers never see a half-made change).</summary>
public sealed class PilotTracker : IPilotContext
{
    /// <summary>How far <see cref="JumpsTo"/> looks.</summary>
    public const int WideJumps = 12;

    private readonly object _write = new();
    private volatile PilotFix _now = PilotFix.Unknown;
    private readonly List<ChannelWriter<Movement>> _movements = [];

    internal sealed record Movement(long From, long To, DateTime? At);

    internal (long System, ChannelReader<Movement> Reader) ObserveMoves()
    {
        lock (_write)
        {
            var channel = Channel.CreateUnbounded<Movement>(new UnboundedChannelOptions { SingleReader = true });
            _movements.Add(channel.Writer);
            return (_now.SystemId, channel.Reader);
        }
    }
    // Distances up to 12 jumps from one system, worked out on first use after a jump (replaced whole, never changed)
    private volatile Wide? _wide;

    private sealed record Wide(long System, SdeLite Sde, Dictionary<long, int> Jumps);

    public PilotFix Now => _now;

    public int? JumpsTo(long systemId)
    {
        var fix = _now;
        if (fix.Sde is not { } sde || fix.SystemId == 0) return null;
        var wide = _wide;
        if (wide is null || wide.System != fix.SystemId || !ReferenceEquals(wide.Sde, sde))
            _wide = wide = new Wide(fix.SystemId, sde, Galaxy.Distances(sde, fix.SystemId, WideJumps, false));
        return wide.Jumps.TryGetValue(systemId, out var j) ? j : null;
    }

    public void SetSde(SdeLite sde) => Change(f => f with { Sde = sde });

    public void SetWho(StoredCharacter? who) => Change(f => ReferenceEquals(f.Who, who) ? f : f with { Who = who });

    public void SetOnline(bool online) => Change(f => f.Online == online ? f : f with { Online = online });

    /// <summary>The pilot is in this system now: the systems within <paramref name="radius"/> jumps are worked out again.</summary>
    public void MoveTo(long systemId, int radius, DateTime? at = null, long? fromLog = null)
    {
        lock (_write)
        {
            var old = _now;
            if (old.SystemId != systemId)
                _now = old.Sde is { } sde
                    ? old with { SystemId = systemId, Near = Galaxy.Distances(sde, systemId, Math.Clamp(radius, 0, 30), false) }
                    : old with { SystemId = systemId };
            // The log records the actual crossing even if the location poll already reached its destination.
            var from = fromLog ?? old.SystemId;
            if (systemId != 0 && from != systemId)
                foreach (var movement in _movements)
                    movement.TryWrite(new Movement(from, systemId, at));
        }
    }

    /// <summary>The alert radius changed: the same system, a new set of near systems.</summary>
    public void Resize(int radius)
        => Change(f => f.Sde is { } sde && f.SystemId != 0 ? f with { Near = Galaxy.Distances(sde, f.SystemId, radius, false) } : f);

    private void Change(Func<PilotFix, PilotFix> change)
    {
        lock (_write)
            _now = change(_now);
    }
}
