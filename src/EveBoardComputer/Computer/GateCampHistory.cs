using EveBoardComputer.Services;

namespace EveBoardComputer.Computer;

/// <summary>Local evidence kept with the killfeed checkpoint. All access is under the threat field lock.</summary>
internal sealed class GateCampHistory
{
    internal sealed record Group(long Gate, DateTime At, long[] Pilots);
    internal sealed record Hour(long Gate, DateTime At, int Pilots);
    internal sealed record Snapshot(List<Group> Groups, List<Hour> Hours);
    internal const int GroupLimit = 512, HoursPerDay = 1024;
    private static readonly TimeSpan GroupLifetime = TimeSpan.FromDays(7);
    private const int Weeks = 4;
    private readonly List<Group> _groups = [];
    // Separate daily budgets keep heavy traffic today from evicting all previous weeks.
    private readonly Dictionary<DateTime, Dictionary<(long Gate, DateTime Hour), int>> _days = [];
    private DateTime _pruned;

    internal bool Known(long gate, HashSet<long> pilots, DateTime at) => _groups.Any(g => g.Gate == gate
        && g.At < at && at - g.At <= GroupLifetime && Matches(g.Pilots, pilots));

    private static bool Matches(long[] members, HashSet<long> pilots)
    {
        var shared = members.Count(pilots.Contains);
        return shared > 0 && 2 * shared >= members.Length + pilots.Count - shared;
    }

    internal void Remember(long gate, DateTime at, HashSet<long> pilots)
    {
        // A bounded signature also keeps large fleets out of the camper ledger.
        if (pilots.Count is 0 or > 32) return;
        var previous = _groups.FindIndex(g => g.Gate == gate && Matches(g.Pilots, pilots));
        if (previous >= 0 && _groups[previous].At >= at) return;
        var group = new Group(gate, at, pilots.Order().ToArray());
        if (previous >= 0) _groups[previous] = group;
        else
        {
            if (_groups.Count == GroupLimit) _groups.Remove(_groups.MinBy(g => g.At)!);
            _groups.Add(group);
        }
    }

    private static DateTime HourStart(DateTime at) => at.Date.AddHours(at.Hour);

    internal void Count(long gate, DateTime at)
    {
        var key = (gate, HourStart(at));
        if (!_days.TryGetValue(at.Date, out var day)) _days[at.Date] = day = [];
        if (day.TryGetValue(key, out var count)) day[key] = count + 1;
        else
        {
            if (day.Count == HoursPerDay) day.Remove(day.MinBy(k => (k.Value, k.Key.Hour)).Key);
            day.Add(key, 1);
        }
    }

    internal double? Prior(long gate, DateTime now)
    {
        var hour = HourStart(now);
        int samples = 0, total = 0;
        for (var week = 1; week <= Weeks; week++)
        {
            var previous = hour.AddDays(-7 * week);
            if (_days.TryGetValue(previous.Date, out var day) && day.TryGetValue((gate, previous), out var count))
            {
                samples++;
                total += count;
            }
        }
        // We observe losses, not uptime. Use a lower bound over the whole window and
        // require two independently observed weeks before replacing the system prior.
        return samples >= 2 ? HazardProfile.ShiftForRate(total / (double)Weeks) : null;
    }

    internal void Prune(DateTime now)
    {
        var hour = HourStart(now);
        if (hour <= _pruned) return;
        _pruned = hour;
        _groups.RemoveAll(g => now - g.At > GroupLifetime);
        foreach (var day in _days.Keys.Where(d => d < hour.Date.AddDays(-7 * Weeks)).ToList()) _days.Remove(day);
    }

    internal Snapshot Save(DateTime now)
    {
        Prune(now);
        return new([.. _groups], _days.Values.SelectMany(day => day.Select(k => new Hour(k.Key.Gate, k.Key.Hour, k.Value))).ToList());
    }

    internal void Restore(Snapshot saved, DateTime now)
    {
        foreach (var g in saved.Groups.TakeLast(GroupLimit))
            if (g is { Gate: > 0, Pilots.Length: > 0 and <= 32 } && g.At <= now && now - g.At <= GroupLifetime)
                Remember(g.Gate, g.At, g.Pilots.ToHashSet());
        foreach (var h in saved.Hours)
        {
            if (h is not { Gate: > 0, Pilots: > 0 } || h.At > now || h.At < HourStart(now).AddDays(-7 * Weeks)) continue;
            if (!_days.TryGetValue(h.At.Date, out var day)) _days[h.At.Date] = day = [];
            if (day.Count < HoursPerDay) day[(h.Gate, h.At)] = h.Pilots;
        }
    }
}
