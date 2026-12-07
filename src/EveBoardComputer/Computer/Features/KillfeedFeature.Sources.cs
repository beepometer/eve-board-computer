using System.Text.Json;
using EveBoardComputer.Models;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class KillfeedFeature
{
    private sealed record SequenceProgress(DateTime From, DateTime Contact, DateTime? Pending = null);

    private sealed class Source
    {
        public long Cursor { get; set; }
        public DateTime? From { get; set; }
        public DateTime? Through { get; set; }
        public DateTime? LastHeadAt { get; set; }
        public SequenceProgress? Progress { get; set; }
        public DateTime? SequenceThrough { get; set; }
        public string State { get; set; } = "Waiting";
        public TimeSpan Backoff { get; set; }
    }

    private readonly Source _r2z2 = new();
    private readonly Source _eveKillSource = new();
    private KillFeedHead? _r2z2Head;
    private DateTime _r2z2HeadAt;
    private int _misses;

    private bool Listening => ListeningBlocker is null;

    private string? ListeningBlocker => _settings.Current switch
    {
        { Enabled: false } => "computer disabled",
        { Killfeed: false } => "killfeed disabled",
        _ => _pilot.Now.Near.Count == 0 ? "pilot area unavailable" : null
    };

    public async Task RunAsync(CancellationToken stop)
    {
        using var run = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var loops = new[] { FollowAsync(StepAsync, run.Token), FollowAsync(StepEveKillLiveAsync, run.Token),
            FollowAsync(StepEveKillHeadAsync, run.Token),
            FollowAsync(StepKillmailStreamAsync, run.Token), FollowAsync(StepEveCynoAsync, run.Token),
            FollowAsync(StepRouteHistoryAsync, run.Token), FollowAsync(StepFarRouteHistoryAsync, run.Token),
            FollowAsync(StepBackfillAsync, run.Token),
            FollowAsync(StepCheckpointAsync, run.Token) };
        try
        {
            await Task.WhenAny(loops);
            await run.CancelAsync();
            await Task.WhenAll(loops);
        }
        finally { await FlushCheckpointAsync(); }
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
            var now = Now;
            if (!listening || source.Progress?.Contact < now - Freshness)
                BreakSequence(source);
            if (!listening || !(source.LastHeadAt >= now - Freshness))
                source.State = "Catching up";
        }
        return listening;
    }

    // R2Z2 publishes one numbered file per kill. The cursor points to the next expected file.
    internal async Task<TimeSpan> StepAsync(CancellationToken stop)
    {
        if (!_settings.Current.ZkillR2z2 || !StartStep(_r2z2)) return TimeSpan.FromSeconds(10);
        try
        {
            var cutoff = Now - ThreatField.Memory;
            if (_r2z2.Cursor == 0 || !(_r2z2.From >= cutoff || _r2z2.LastHeadAt >= cutoff
                || _r2z2.Through >= cutoff || _r2z2.SequenceThrough >= cutoff))
            {
                var head = await ReadR2z2HeadAsync(stop);
                var next = head.FirstFile ?? head.Sequence + 1;
                if (_r2z2.Cursor != 0)
                    _logger.LogInformation("Killfeed: R2Z2 frontier aged out. Resuming at {Next} from {Previous}.", next, _r2z2.Cursor);
                ResetSource(_r2z2, next, Now);
                _misses = 0;
            }

            KillFeedRead read;
            try { read = await _feed.LiveKillAsync(_r2z2.Cursor, stop); }
            catch (JsonException ex)
            {
                SkipR2z2(ex.Message, _r2z2.Cursor + 1);
                return TimeSpan.Zero;
            }

            if (read.Kill is not { } kill)
                return await CheckR2z2FrontierAsync(read.AbsentAt, stop);

            if (!Valid(kill))
            {
                SkipR2z2("Missing killmail details", _r2z2.Cursor + 1);
                return TimeSpan.Zero;
            }

            ProcessKill(kill, notify: Listening, ArrivalSource.R2z2);
            _misses = 0;
            lock (_coverageGate)
            {
                _r2z2.Cursor++;
                NoteSequenceContact(_r2z2, processed: true);
                _r2z2.Backoff = TimeSpan.Zero;
                _checkpointRevision++;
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
        _misses = 0;
    }

    private async Task<KillFeedHead> ReadR2z2HeadAsync(CancellationToken stop)
    {
        var head = await _feed.LiveSequenceAsync(stop);
        _r2z2HeadAt = Now;
        return _r2z2Head = head;
    }

    private async Task<TimeSpan> CheckR2z2FrontierAsync(DateTime? absentAt, CancellationToken stop)
    {
        var online = _pilot.Now.Online;
        var wait = TimeSpan.FromSeconds(online ? 6 : 30);
        // The advertised file moves in batches. Keep retrying the numbered file at the
        // frontier and sample the pointer occasionally to detect a missing older file.
        var head = _r2z2Head is { FirstFile: not null } recent && Now - _r2z2HeadAt < TimeSpan.FromMinutes(1)
            ? recent : await ReadR2z2HeadAsync(stop);
        if (head.Sequence >= _r2z2.Cursor)
        {
            lock (_coverageGate)
            {
                BreakSequence(_r2z2);
                _r2z2.State = "Catching up";
            }
            if (++_misses >= (online ? 30 : 6))
            {
                if (head.Sequence > _r2z2.Cursor || head.FirstFile is null)
                    SkipR2z2("entry unavailable", head.FirstFile ?? head.Sequence + 1);
                else
                    SkipR2z2("advertised entry unavailable", _r2z2.Cursor + 1);
            }
        }
        else
        {
            _misses = 0;
            // A fresh 404 on the next file confirms the publication frontier.
            // The coarse starting pointer can rule out a frontier but cannot timestamp it.
            ReachedHead(_r2z2, head.Sequence == _r2z2.Cursor - 1 ? head.CompleteThrough : null, absentAt);
        }
        return wait;
    }

    internal async Task<TimeSpan> StepEveKillAsync(CancellationToken stop)
    {
        if (!PollEnabled || !StartStep(_eveKillSource)) return TimeSpan.FromSeconds(10);

        var source = _eveKillSource;
        var requested = Now;
        try
        {
            var page = await _eveKill!.PollAsync(source.Cursor, stop);
            if (source.Cursor == 0)
            {
                ResetSource(source, page.Head, requested);
                ReachedHead(source, page.UnsequencedRows ? null : page.CompleteThrough);
                return TimeSpan.FromSeconds(6);
            }

            lock (_coverageGate)
            {
                source.From ??= requested;
                _coverageStarted ??= requested;
            }
            if (page.UnsequencedRows)
                ResetSource(source, source.Cursor, requested);
            foreach (var entry in page.Entries)
            {
                var valid = Valid(entry.Kill);
                if (entry.Sequence != source.Cursor + 1 || !valid)
                    ResetSource(source, valid ? entry.Sequence - 1 : entry.Sequence, requested);
                if (valid) ProcessKill(entry.Kill!, notify: Listening, ArrivalSource.EveKillPoll);
                lock (_coverageGate)
                {
                    source.Cursor = entry.Sequence;
                    if (valid && !page.UnsequencedRows)
                        NoteSequenceContact(source, processed: true);
                    _checkpointRevision++;
                }
            }

            if (source.Cursor == page.Head && !page.UnsequencedRows)
                ReachedHead(source, page.CompleteThrough, page.Entries.Count == 0 ? page.ObservedAt : null);
            else if (page.Entries.Count == 0)
                ResetSource(source, page.Head, requested);
            else
            {
                lock (_coverageGate) source.State = "Catching up";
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
            if (source.Cursor == 0)
                NoteSequenceContact(source);
            else
                BreakSequence(source);
            source.Cursor = cursor;
            source.From = from;
            source.State = "Catching up";
            _coverageStarted ??= from;
            _checkpointRevision++;
        }
    }

    private void ReachedHead(Source source, DateTime? completeThrough, DateTime? emptySnapshotAt = null)
    {
        lock (_coverageGate)
        {
            var now = Now;
            source.State = "Live";
            source.LastHeadAt = now;
            source.Backoff = TimeSpan.Zero;
            var progress = NoteSequenceContact(source);
            var throughSequence = progress.Pending;
            // A fresh frontier observation extends a publication window once this
            // segment has processed entries. It says nothing about kill times.
            if ((throughSequence is not null || source.SequenceThrough >= progress.From)
                && emptySnapshotAt is { } observed && observed >= now - Freshness && observed <= now
                && (throughSequence is null || observed > throughSequence))
                throughSequence = observed;
            if (throughSequence is { } processed && processed >= progress.From
                && (source.SequenceThrough is null || processed > source.SequenceThrough))
            {
                source.SequenceThrough = processed;
                source.Progress = progress with { Pending = null };
                AddWindow(_sequenceWindows, new(progress.From, processed));
                _checkpointRevision++;
            }

            if (completeThrough is not { } through || through > now || through <= source.Through
                || source.From is not { } from || through < from) return;

            source.Through = through;
            AddWindow(_liveWindows, new(from, through));
            _checkpointRevision++;
        }
    }

    private TimeSpan Retry(Source source, string name, Exception ex)
    {
        lock (_coverageGate)
        {
            source.State = "Retrying";
            BreakSequence(source);
            source.Backoff = DelayAfter(ex, source.Backoff);
            if (source == _r2z2 && ex is ZkillBusyException { Status: 429 } busy)
                _logger.LogWarning("Killfeed: R2Z2: {Error} Cursor {Cursor}, last advertised {Head}, Retry-After {RetryAfter}. Retrying in {Seconds:0}s.",
                    ex.Message, source.Cursor, _r2z2Head?.Sequence, busy.RetryAfter, source.Backoff.TotalSeconds);
            else
                _logger.LogWarning("Killfeed: {Source}: {Error}; retry in {Seconds:0}s", name, ex.Message, source.Backoff.TotalSeconds);
            return source.Backoff;
        }
    }

    // Receipt time measures a fully processed publication stream, independently of the kill's event time.
    private SequenceProgress NoteSequenceContact(Source source, bool processed = false)
    {
        var now = Now;
        if (source.Progress?.Contact < now - Freshness)
            BreakSequence(source);
        var start = source.SequenceThrough is { } previous && now <= previous ? previous.AddTicks(1) : now;
        var progress = source.Progress ?? new(start, now);
        return source.Progress = progress with { Contact = now, Pending = processed ? now : progress.Pending };
    }

    private void BreakSequence(Source source)
    {
        if (source.Progress is not { } progress) return;
        if (source.SequenceThrough >= progress.From || progress.Pending is not null) _checkpointRevision++;
        source.Progress = null;
    }

    private static bool IsUpstreamFailure(Exception ex)
        => ex is UpstreamUnavailableException or HttpRequestException or OperationCanceledException or JsonException or IOException;

    private static TimeSpan DelayAfter(Exception ex, TimeSpan prior)
        => ex is UpstreamUnavailableException { RetryAfter: { } retry } && retry > TimeSpan.Zero ? retry
            : prior == TimeSpan.Zero ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(Math.Min(prior.TotalMinutes * 2, 15));
}
