using System.Runtime.CompilerServices;

namespace EveBoardComputer.Computer;

public sealed partial class FightState
{
    private const int HullWarningSeconds = 30;
    private const int CapWarningSeconds = 45;

    internal sealed record CombatCue(string Kind, DateTime At, DateTime Expires, string? Source = null, int? Seconds = null)
    {
        internal string Title => Kind switch
        {
            "scram" => "Scrambled",
            "point" => "Pointed",
            "fire" => "Under fire",
            "hull" => $"Hull {Seconds} s",
            _ => $"Cap {Seconds} s"
        };
        internal string Speech => Kind switch
        {
            "hull" => $"Hull {Seconds} seconds.",
            "cap" => $"Cap {Seconds} seconds.",
            _ => Title + "."
        };
        internal int Stage => Kind switch { "hull" => 5, "cap" => 4, "scram" => 3, "point" => 2, _ => 1 };
    }

    private List<Call> EvaluateCalls(DateTime now, bool onLogLine = false)
    {
        if (!Active(now)) return [];
        List<Call> calls = [];
        var hull = TimeToHull(now);
        _verdict = Classify(now, hull, out var why);
        LastWhy = why;

        if (onLogLine && PlayerPressure(now) is { } pressure)
        {
            if (_announcedPressure is null || now >= _announcedPressure.Expires || pressure.Stage > _announcedPressure.Stage)
                Add(pressure, pressure.Kind == "fire" ? "fight.under_fire" : "fight.tackle",
                    pressure.Kind == "fire" ? "Player damage logged." : "Warp tackle attempt logged.");
            _announcedPressure = pressure;
        }
        if (!_hullCalled && HullCountdown(hull, now) is { } hullCue)
        {
            _hullCalled = true;
            Add(hullCue, "fight.hull_soon", "Estimated time to hull at current incoming damage.");
        }
        if (!_capCalled && CapCountdown(now) is { } capCue)
        {
            _capCalled = true;
            Add(capCue, "fight.capacitor", capCue.Seconds == 0 && _capFailureAt == capCue.At
                ? "Insufficient capacitor logged." : "Estimated time to empty from the fit and combat log.");
        }
        return calls;

        void Add(CombatCue cue, string rule, string evidence)
            => calls.Add(new Call(2, cue.Title, cue.Speech, evidence) { Rule = rule, Cue = cue });
    }

    private CombatCue? PlayerPressure(DateTime now)
    {
        var attempts = TacklesOn(now).Where(t => _attackers.GetValueOrDefault(t.Source)?.Player == true);
        var tackle = attempts.Where(t => t.Kind == "scram").MaxBy(t => t.LastSeen)
            ?? attempts.Where(t => t.Kind == "point").MaxBy(t => t.LastSeen);
        if (tackle is not null)
            return Pressure(tackle.Kind, tackle.Source, tackle.LastSeen, TackleHold);
        var from = now.AddSeconds(-DamageWindowSeconds);
        var hit = _in.Where(h => h.Amount > 0 && h.Time > from && h.Time <= now && _attackers[h.Who].Player)
            .OrderByDescending(h => h.Time).FirstOrDefault();
        return hit.Who is null ? null : Pressure("fire", hit.Who, hit.Time, TimeSpan.FromSeconds(DamageWindowSeconds));

        CombatCue Pressure(string kind, string who, DateTime at, TimeSpan hold)
            => new(kind, at, at + hold, _attackers[who].Ship is { } ship ? $"{who} · {ship}" : who);
    }

    private static CombatCue? HullCountdown(double? seconds, DateTime now)
        => seconds is >= 0 and < HullWarningSeconds ? Countdown("hull", seconds.Value, now) : null;

    private static CombatCue Countdown(string kind, double seconds, DateTime now)
        => new(kind, now, now.AddSeconds(Math.Clamp(seconds, 5, 20)), Seconds: (int)Math.Ceiling(seconds));

    private CombatCue? CapCountdown(DateTime now)
    {
        if (_capFailureAt is { } at && at <= now && now - at < TimeSpan.FromSeconds(DamageWindowSeconds))
            return new("cap", at, at.AddSeconds(DamageWindowSeconds), Seconds: 0);
        return Cap(now) is { Usage: > 0, SecondsLeft: { } seconds } ? Countdown("cap", seconds, now) : null;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    internal CombatCue[] ReadCombatCues(PilotFix fix, DateTime now)
    {
        if (fix.Who is null || !Active(now) || Recording.Site is not { } site
            || fix.Who.CharacterId != site.Who?.CharacterId || fix.SystemId != site.SystemId)
            return [];

        return new[] { PlayerPressure(now), HullCountdown(TimeToHull(now), now), CapCountdown(now) }
            .OfType<CombatCue>().ToArray();
    }
}
