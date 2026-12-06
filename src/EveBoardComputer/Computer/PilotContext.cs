using System.Threading.Channels;
using EveBoardComputer.Auth;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Computer;

/// <summary>
/// Where a pilot is, as one immutable value: who, which system, online, the systems
/// within the alert radius (jumps), and the static data it was worked out with. Replaced whole on
/// every change, so a reader that holds one sees fields that agree with each other.
/// </summary>
public sealed record PilotFix(StoredCharacter? Who, long SystemId, bool Online, IReadOnlyDictionary<long, int> Near, SdeLite? Sde)
{
    public static readonly PilotFix Unknown = new(null, 0, false, new Dictionary<long, int>(), null);
    public int Radius { get; init; } = ComputerConfig.DefaultRadius;
    internal bool? Docked { get; init; }
    internal DateTime? PhaseAt { get; init; }
    internal long? DockedLocationId { get; init; }
    internal DateTime? OnlineUntil { get; init; }
    internal DateTime? PositionAt { get; init; }
    internal bool PositionFromLog { get; init; }
    internal long PositionRevision { get; init; }

    internal bool HasOnlineEvidence(DateTime now) => OnlineUntil > now;
    internal bool HasPositionEvidence(DateTime now, int maxAgeSeconds = 30) => SystemId > 0 && PositionAt is { } at
        && at <= now && now - at <= TimeSpan.FromSeconds(maxAgeSeconds);

    internal bool HasCurrentPosition(DateTime now) => Online && HasOnlineEvidence(now) && HasPositionEvidence(now, maxAgeSeconds: 45);

    // The location poll runs every 10 seconds and defers to a log jump for 30 seconds.
    internal bool HasTravelPosition(DateTime now) => HasPositionEvidence(now)
        || PositionFromLog && Docked == false && HasCurrentPosition(now);

    internal bool ConfirmedDocked(DateTime now) => Online && HasOnlineEvidence(now) && HasPositionEvidence(now) && Docked == true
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
    private readonly Dictionary<long, PilotFix> _fixes = [];
    private PilotFix _local = PilotFix.Unknown;
    private long? _followed;

    private PilotFix GetLocked(long? characterId) => characterId is { } id
        ? _fixes.GetValueOrDefault(id) ?? _local : _local;
    private readonly List<ChannelWriter<Movement>> _movements = [];

    internal sealed record Movement(long From, long To, DateTime? At, long? CharacterId, bool GateCrossing, DateTime Observed, Guid? Grant = null);

    internal (long System, ChannelReader<Movement> Reader) ObserveMoves()
    {
        lock (_write)
        {
            var channel = Channel.CreateUnbounded<Movement>(new UnboundedChannelOptions { SingleReader = true });
            _movements.Add(channel.Writer);
            return (GetLocked(_followed).SystemId, channel.Reader);
        }
    }
    // Distances up to 12 jumps from one system, worked out on first use after a jump (replaced whole, never changed)
    private volatile Wide? _wide;

    private sealed record Wide(long System, SdeLite Sde, long? ZarzakhExit, Dictionary<long, int> Jumps);

    public PilotFix Now => FixFor(null);
    internal PilotFix LocalFix { get { lock (_write) return ReadLocked(null); } }

    internal PilotFix FixFor(long? characterId)
    {
        lock (_write) return ReadLocked(characterId ?? _followed);
    }

    internal PilotFix[] Pilots()
    {
        lock (_write) return _fixes.Keys.Select(id => ReadLocked(id)).ToArray();
    }

    private PilotFix ReadLocked(long? id)
    {
        var fix = GetLocked(id);
        if (fix.ZarzakhLock is not { } gate || gate.Until > _time.GetUtcNow().UtcDateTime) return fix;
        fix = WithWatch(fix with { ZarzakhLock = null }, fix.SystemId, fix.Radius);
        PutLocked(id, fix);
        return fix;
    }

    private void PutLocked(long? id, PilotFix fix)
    {
        if (id is null) _local = fix;
        else if (_fixes.ContainsKey(id.Value)) _fixes[id.Value] = fix;
    }

    public int? JumpsTo(long systemId) => JumpsTo(Now, systemId);

    internal int? JumpsTo(PilotFix fix, long systemId)
    {
        if (fix.Sde is not { } sde || fix.SystemId == 0) return null;
        var wide = _wide;
        var exit = fix.ZarzakhLock?.ExitSystem;
        if (wide is null || wide.System != fix.SystemId || wide.ZarzakhExit != exit || !ReferenceEquals(wide.Sde, sde))
            _wide = wide = new Wide(fix.SystemId, sde, exit, Galaxy.Distances(sde, fix.SystemId, WideJumps, false, exit));
        return wide.Jumps.TryGetValue(systemId, out var j) ? j : null;
    }

    public void SetSde(SdeLite sde) => ChangeAll(f => WithWatch(f with { Sde = sde }, f.SystemId, f.Radius));

    public void SetWho(StoredCharacter? who) => SetRoster(who is null ? [] : [who], who);

