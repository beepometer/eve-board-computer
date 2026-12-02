using EveBoardComputer.Computer;
using EveBoardComputer.Services.Abyss.Hud;

namespace EveBoardComputer.Services.Abyss;

internal readonly record struct AbyssHudState(AbyssHudPilot? Pilot, DateTime? Start, DateTime? RoomStart, DateTime? RecordingKey);

internal sealed record AbyssHudCapture(DateTimeOffset At, string Quality, AbyssHudFrameInfo? Info = null, HudBitmap? Bitmap = null);

internal interface IAbyssHudSource : IDisposable
{
    // A lost binding returns false once, even if a replacement window exists.
    bool Bind(string pilotName);
    AbyssHudCapture Capture(AbyssHudProfile? profile);
    void Reset();
}

internal sealed class AbyssHudSampler(ComputerOptions options, AbyssHistory history, Func<DateTime, AbyssHudState> snapshot,
    TimeProvider time, Func<IAbyssHudSource> createSource, Func<IHudOcr?> createOcr) : IBoardFeature
{
    public string Name => "abyss HUD";

    public async Task RunAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(AbyssHudJournal.CadenceMs), time);
        using var worker = new Worker(options.Folder, history, snapshot, time, createSource(), createOcr);
        // PeriodicTimer coalesces elapsed ticks into one pending tick. The worker owns the
        // only frame buffer and finishes reading it before taking another capture.
        while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false))
            await worker.StepAsync(stop).ConfigureAwait(false);
    }

    internal sealed class Worker(string folder, AbyssHistory history, Func<DateTime, AbyssHudState> snapshot,
        TimeProvider time, IAbyssHudSource source, Func<IHudOcr?> createOcr) : IDisposable
    {
        private sealed record Binding(AbyssHudPilot Pilot, AbyssHudRunKey Key);

        private sealed class Session(Binding binding, AbyssHudJournal journal, DateTimeOffset now, long timestamp,
            DateTime runStart, DateTime? roomStart)
        {
            internal readonly Binding Binding = binding;
            internal readonly AbyssHudJournal Journal = journal;
            internal readonly long Clock = timestamp;
            internal readonly double StartingElapsedMs = Math.Max(journal.Previous.LastOrDefault()?.ElapsedMs ?? 0,
                (now.UtcDateTime - binding.Key.Start).TotalMilliseconds);
            internal readonly List<AbyssReportSample> Pending = journal.Previous.Select(t => t.ReportSample()).OfType<AbyssReportSample>().ToList();
            internal DateTime RunStart = runStart;
            internal DateTime? RoomStart = roomStart;
            internal int TicksSinceFlush;
        }

        private readonly Dictionary<AbyssHudRunKey, DateTime?> _retained = AbyssHudJournal.Retained(folder)
            .ToDictionary(key => key, _ => (DateTime?)null);
        private readonly HudReader _pixelReader = new();
        private readonly Lazy<HudReader> _speedReader = new(() => new(createOcr()));
        private Session? _session;
        private Binding? _missingWindow;

        internal async Task StepAsync(CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            var now = time.GetUtcNow();
            var active = snapshot(now.UtcDateTime);
            var pilot = active.Pilot;
            var binding = pilot is not null && active.RecordingKey is { } key ? new Binding(pilot, new(pilot.Id, key)) : null;
            if (_session is { } previous && previous.Binding != binding)
            {
                var reason = previous.Binding.Pilot != pilot ? "pilot_or_setting_changed"
                    : now.UtcDateTime >= AbyssHistory.HudDeadline(previous.RunStart) ? "deadline" : "run_closed";
                Finish(reason);
            }
            if (_missingWindow != binding) _missingWindow = null;
            ReconcileClosed();
            stop.ThrowIfCancellationRequested();
            if (binding is null || active.Start is not { } runStart || time.GetUtcNow().UtcDateTime >= AbyssHistory.HudDeadline(runStart)) return;

            var window = source.Bind(binding.Pilot.Name);
            if (!window && _missingWindow == binding) return;
            if (_session is null)
            {
                var journal = AbyssHudJournal.Open(folder, binding.Key, now);
                _session = new(binding, journal, now, time.GetTimestamp(), runStart, active.RoomStart);
                _retained[binding.Key] = null;
                foreach (var expired in AbyssHudJournal.Retain(folder, binding.Key))
                    _retained.Remove(expired);
            }

            var session = _session;
            session.RunStart = runStart;
            var profile = window ? AbyssHudProfile.Load(folder, binding.Key.Pilot) : null;
            stop.ThrowIfCancellationRequested();
            var start = time.GetTimestamp();
            var capture = window ? source.Capture(profile) : new(now, "window_lost");
            var captured = time.GetTimestamp();
            HudSample? sample = null;
            if (capture.Bitmap is { } bitmap && capture.Info?.Region is { } region && profile is not null)
            {
                var fit = profile.CapacitorSpokes.HasValue ? history.HudCapacitorKey(binding.Key) : null;
                var reader = profile.SpeedOcr ? _speedReader.Value : _pixelReader;
                sample = await reader.ReadAsync(bitmap, capture.At, profile.ForRegion(region, fit), stop).ConfigureAwait(false);
            }
            stop.ThrowIfCancellationRequested();
            var parsed = time.GetTimestamp();

            // Revalidate after copying/reading. The recorder also clips writes against a
            // subsequently learned boundary, such as a killmail with an earlier time.
            var current = snapshot(time.GetUtcNow().UtcDateTime);
            if (current.Pilot != binding.Pilot || current.RecordingKey != binding.Key.Start || current.Start is not { } currentStart ||
                capture.At.UtcDateTime < currentStart || capture.At.UtcDateTime >= AbyssHistory.HudDeadline(currentStart))
                return;
            session.RunStart = currentStart;

            var quality = sample is null ? capture.Quality : sample.ShieldPct is null && sample.ArmorPct is null &&
                sample.HullPct is null && sample.CapacitorPct is null && sample.SpeedMps is null ? "reader_abstained" : "observed";
            var tick = new AbyssHudTick(session.Journal.Sequence + 1, capture.At, session.StartingElapsedMs +
                time.GetElapsedTime(session.Clock, captured).TotalMilliseconds, quality,
                time.GetElapsedTime(start, captured).TotalMilliseconds, time.GetElapsedTime(captured, parsed).TotalMilliseconds,
                profile?.Revision, profile?.Version, capture.Info, sample?.ShieldPct, sample?.ArmorPct, sample?.HullPct,
                sample?.CapacitorPct, sample?.SpeedMps);
            session.Journal.Append(tick);
            if (tick.ReportSample() is { } reportSample) session.Pending.Add(reportSample);
            if (++session.TicksSinceFlush >= 4 || session.RoomStart != current.RoomStart)
            {
                session.RoomStart = current.RoomStart;
                Flush(session);
            }

            if (capture.Quality == "window_lost")
            {
                _missingWindow = binding;
                Finish("window_lost");
            }
        }

        private void ReconcileClosed()
        {
            foreach (var (key, applied) in _retained.ToArray())
            {
                if (_session?.Binding.Key == key || history.HudClosedAt(key) is not { } end || end == applied) continue;
                var samples = AbyssHudJournal.Clip(folder, key, end).Select(tick => tick.ReportSample()).OfType<AbyssReportSample>().ToArray();
                if (samples.Length > 0) history.AppendReportSamples(key.Pilot, key.Start, samples);
                _retained[key] = end;
            }
        }

        private void Flush(Session session)
        {
            session.Journal.Flush();
            var key = session.Binding.Key;
            if (session.Pending.Count > 0)
            {
                history.AppendReportSamples(key.Pilot, key.Start, session.Pending);
                session.Pending.Clear();
            }
            session.TicksSinceFlush = 0;
        }

        private void Finish(string reason)
        {
            source.Reset();
            if (_session is not { } session) return;
            _session = null;
            using var journal = session.Journal;
            journal.End(time.GetUtcNow(), reason);
            Flush(session);
        }

        public void Dispose()
        {
            using (source)
            {
                Finish("shutdown");
                ReconcileClosed();
            }
        }
    }
}
