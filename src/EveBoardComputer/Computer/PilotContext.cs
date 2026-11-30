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
    public int Radius { get; init; } = ComputerConfig.DefaultRadius;
    internal bool? Docked { get; init; }
    internal DateTime? PhaseAt { get; init; }

    internal bool ConfirmedDocked(DateTime now) => Online && Docked == true
        && PhaseAt is { } at && now - at <= TimeSpan.FromSeconds(45);

    public sealed record GateLock(long ExitSystem, DateTime Until);
    public GateLock? ZarzakhLock { get; init; }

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
public sealed class PilotTracker(TimeProvider? time = null) : IPilotContext
{
    /// <summary>How far <see cref="JumpsTo"/> looks.</summary>
    public const int WideJumps = 12;

    private readonly object _write = new();
    private readonly object _character = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private volatile PilotFix _now = PilotFix.Unknown;
    private readonly List<ChannelWriter<Movement>> _movements = [];

    internal sealed record Movement(long From, long To, DateTime? At, long? CharacterId, bool GateCrossing, DateTime Observed);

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

    private sealed record Wide(long System, SdeLite Sde, long? ZarzakhExit, Dictionary<long, int> Jumps);

    public PilotFix Now
    {
        get
        {
            var fix = _now;
            if (fix.ZarzakhLock is null || fix.ZarzakhLock.Until > _time.GetUtcNow().UtcDateTime) return fix;
            lock (_write)
            {
                fix = _now;
                if (fix.ZarzakhLock is { } gate && gate.Until <= _time.GetUtcNow().UtcDateTime)
                    _now = fix = WithWatch(fix with { ZarzakhLock = null }, fix.SystemId, fix.Radius);
                return fix;
            }
        }
    }

    public int? JumpsTo(long systemId)
    {
        var fix = Now;
        if (fix.Sde is not { } sde || fix.SystemId == 0) return null;
        var wide = _wide;
        var exit = fix.ZarzakhLock?.ExitSystem;
        if (wide is null || wide.System != fix.SystemId || wide.ZarzakhExit != exit || !ReferenceEquals(wide.Sde, sde))
            _wide = wide = new Wide(fix.SystemId, sde, exit, Galaxy.Distances(sde, fix.SystemId, WideJumps, false, exit));
        return wide.Jumps.TryGetValue(systemId, out var j) ? j : null;
    }

    public void SetSde(SdeLite sde) => Change(f => WithWatch(f with { Sde = sde }, f.SystemId, f.Radius));

    internal event Action? CharacterChanged;

    public void SetWho(StoredCharacter? who)
    {
        lock (_character)
        {
            bool changed;
            lock (_write)
            {
                var fix = _now;
                if (ReferenceEquals(fix.Who, who)) return;
                changed = fix.Who?.CharacterId != who?.CharacterId;
                if (changed && fix.Who is not null)
                    fix = WithWatch(fix with { Online = false, Docked = null, PhaseAt = null, ZarzakhLock = null }, 0, fix.Radius);
                _now = fix with { Who = who };
            }
            if (changed) CharacterChanged?.Invoke();
        }
    }

    internal T ForCharacter<T>(long? characterId, Func<PilotFix, T> action)
    {
        lock (_character)
        {
            var fix = Now;
            if (characterId is not null && fix.Who?.CharacterId != characterId)
                throw new EngineCharacterMismatchException("The engine is following a different pilot. Follow this pilot first.");
            return action(fix);
        }
    }

    public void SetOnline(bool online) => Change(f => f.Online == online ? f : f with { Online = online, Docked = null, PhaseAt = null });

    /// <summary>The pilot is in this system now: the systems within <paramref name="radius"/> jumps are worked out again.</summary>
    public void MoveTo(long systemId, int radius, DateTime? at = null, long? fromLog = null)
        => MoveTo(systemId, () => radius, at, fromLog);

    internal void MoveTo(long systemId, Func<int> latestRadius, DateTime? at = null, long? fromLog = null, bool? docked = null)
    {
        lock (_write)
        {
            var old = _now;
            var radius = latestRadius();
            var gate = systemId == old.SystemId ? old.ZarzakhLock : null;
            if (systemId == Galaxy.Zarzakh && fromLog is { } entry && at is { } crossedAt
                && old.Sde?.Gates.GetValueOrDefault(systemId)?.Contains(entry) == true)
            {
                var until = crossedAt.AddHours(6);
                gate = until > _time.GetUtcNow().UtcDateTime ? new PilotFix.GateLock(entry, until) : null;
            }
            var position = docked ?? (old.SystemId == systemId ? old.Docked : null);
            var phaseAt = docked is not null ? _time.GetUtcNow().UtcDateTime : old.SystemId == systemId ? old.PhaseAt : null;
            if (old.SystemId != systemId || old.Radius != radius || old.ZarzakhLock != gate)
                _now = WithWatch(old with { ZarzakhLock = gate, Docked = position, PhaseAt = phaseAt }, systemId, radius);
            else if (old.Docked != position || old.PhaseAt != phaseAt)
                _now = old with { Docked = position, PhaseAt = phaseAt };
            // The log records the actual crossing even if the location poll already reached its destination.
            var from = fromLog ?? old.SystemId;
            if (systemId != 0 && from != systemId)
            {
                var crossing = at is not null && fromLog is not null
                    && old.Sde?.Gates.GetValueOrDefault(from)?.Contains(systemId) == true;
                var move = new Movement(from, systemId, at, old.Who?.CharacterId, crossing, _time.GetUtcNow().UtcDateTime);
                foreach (var movement in _movements)
                    movement.TryWrite(move);
            }
        }
    }

    /// <summary>The alert radius changed: the same system, a new set of near systems.</summary>
    internal void Resize(Func<int> latestRadius)
        => Change(f =>
        {
            var radius = latestRadius();
            return f.Radius == radius ? f : WithWatch(f, f.SystemId, radius);
        });

    private static PilotFix WithWatch(PilotFix fix, long systemId, int radius)
    {
        radius = Math.Clamp(radius, 0, 30);
        var near = fix.Sde is { } sde && systemId != 0
            ? Galaxy.Distances(sde, systemId, radius, false, fix.ZarzakhLock?.ExitSystem)
            : PilotFix.Unknown.Near;
        return fix with { SystemId = systemId, Radius = radius, Near = near };
    }

    private void Change(Func<PilotFix, PilotFix> change)
    {
        lock (_write)
            _now = change(_now);
    }
}