    internal void SetRoster(IReadOnlyList<StoredCharacter> roster, StoredCharacter? followed)
    {
        lock (_character)
        {
            lock (_write)
            {
                var followId = followed?.CharacterId;
                var ids = roster.Select(who => who.CharacterId).ToHashSet();
                var carryLocal = _fixes.Count == 0 && _local.SystemId != 0;
                foreach (var id in _fixes.Keys.Where(id => !ids.Contains(id)).ToArray()) _fixes.Remove(id);
                foreach (var who in roster)
                {
                    var id = who.CharacterId;
                    var previous = _fixes.GetValueOrDefault(id);
                    if (ReferenceEquals(previous?.Who, who)) continue;
                    var fix = previous?.Who?.GrantId == who.GrantId ? previous!
                        : carryLocal && id == followId ? _local
                        : PilotFix.Unknown with { Sde = _local.Sde, Radius = _local.Radius };
                    _fixes[id] = fix with { Who = who };
                }
                if (carryLocal && followId is not null)
                    _local = PilotFix.Unknown with { Sde = _local.Sde, Radius = _local.Radius };
                _followed = followId;
            }
        }
    }

    internal T ForPilot<T>(long? characterId, Func<PilotFix, T> action)
    {
        var fix = FixFor(characterId);
        if (characterId is not null && fix.Who?.CharacterId != characterId)
            throw new EngineCharacterMismatchException("The pilot is not linked.");
        return action(fix);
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

    public void SetOnline(bool online, long? characterId = null)
        => SetOnline(online, _time.GetUtcNow().UtcDateTime.AddSeconds(75), characterId, null);

    internal void SetOnline(bool online, DateTime? until, long? characterId, Guid? grant)
        => Change(characterId, grant, f => f.Online == online ? f with { OnlineUntil = until }
            : f with { Online = online, OnlineUntil = until, Docked = null, PhaseAt = null,
                DockedLocationId = null, PositionAt = null, PositionRevision = f.PositionRevision + 1 });

    /// <summary>The pilot is in this system now: the systems within <paramref name="radius"/> jumps are worked out again.</summary>
    public void MoveTo(long systemId, int radius, DateTime? at = null, long? fromLog = null)
        => MoveTo(systemId, () => radius, at, fromLog);

    internal void MoveTo(long systemId, Func<int> latestRadius, DateTime? at = null, long? fromLog = null,
        bool? docked = null, long? characterId = null, long? dockedLocation = null, Guid? grant = null,
        DateTime? positionAt = null, bool fromGameLog = false)
    {
        lock (_write)
        {
            var id = characterId ?? _followed;
            if (id is { } target && !_fixes.ContainsKey(target)) return;
            var old = GetLocked(id);
            if (grant is not null && old.Who?.GrantId != grant) return;
            var radius = latestRadius();
            var gate = systemId == old.SystemId ? old.ZarzakhLock : null;
            if (systemId == Galaxy.Zarzakh && fromLog is { } entry && at is { } crossedAt
                && old.Sde?.Gates.GetValueOrDefault(systemId)?.Contains(entry) == true)
            {
                var until = crossedAt.AddHours(6);
                gate = until > _time.GetUtcNow().UtcDateTime ? new PilotFix.GateLock(entry, until) : null;
            }
            var now = _time.GetUtcNow().UtcDateTime;
            var position = docked ?? (old.SystemId == systemId ? old.Docked : null);
            var observedAt = positionAt ?? at ?? now;
            var phaseAt = docked is not null ? observedAt : old.SystemId == systemId ? old.PhaseAt : null;
            var location = docked == true ? dockedLocation : position == true ? old.DockedLocationId : null;
            var from = fromLog ?? old.SystemId;
            var moved = old.SystemId != systemId || from != systemId || old.Docked != position || old.DockedLocationId != location;
            var updated = old with { ZarzakhLock = gate, Docked = position, PhaseAt = phaseAt,
                DockedLocationId = location, PositionAt = observedAt, PositionFromLog = fromGameLog,
                PositionRevision = old.PositionRevision + (moved ? 1 : 0) };
            if (old.SystemId != systemId || old.Radius != radius || old.ZarzakhLock != gate)
                updated = WithWatch(updated, systemId, radius);
            PutLocked(id, updated);
            // The log records the actual crossing even if the location poll already reached its destination.
            if (systemId != 0 && from != systemId)
            {
                var crossing = at is not null && fromLog is not null
                    && old.Sde?.Gates.GetValueOrDefault(from)?.Contains(systemId) == true;
                var move = new Movement(from, systemId, at, old.Who?.CharacterId, crossing, now, old.Who?.GrantId);
                foreach (var movement in _movements)
                    movement.TryWrite(move);
            }
        }
    }

    /// <summary>The alert radius changed: the same system, a new set of near systems.</summary>
    internal void Resize(Func<int> latestRadius)
        => ChangeAll(f =>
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

    private void Change(long? characterId, Guid? grant, Func<PilotFix, PilotFix> change)
    {
        lock (_write)
        {
            var id = characterId ?? _followed;
            var fix = GetLocked(id);
            if (grant is null || fix.Who?.GrantId == grant) PutLocked(id, change(fix));
        }
    }

    private void ChangeAll(Func<PilotFix, PilotFix> change)
    {
        lock (_write)
        {
            _local = change(_local);
            foreach (var id in _fixes.Keys.ToArray()) _fixes[id] = change(_fixes[id]);
        }
    }
}
