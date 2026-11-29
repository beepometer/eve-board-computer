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
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private int _radius;
    private volatile PilotFix _now = PilotFix.Unknown;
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
                    _now = fix = WithNearby(fix with { ZarzakhLock = null });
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

    public void SetSde(SdeLite sde) => Change(f => WithNearby(f with { Sde = sde }));

    public void SetWho(StoredCharacter? who) => Change(f =>
    {
        if (ReferenceEquals(f.Who, who)) return f;
        if (f.Who is not null && f.Who.CharacterId != who?.CharacterId)
            return WithNearby(f with { Who = who, ZarzakhLock = null });
        return f with { Who = who };
    });

    public void SetOnline(bool online) => Change(f => f.Online == online ? f : f with { Online = online });

    /// <summary>The pilot is in this system now: the systems within <paramref name="radius"/> jumps are worked out again.</summary>
    public void MoveTo(long systemId, int radius, (long From, DateTime At)? loggedJump = null)
        => Change(f =>
        {
            _radius = Math.Clamp(radius, 0, 30);
            var gate = systemId == f.SystemId ? f.ZarzakhLock : null;
            if (systemId == Galaxy.Zarzakh && loggedJump is { } jump
                && f.Sde?.Gates.GetValueOrDefault(systemId)?.Contains(jump.From) == true)
            {
                var until = jump.At.AddHours(6);
                gate = until > _time.GetUtcNow().UtcDateTime ? new PilotFix.GateLock(jump.From, until) : null;
            }
            return WithNearby(f with { SystemId = systemId, ZarzakhLock = gate });
        });

    /// <summary>The alert radius changed: the same system, a new set of near systems.</summary>
    public void Resize(int radius) => Change(f =>
    {
        _radius = Math.Clamp(radius, 0, 30);
        return WithNearby(f);
    });

    private PilotFix WithNearby(PilotFix fix) => fix.Sde is { } sde && fix.SystemId != 0
        ? fix with { Near = Galaxy.Distances(sde, fix.SystemId, _radius, false, fix.ZarzakhLock?.ExitSystem) }
        : fix;

    private void Change(Func<PilotFix, PilotFix> change)
    {
        lock (_write)
            _now = change(_now);
    }
}
