namespace EveBoardComputer.Dogma;

/// <summary>
/// Capacitor simulation, event by event, with every active module cycling from undock:
/// EVE's recharge curve between activations, capacitor boosters with their real clip and
/// reload (a small booster holds one charge), held back while they would overflow a full
/// capacitor and used to top up when a module needs more than is left. Reports stability the
/// way Pyfa does (the average of the lowest level before and after activations), so numbers
/// can be cross-checked. Our own implementation of the game's rules.
/// </summary>
public static class CapSim
{
    /// <param name="Duration">Cycle time in seconds.</param>
    /// <param name="Need">Capacitor used per cycle; negative for an injector.</param>
    /// <param name="Clip">Charges per reload (injectors only; 0 = unlimited).</param>
    /// <param name="Reload">Reload time in seconds (injectors only).</param>
    public sealed record Module(double Duration, double Need, int Clip, double Reload)
    {
        public bool Injector => Need < 0;
    }

    public sealed record Result(bool Stable, double StablePct, double LastsSeconds);

    public static Result Run(double capacity, double rechargeSeconds, IReadOnlyList<Module> modules, double maxSeconds = 4 * 3600)
    {
        var active = modules.Where(m => m.Duration > 0 && m.Need != 0).ToList();
        if (capacity <= 0 || active.Count == 0 || active.All(m => m.Injector))
            return new Result(true, 100, 0);

        var tau = rechargeSeconds / 5.0;
        var queue = new PriorityQueue<(int Index, int Shot), double>();
        for (var i = 0; i < active.Count; i++) queue.Enqueue((i, 0), 0);
        var waiting = new List<(int Index, int Shot)>();
        var readyThisCycle = new List<(int Index, int Shot)>();
        double? batchTime = null;

        double cap = capacity, lowestAfter = capacity, lowestBefore = capacity, tLast = 0;

        void Schedule(int index, int shot, double now)
        {
            var m = active[index];
            var next = now + m.Duration;
            shot++;
            if (m.Injector && m.Clip > 0 && shot % m.Clip == 0)
            {
                next += m.Reload;
                shot = 0;
            }
            queue.Enqueue((index, shot), next);
        }

        void Inject((int Index, int Shot) injector, double now)
        {
            waiting.Remove(injector);
            cap = Math.Min(capacity, cap - active[injector.Index].Need);
            Schedule(injector.Index, injector.Shot, now);
        }

        while (queue.TryDequeue(out var item, out var now))
        {
            if (now >= maxSeconds)
                break;
            if (now > tLast)
            {
                // EVE's recharge curve
                cap = Math.Pow(1 + (Math.Sqrt(Math.Max(cap, 0) / capacity) - 1) * Math.Exp((tLast - now) / tau), 2) * capacity;
                lowestBefore = Math.Min(lowestBefore, cap);
                tLast = now;
            }
            if (batchTime != now)
            {
                batchTime = now;
                readyThisCycle.Clear();
                if (queue.TryPeek(out _, out var next) && next == now)
                    foreach (var (cycle, at) in queue.UnorderedItems)
                        if (at == now && active[cycle.Index].Injector)
                            readyThisCycle.Add(cycle);
            }
            var m = active[item.Index];
            if (m.Injector) readyThisCycle.Remove(item);

            if (m.Injector && cap - m.Need > capacity)
            {
                waiting.Add(item); // would overflow: hold it until the capacitor has room
                continue;
            }

            // Keep normal cycle and top-up timing. Before declaring depletion, also offer
            // any booster already ready at this timestamp that the queue has yet to process.
            while (!m.Injector && m.Need > cap && cap < capacity)
            {
                if (waiting.Count == 0)
                {
                    if (readyThisCycle.Count == 0) break;
                    foreach (var injector in readyThisCycle)
                        queue.Remove(injector, out _, out _);
                    waiting.AddRange(readyThisCycle);
                    readyThisCycle.Clear();
                }

                var needed = Math.Min(m.Need - cap, capacity - cap);
                var enough = waiting.Where(w => -active[w.Index].Need >= needed).ToList();
                var pick = enough.Count > 0
                    ? enough.MinBy(w => -active[w.Index].Need)
                    : waiting.MaxBy(w => -active[w.Index].Need);
                Inject(pick, now);
            }

            cap = Math.Min(capacity, cap - m.Need);
            if (cap < 0)
                return new Result(false, 0, now);
            lowestAfter = Math.Min(lowestAfter, cap);
            Schedule(item.Index, item.Shot, now);

            // Top up with waiting boosters that fit without overflowing
            while (waiting.Count > 0 && cap < capacity)
            {
                var room = capacity - cap;
                var fits = waiting.Where(w => -active[w.Index].Need <= room).ToList();
                if (fits.Count == 0) break;
                Inject(fits.MaxBy(w => -active[w.Index].Need), now);
            }
        }
        return new Result(true, Math.Round(Math.Min(100, (lowestAfter + lowestBefore) / (2 * capacity) * 100), 1), 0);
    }
}
