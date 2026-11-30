using EveBoardComputer.Auth;
using EveBoardComputer.Models;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class TrustFeature
{
    private const string KillmailScope = "esi-killmails.read_killmails.v1";
    private readonly HashSet<(long Id, long? Character)> _seenKills = [];
    private volatile string _lossSource = "Not checked yet";

    public string LossSource => _lossSource;

    private void OnKill(LiveKill kill)
    {
        if (kill.Esi is not { } esi) return;
        lock (_reviewLock)
        {
            var fix = _pilot.Now;
            var me = fix.Who?.CharacterId;
            var ids = esi.Attackers.Select(a => a.CharacterId).OfType<long>().ToHashSet();
            var victim = me is not null && esi.Victim?.CharacterId == me;
            var attacker = me is { } id && ids.Contains(id);
            var jumps = _pilot.JumpsTo(esi.SolarSystemId);
            if (jumps is null or > 10 && !victim && !attacker) return;
            var character = victim || attacker ? me : null;
            if (!_seenKills.Add((kill.KillmailId, character))) return;
            var gate = kill.Zkb?.LocationId is >= 50_000_000 and < 60_000_000 ? kill.Zkb.LocationId : null;
            var (ship, pod) = Hull(fix, esi.Victim?.ShipTypeId);
            AddKill(new Evidence.Kill(esi.KillmailTime.ToUniversalTime(), esi.SolarSystemId, gate, kill.Zkb?.Npc == true, victim, attacker, pod,
                ship, ids, jumps, kill.KillmailId, AttackersText(fix, esi.Attackers.Count, esi.Attackers.Select(a => a.ShipTypeId)),
                character, esi.Victim?.CharacterId));
        }
    }

    private void AddKill(Evidence.Kill kill)
    {
        var track = TrackFor(kill);
        FightEncounter? encounter = track?.Encounter;
        if (encounter is null && kill.CharacterId is { } id)
        {
            var fix = _pilot.Now;
            var fight = _gamelog.Fight;
            lock (fight)
            {
                if (fix.Who?.CharacterId == id && fight.Started is { } start && fight.LastEvent > _trackEnded)
                {
                    var active = new FightEncounter(id, fix.SystemId, SegmentStart(fight.Recording, start, fight.LastEvent));
                    if (active.Contains(kill, fight.LastEvent, null)) encounter = active;
                }
            }
        }
        if (track is not null && kill is { PilotVictim: true, Pod: false }) track.Lost = true;
        Feed(kill with { Encounter = encounter });
    }

    private Track? TrackFor(Evidence.Kill kill)
    {
        if (kill.CharacterId is null) return null;
        if (_track is { } running && running.Encounter.Contains(kill, running.LastEvent, running.LeftAt)) return running;
        return _finishedFights.LastOrDefault(t => t.Encounter.Contains(kill, t.LastEvent, t.LeftAt));
    }

    private static string AttackersText(PilotFix fix, int count, IEnumerable<long?> ships)
    {
        var names = ships.OfType<long>().Select(t => fix.Sde?.Types.GetValueOrDefault(t)?.Name).OfType<string>()
            .GroupBy(n => n).OrderByDescending(g => g.Count()).Select(g => g.Key).Take(3).ToList();
        return $"{count} attacker{(count == 1 ? "" : "s")}{(names.Count > 0 ? $" ({string.Join(", ", names)})" : "")}";
    }

    private static (string? Name, bool Pod) Hull(PilotFix fix, long? typeId)
        => typeId is { } t && fix.Sde?.Types.GetValueOrDefault(t) is { } type
            ? (type.Name, type.GroupId == ThreatField.CapsuleGroup) : (null, false);

    private static bool CanReadEsi(StoredCharacter? who) => who?.Scopes.Contains(KillmailScope) == true;

    private async Task CheckRecentKillmailsAsync(CancellationToken stop)
    {
        // A loss can have a killmail even if the game log missed the fight entirely.
        while (!stop.IsCancellationRequested)
        {
            var who = _pilot.Now.Who;
            if (who is not null && CanReadEsi(who) && _settings.Current.Enabled)
            {
                await ReadKillmailsAsync(who, stop);
                await Task.Delay(TimeSpan.FromMinutes(5), _time, stop);
            }
            else await Task.Delay(TimeSpan.FromSeconds(15), _time, stop);
        }
    }

    private async Task PollKillmailsAsync(DateTime now, CancellationToken stop)
    {
        List<Track> due;
        lock (_reviewLock)
        {
            due = _finishedFights.Where(t => CanReadEsi(t.Who) && t.NextCheck < t.Checks.Length && t.Checks[t.NextCheck] <= now).ToList();
            if (_track is { InitialCheckDone: false } active && CanReadEsi(active.Who)) due.Add(active);
        }
        foreach (var group in due.GroupBy(t => t.Who!.CharacterId))
        {
            var who = group.First().Who!;
            var batch = await ReadKillmailsAsync(who, stop);
            lock (_reviewLock)
            {
                foreach (var track in group)
                {
                    track.InitialCheckDone = true;
                    while (track.NextCheck < track.Checks.Length && track.Checks[track.NextCheck] <= now) track.NextCheck++;
                    if (batch is null || !batch.DetailsComplete || (batch.HasMore && !batch.Mails.Any(k => k.KillmailTime <= track.Start)))
                        track.CheckFailed = true;
                }
                _lossSource = batch is { DetailsComplete: true } ? "Your ESI killmails" : "ESI killmail check incomplete";
            }
        }
    }

    private async Task<PilotKillmailBatch?> ReadKillmailsAsync(StoredCharacter who, CancellationToken stop)
    {
        HashSet<long> known;
        lock (_reviewLock) known = _seenKills.Where(k => k.Character == who.CharacterId).Select(k => k.Id).ToHashSet();

        PilotKillmailBatch batch;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            batch = await _killmails.RecentAsync(who, known, 10, cts.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Killmails not read");
            return null;
        }

        lock (_reviewLock)
        {
            var fix = _pilot.Now;
            foreach (var k in batch.Mails.OrderBy(k => k.KillmailTime))
            {
                if (!_seenKills.Add((k.KillmailId, who.CharacterId))) continue;
                var attackers = k.Attackers ?? [];
                var ids = attackers.Select(a => a.CharacterId).OfType<long>().ToHashSet();
                var (ship, pod) = Hull(fix, k.Victim?.ShipTypeId);
                AddKill(new Evidence.Kill(k.KillmailTime.ToUniversalTime(), k.SolarSystemId, null, ids.Count == 0,
                    k.Victim?.CharacterId == who.CharacterId, ids.Contains(who.CharacterId), pod, ship, ids,
                    _pilot.JumpsTo(k.SolarSystemId), k.KillmailId,
                    k.Attackers is null ? null : AttackersText(fix, attackers.Count, attackers.Select(a => a.ShipTypeId)),
                    who.CharacterId, k.Victim?.CharacterId));
            }
        }
        return batch;
    }

    private void CompleteFightChecks(DateTime now)
    {
        foreach (var track in _finishedFights.Where(t => !t.Finalized && t.Checks[^1] <= now))
        {
            bool covered;
            if (CanReadEsi(track.Who))
            {
                if (track.NextCheck < track.Checks.Length) continue;
                covered = !track.CheckFailed;
            }
            else
            {
                var feed = _killfeed.Coverage;
                var config = _settings.Current;
                var reliable = !track.FeedInterrupted && track.Encounter.CharacterId is { } id && _pilot.Now.Who?.CharacterId == id
                    && config.Enabled && config.Killfeed && feed is { } active && active.From <= track.Start;
                covered = reliable && feed!.Through >= track.Checks[^1];
                if (reliable && !covered && now < track.Checks[^1].AddSeconds(45)) continue;
                _lossSource = covered ? "Killfeed" : "Loss coverage incomplete";
            }
            covered &= track.SystemId != 0;
            track.Finalized = true;
            Feed(new Evidence.FightChecked(now, track.Encounter, covered));
            if (covered && !track.Lost && track.Reaction is { } reaction) Learn(reaction);
        }
        _finishedFights.RemoveAll(t => t.Finalized && now - t.LastEvent > TimeSpan.FromMinutes(20));
    }
}
