using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace EveBoardComputer.Computer;

public sealed partial class FightState
{
    private sealed record CapEvent(DateTime At, bool Hit = false, string? Weapon = null,
        double Transfer = 0, double? Available = null);
    public sealed record CapEstimate(double Pct, double? SecondsLeft, double Neutralized, double Usage);

    private readonly List<CapEvent> _capEvents = [];
    private CapFrame? _capFrame;
    private (DateTime At, CapEstimate Estimate)? _capEstimate;
    private DateTime? _capFailureAt;

    private sealed class CapFrame
    {
        private readonly record struct Magazine(FightCapacitorFit.Round? Round, int Count, double Ready);

        internal FightCapacitorFit Fit { get; }
        internal int Second;
        internal int NextEvent;
        internal double Charge;
        internal double Neutralized;
        private int _lastHit = -DamageWindowSeconds;
        private int[] _shots;
        private Magazine[] _boosters;
        private Dictionary<long, long> _cargo;

        internal CapFrame(FightCapacitorFit fit)
        {
            Fit = fit;
            Charge = fit.Capacity;
            _shots = Enumerable.Repeat(int.MinValue, fit.Weapons.Length).ToArray();
            _boosters = fit.Boosters.Select(b => new Magazine(b.Loaded, b.LoadedCount, 0)).ToArray();
            _cargo = new(fit.Cargo);
        }

        internal CapFrame Copy()
        {
            var copy = (CapFrame)MemberwiseClone();
            copy._shots = (int[])_shots.Clone();
            copy._boosters = (Magazine[])_boosters.Clone();
            copy._cargo = new(_cargo);
            return copy;
        }

