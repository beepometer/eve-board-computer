using System.Text.Json;
using EveBoardComputer.Models;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class KillfeedFeature
{
    private sealed class Source
    {
        public long Cursor { get; set; }
        public DateTime? From { get; set; }
        public DateTime? Through { get; set; }
        public string State { get; set; } = "Waiting";
        public TimeSpan Backoff { get; set; }
    }

    private readonly Source _r2z2 = new();
    private readonly Source _eveKillSource = new();
    private int _misses;
    private bool _missingR2z2Entry;

    private bool Listening => _settings.Current is { Enabled: true, Killfeed: true } && _pilot.Now.Near.Count > 0;

    public async Task RunAsync(CancellationToken stop)
    {
        using var run = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var loops = new[] { FollowAsync(StepAsync, run.Token), FollowAsync(StepEveKillAsync, run.Token),
            FollowAsync(StepBackfillAsync, run.Token) };
        try
        {
            await Task.WhenAny(loops);
            await run.CancelAsync();
            await Task.WhenAll(loops);
        }
        finally { SaveCheckpoint(force: true); }
    }

    private async Task FollowAsync(Func<CancellationToken, Task<TimeSpan>> step, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            var wait = await step(stop);
            if (wait > TimeSpan.Zero) await Task.Delay(wait, _time, stop);
        }
    }

    private bool StartStep(Source source)
    {
        var listening = Listening;
        if (listening) RestoreCheckpoint();
        lock (_coverageGate)
        {
            if (!listening || !(source.Through >= Now - Freshness))
                source.State = "Catching up";
        }
        return listening;
    }

    // R2Z2 publishes one numbered file per kill. The cursor points to the next expected file.
    internal async Task<TimeSpan> StepAsync(CancellationToken stop)
    {
        if (!StartStep(_r2z2)) return TimeSpan.FromSeconds(10);
        try
        {
            long? head = null;
            if (_r2z2.Cursor == 0)
            {
                head = await _feed.LiveSequenceAsync(stop);
                ResetSource(_r2z2, head.Value + 1, Now);
            }

            LiveKill? kill;
            try { kill = await _feed.LiveKillAsync(_r2z2.Cursor, stop); }
            catch (JsonException ex)
            {
                SkipR2z2(ex.Message, _r2z2.Cursor + 1);
                return TimeSpan.Zero;
            }

            if (kill is null)
                return await CheckR2z2FrontierAsync(head, stop);

            if (!Valid(kill))
            {
                SkipR2z2("Missing killmail details", _r2z2.Cursor + 1);
                return TimeSpan.Zero;
            }

            ProcessKill(kill, notify: Listening);
            _misses = 0;
            _missingR2z2Entry = false;
            lock (_coverageGate)
            {
                _r2z2.Cursor++;
                _r2z2.Backoff = TimeSpan.Zero;
                SaveCheckpoint();
            }
            return TimeSpan.Zero;
        }
        catch (Exception ex) when (!stop.IsCancellationRequested && IsUpstreamFailure(ex))
        {
            return Retry(_r2z2, "R2Z2", ex);
        }
    }

    private void SkipR2z2(string reason, long next)
    {
        _logger.LogWarning("Killfeed: R2Z2 sequence {Sequence} ({Reason}); resuming at {Next}", _r2z2.Cursor, reason, next);
        ResetSource(_r2z2, next, Now);
        _missingR2z2Entry = false;
        _misses = 0;
    }

    private async Task<TimeSpan> CheckR2z2FrontierAsync(long? head, CancellationToken stop)
    {
        var observed = Now;
        var online = _pilot.Now.Online;
        var wait = TimeSpan.FromSeconds(online ? 6 : 30);
        var recheck = ++_misses >= (online ? 30 : 6);
        var wasMissing = _missingR2z2Entry;
        if (recheck || !wasMissing && _r2z2.State != "Live")
        {
            head ??= await _feed.LiveSequenceAsync(stop);
            _missingR2z2Entry = head.Value >= _r2z2.Cursor;
            if (recheck && wasMissing && _missingR2z2Entry)
            {
                SkipR2z2("entry unavailable", head.Value + 1);
                return wait;
            }
            if (_missingR2z2Entry && !wasMissing) _misses = 1;
            else if (recheck) _misses = 0;
        }

        if (_missingR2z2Entry)
        {
            lock (_coverageGate) _r2z2.State = "Catching up";
        }
        else
            ReachedHead(_r2z2, observed);
        return wait;
    }

    internal async Task<TimeSpan> StepEveKillAsync(CancellationToken stop)
    {
        if (_eveKill is null || !StartStep(_eveKillSource)) return TimeSpan.FromSeconds(10);

        var source = _eveKillSource;
        var requested = Now;
        try
        {
            var page = await _eveKill.PollAsync(source.Cursor, stop);
            if (source.Cursor == 0)
            {
                ResetSource(source, page.Head, requested);
                ReachedHead(source, requested);
                return TimeSpan.FromSeconds(6);
            }

            foreach (var entry in page.Entries)
            {
                var valid = Valid(entry.Kill);
                if (entry.Sequence != source.Cursor + 1 || !valid)
                    ResetSource(source, valid ? entry.Sequence - 1 : entry.Sequence, requested);
                if (valid) ProcessKill(entry.Kill, notify: Listening);
                lock (_coverageGate) source.Cursor = entry.Sequence;
            }

            if (source.Cursor == page.Head)
                ReachedHead(source, requested);
            else if (page.Entries.Count == 0)
                ResetSource(source, page.Head, requested);
            else
            {
                lock (_coverageGate) SaveCheckpoint();
            }

            return TimeSpan.FromSeconds(source.Cursor == page.Head ? 6 : 1);
        }
        catch (Exception ex) when (!stop.IsCancellationRequested && IsUpstreamFailure(ex))
        {
            return Retry(source, "EVE-KILL", ex);
        }
    }

    private void ResetSource(Source source, long cursor, DateTime from)
    {
        lock (_coverageGate)
        {
            var reset = source.Cursor != 0;
            source.Cursor = cursor;
            source.From = from;
            source.State = "Catching up";
            if (reset) SaveCheckpoint(force: true);
        }
    }

    private void ReachedHead(Source source, DateTime observed)
    {
        lock (_coverageGate)
        {
            var first = source.Through is null;
            source.From ??= observed;
            source.Through = observed;
            source.State = "Live";
            source.Backoff = TimeSpan.Zero;
            _coverageStarted ??= source.From.Value;
            AddWindow(_liveWindows, new(source.From.Value, observed));
            SaveCheckpoint(force: first);
        }
    }

    private TimeSpan Retry(Source source, string name, Exception ex)
    {
        lock (_coverageGate)
        {
            source.State = "Retrying";
            source.Backoff = DelayAfter(ex, source.Backoff);
            SaveCheckpoint();
            _logger.LogWarning("Killfeed: {Source}: {Error}; retry in {Seconds:0}s", name, ex.Message, source.Backoff.TotalSeconds);
            return source.Backoff;
        }
    }

    private static bool IsUpstreamFailure(Exception ex)
        => ex is UpstreamUnavailableException or HttpRequestException or OperationCanceledException or JsonException;

    private static TimeSpan DelayAfter(Exception ex, TimeSpan prior)
        => ex is UpstreamUnavailableException { RetryAfter: { } retry } && retry > TimeSpan.Zero ? retry
            : prior == TimeSpan.Zero ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(Math.Min(prior.TotalMinutes * 2, 15));
}
