using EveBoardComputer.Auth;
using EveBoardComputer.Models;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class TrustFeature
{
    private const string KillmailScope = "esi-killmails.read_killmails.v1";
    private readonly HashSet<(long Id, long? Character)> _seenKills = [];
    private readonly HashSet<(long Id, long Character)> _esiKills = [];
    private volatile string _lossSource = "Not checked yet";

    public string LossSource => _lossSource;

    private void OnKill(LiveKill kill)
    {
        if (kill.Esi is not { } esi) return;
        lock (_reviewLock)
        {
            var followed = _pilot.Now;
            var ids = esi.Attackers.Select(a => a.CharacterId).OfType<long>().ToHashSet();
            var jumps = _pilot.JumpsTo(followed, esi.SolarSystemId);
            var npc = ZkillAttacker.NpcOnly(esi.Attackers, kill.Zkb);
            var gate = followed.Sde is { } sde ? GateReport.GateId(sde, kill) : null;
            var (ship, pod) = Hull(followed, esi.Victim?.ShipTypeId);
            var attackers = AttackersText(followed, esi.Attackers.Count, esi.Attackers.Select(a => a.ShipTypeId));
            var members = _pilot.Pilots().Where(f => f.Who is { } who
                && (who.CharacterId == esi.Victim?.CharacterId || ids.Contains(who.CharacterId))).ToArray();
            if (jumps is <= 10 && !members.Any(f => f.Who?.CharacterId == followed.Who?.CharacterId))
                Record(null, jumps);
            foreach (var member in members)
                Record(member.Who!.CharacterId, member.Who.CharacterId == followed.Who?.CharacterId ? jumps : null);

            void Record(long? character, int? distance)
            {
                if (!_seenKills.Add((kill.KillmailId, character))) return;
                AddKill(new Evidence.Kill(esi.KillmailTime.ToUniversalTime(), esi.SolarSystemId, gate, npc,
                    character is not null && character == esi.Victim?.CharacterId, character is { } id && ids.Contains(id), pod,
                    ship, ids, distance, kill.KillmailId, attackers, character, esi.Victim?.CharacterId,
                    AbyssNpcs: ids.Count == 0 ? AbyssAttackers(followed.Sde, esi.SolarSystemId, esi.Attackers.Select(a => a.ShipTypeId)) : null,
                    DistancePilotId: distance is not null ? followed.Who?.CharacterId : null));
            }
        }
    }

    private void AddKill(Evidence.Kill kill)
    {
        var track = TrackFor(kill);
        FightEncounter? encounter = track?.Encounter;
        if (encounter is null && kill.CharacterId is { } id)
        {
            var fight = _gamelog.FightFor(id);
            lock (fight)
                if (CurrentEncounter(fight.Recording) is { } active && active.Contains(kill, fight.LastEvent, null))
                    encounter = active;
        }
        if (track is not null && kill is { PilotVictim: true, Pod: false }) track.Lost = true;
        Feed(kill with { Encounter = encounter });
    }

    private Track? TrackFor(Evidence.Kill kill)
    {
        if (kill.CharacterId is not { } id) return null;
        if (_tracks.GetValueOrDefault(id) is { } running && Matches(running)) return running;
        return _finishedFights.LastOrDefault(Matches);

        bool Matches(Track t)
        {
            if (t.Recording.AbyssEntry is not { } entry)
                return t.Encounter.Contains(kill, t.LastEvent, t.LeftAt);
            var exit = t.Recording.AbyssExit?.At;
            return (exit is null || Now <= exit + AbyssExit.LossWindow)
                && t.Encounter.Contains(kill, t.LastEvent, exit ?? entry.AddMinutes(20));
        }
    }

    internal static string[]? AbyssAttackers(Sde.SdeLite? sde, long system, IEnumerable<long?> types)
        => Services.Abyss.AbyssHistory.IsPocket(sde, system)
            ? types.OfType<long>().Where(id => Services.Abyss.AbyssHistory.IsNpc(sde, id))
                .Select(id => sde!.Types[id].Name).Distinct().ToArray() : null;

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
            var pilots = _settings.Current.Enabled ? _pilot.Pilots().Where(fix =>
                (fix.Online || fix.Who?.CharacterId == _pilot.Now.Who?.CharacterId) && CanReadEsi(fix.Who)).ToArray() : [];
            foreach (var pilot in pilots) await ReadKillmailsAsync(pilot.Who!, stop);
            await Task.Delay(pilots.Length > 0 ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(15), _time, stop);
        }
    }

    private async Task PollKillmailsAsync(DateTime now, CancellationToken stop)
    {
        List<Track> due;
        lock (_reviewLock)
        {
            due = _finishedFights.Where(t => CanReadEsi(t.Who) && t.NextCheck < t.Checks.Length && t.Checks[t.NextCheck] <= now).ToList();
            due.AddRange(_tracks.Values.Where(t => !t.InitialCheckDone && CanReadEsi(t.Who)));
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
        lock (_reviewLock) known = _esiKills.Where(k => k.Character == who.CharacterId).Select(k => k.Id).ToHashSet();

        PilotKillmailBatch batch;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            batch = await _killmails.RecentAsync(who, known, 10, cts.Token);
            stop.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Killmails not read");
            return null;
        }

        lock (_reviewLock)
        {
            var fix = _pilot.FixFor(who.CharacterId);
            foreach (var k in batch.Mails.OrderBy(k => k.KillmailTime))
            {
                var key = (k.KillmailId, who.CharacterId);
                if (_esiKills.Contains(key)) continue;
                try
                {
                    _abyss?.ObserveKill(k, fix.Sde, who.CharacterId);
                    _esiKills.Add(key);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { _logger.LogWarning(ex, "Abyss kill evidence could not be saved"); }
                var attackers = k.Attackers ?? [];
                var ids = attackers.Select(a => a.CharacterId).OfType<long>().ToHashSet();
                var (ship, pod) = Hull(fix, k.Victim?.ShipTypeId);
                var followed = _pilot.Now;
                var jumps = who.CharacterId == followed.Who?.CharacterId ? _pilot.JumpsTo(followed, k.SolarSystemId) : null;
                var kill = new Evidence.Kill(k.KillmailTime.ToUniversalTime(), k.SolarSystemId, null, ids.Count == 0,
                    k.Victim?.CharacterId == who.CharacterId, ids.Contains(who.CharacterId), pod, ship, ids, jumps, k.KillmailId,
                    k.Attackers is null ? null : AttackersText(fix, attackers.Count, attackers.Select(a => a.ShipTypeId)),
                    who.CharacterId, k.Victim?.CharacterId,
                    AbyssNpcs: ids.Count == 0 ? AbyssAttackers(fix.Sde, k.SolarSystemId, attackers.Select(a => a.ShipTypeId)) : null,
                    DistancePilotId: jumps is not null ? who.CharacterId : null);
                if (_seenKills.Add((k.KillmailId, who.CharacterId))) AddKill(kill);
                else if (kill.AbyssNpcs is { Count: > 0 }) OnEvidence(kill);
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
                var through = _killfeed.CoveredThrough(track.SystemId, track.Start);
                covered = through >= track.Checks[^1];
                if (!covered && through >= now - KillfeedFeature.Freshness && now < track.Checks[^1] + KillfeedFeature.Freshness) continue;
                _lossSource = covered ? "Killmails" : "Loss unconfirmed";
            }
            covered &= track.SystemId != 0;
            track.Finalized = true;
            Feed(new Evidence.FightChecked(now, track.Encounter, covered));
            if (covered && !track.Lost && track.Reaction is { } reaction) Learn(reaction);
        }
        _finishedFights.RemoveAll(t => t.Finalized && now - t.LastEvent > TimeSpan.FromMinutes(20));
    }
}