        internal void Apply(CapEvent evidence)
        {
            if (evidence.Hit) _lastHit = Second;
            if (evidence.Weapon is { } name)
                for (var i = 0; i < _shots.Length; i++)
                    if (Fit.Weapons[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                        _shots[i] = Second;
            if (evidence.Transfer < 0) Neutralized -= evidence.Transfer;
            Charge = Math.Clamp(evidence.Available ?? Charge + evidence.Transfer, 0, Fit.Capacity);
            NextEvent++;
        }

        internal double Usage()
        {
            var use = Fit.PropulsionPerSecond + (Second - _lastHit < DamageWindowSeconds ? Fit.RepairPerSecond : 0);
            for (var i = 0; i < _shots.Length; i++)
            {
                var weapon = Fit.Weapons[i];
                if (_shots[i] > Second - Math.Max(DamageWindowSeconds, 2 * weapon.CycleSeconds))
                    use += weapon.Usage;
            }
            return use;
        }

        internal void AdvanceTo(int second)
        {
            while (Second < second) Step(Usage());
        }

        internal double Step(double usage)
        {
            var fraction = Math.Sqrt(Charge / Fit.Capacity);
            var recharged = 1 + (fraction - 1) * Math.Exp(-5 / Fit.RechargeSeconds);
            var balance = Math.Min(Fit.Capacity, recharged * recharged * Fit.Capacity - usage);
            for (var i = 0; i < _boosters.Length; i++)
            {
                var magazine = _boosters[i];
                if (magazine.Ready > Second) continue;
                var spec = Fit.Boosters[i];
                if (magazine.Count == 0)
                {
                    // Reserve a new load from the cargo shared by all fitted boosters.
                    var round = spec.Reloads.FirstOrDefault(r => _cargo.GetValueOrDefault(r.TypeId) > 0);
                    if (round is null) continue;
                    var load = (int)Math.Min(round.Clip, _cargo[round.TypeId]);
                    _cargo[round.TypeId] -= load;
                    _boosters[i] = new(round, load, Second + spec.ReloadSeconds);
                }
                else if (magazine.Round is { } loaded && (balance <= 0 || balance + loaded.Gj <= Fit.Capacity))
                {
                    balance = Math.Min(Fit.Capacity, balance + loaded.Gj);
                    _boosters[i] = new(loaded, magazine.Count - 1, Second + spec.CycleSeconds);
                }
            }
            Charge = Math.Max(0, balance);
            Second++;
            return balance;
        }
    }

    private void ResetCapacitor()
    {
        _capEvents.Clear();
        _capFrame = null;
        _capEstimate = null;
        _capFailureAt = null;
    }

    private void RecordCapEvent(CapEvent change)
    {
        var prior = _capEvents.FindLastIndex(e => e.At <= change.At);
        _capEvents.Insert(prior + 1, change);
        if (_capFrame is { } frame && prior + 1 < frame.NextEvent) _capFrame = null;
        _capEstimate = null;
    }

    private void RecordWeaponCycle(DateTime at, string weapon)
    {
        const string group = "group of ";
        if (weapon.StartsWith(group, StringComparison.OrdinalIgnoreCase)) weapon = weapon[group.Length..];
        if (weapon.Length != 0) RecordCapEvent(new(at, Weapon: weapon));
    }

    private bool RecordCapTransfer(DateTime at, string text)
    {
        var m = EnergyTransfer().Match(text);
        if (!m.Success) return false;
        var actor = m.Groups["actor"].Value;
        var direction = m.Groups["direction"].Value;
        var sign = m.Groups["sign"].Value;
        var neutralizer = m.Groups["effect"].Value.Equals("neutralized", StringComparison.OrdinalIgnoreCase);
        // Plain neut lines lost their direction when the combat log's tags were stripped.
        // An explicit "to" is outward. A legacy directionless line needs a known incoming source.
        if (neutralizer && (direction.Equals("to", StringComparison.OrdinalIgnoreCase)
            || direction.Length == 0 && sign.Length == 0 && !_attackers.ContainsKey(Who(actor).Name)))
            return true;
        var gj = double.Parse(m.Groups["amount"].Value, CultureInfo.InvariantCulture);
        if (gj <= 0) return true;
        var loss = sign == "-" || neutralizer;
        RecordCapEvent(new(at, Transfer: loss ? -gj : gj));
        if (loss) _tackle[("neut", Who(actor).Name)] = at;
        return true;
    }

    /// <summary>Estimate from a full start, fitted modules, logged activity and finite booster charges.</summary>
    [MethodImpl(MethodImplOptions.Synchronized)]
    public CapEstimate? Cap(DateTime now)
    {
        if (Ship?.Capacitor is not { Capacity: > 0, RechargeSeconds: > 0 } fit || Started is not { } start || now < start)
            return null;
        if (_capEstimate is { } cached && cached.At == now && ReferenceEquals(_capFrame?.Fit, fit))
            return cached.Estimate;

        int Seconds(DateTime at) => (int)Math.Max(0, (at - start).TotalSeconds);
        var elapsed = Seconds(now);
        var prior = _capFrame;
        var frame = prior is not null && ReferenceEquals(prior.Fit, fit) && frameIsCurrent(prior)
            ? prior : new CapFrame(fit);
        while (frame.NextEvent < _capEvents.Count && _capEvents[frame.NextEvent] is { } evidence && evidence.At <= now)
        {
            frame.AdvanceTo(Seconds(evidence.At));
            frame.Apply(evidence);
        }
        // Keep the frame at the last evidence so a live poll cannot advance past delayed log lines.
        if (prior is null || !ReferenceEquals(prior.Fit, fit) || frame.NextEvent >= prior.NextEvent) _capFrame = frame;
        var forecast = frame.Copy();
        forecast.AdvanceTo(elapsed);
        var usage = forecast.Usage();
        var pct = Math.Round(forecast.Charge / fit.Capacity * 100);
        var rate = usage;
        var recent = now.AddSeconds(-DamageWindowSeconds);
        for (var i = frame.NextEvent - 1; i >= 0 && _capEvents[i].At > recent; i--)
            rate -= _capEvents[i].Transfer / DamageWindowSeconds;

        double? left = null;
        if (usage > 0 && rate > 0)
        {
            if (forecast.Charge == 0) left = 0;
            else
                for (var seconds = 1; seconds <= CapWarningSeconds; seconds++)
                    if (forecast.Step(rate) <= 0) { left = seconds; break; }
        }
        var estimate = new CapEstimate(pct, left, frame.Neutralized, usage);
        _capEstimate = (now, estimate);
        return estimate;

        bool frameIsCurrent(CapFrame known) => known.NextEvent == 0 || _capEvents[known.NextEvent - 1].At <= now;
    }

    [GeneratedRegex(@"^\s*(?<sign>[+-]?)(?<amount>\d+(?:\.\d+)?)\s*GJ energy (?<effect>neutralized|drained)\s+(?:(?<direction>from|to)\s+)?(?<actor>.+?)(?:\s+-\s+.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex EnergyTransfer();

    [GeneratedRegex(@"\brequires\s+\d+(?:\.\d+)?\s+units of charge\b(?:\.\s+The capacitor has only\s+(?<available>\d+(?:\.\d+)?)\s+units\b)?", RegexOptions.IgnoreCase)]
    private static partial Regex CapFailure();
}
