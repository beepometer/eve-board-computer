using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class KillfeedFeature
{
    private static readonly TimeSpan SseIdle = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan SseReorderWait = TimeSpan.FromSeconds(5);
    private const int SseReorderLimit = 32;
    private static readonly TimeSpan LongPollFreshness = TimeSpan.FromSeconds(80);
    private readonly IEveKillStream? _eveKillStream;
    private readonly IKillmailStream? _killmailStream;
    private readonly Source _eveKillPush = new();
    private readonly Source _killmailStreamSource = new();
    private string? _killmailQueue;
    private DateTime _sseRetryAt;
    private DateTime _pollRetryAt;
    private DateTime _sseContactAt;
    private long _sseSession;
    private bool _sseBootstrap;
    private bool _usePoll;
    private bool _repairSseGap;

    private bool SseEnabled => _eveKillStream is not null && _settings.Current.EveKillSse;
    private bool PollEnabled => _eveKill is not null && _settings.Current.EveKillPoll;
    private bool KillmailStreamEnabled => _killmailStream is not null && _settings.Current.KillmailStream;

    internal async Task<TimeSpan> StepEveKillLiveAsync(CancellationToken stop)
    {
        if (!Listening) return TimeSpan.FromSeconds(10);
        if (_repairSseGap && PollEnabled)
        {
            if (Now < _pollRetryAt) return _pollRetryAt - Now;
            var wait = await StepEveKillAsync(stop);
            _pollRetryAt = Now + wait;
            _repairSseGap = _eveKillSource.State == "Catching up";
            return _repairSseGap ? wait : TimeSpan.Zero;
        }
        _repairSseGap = false;
        if (!SseEnabled || Now < _sseRetryAt)
        {
            if (PollEnabled && (!SseEnabled || _usePoll) && Now >= _pollRetryAt)
            {
                var wait = await StepEveKillAsync(stop);
                _pollRetryAt = Now + wait;
            }
            if (!SseEnabled) return PollEnabled ? _pollRetryAt - Now : TimeSpan.FromSeconds(10);
            var next = PollEnabled && _usePoll && _pollRetryAt < _sseRetryAt ? _pollRetryAt : _sseRetryAt;
            return next - Now;
        }

        StartStep(_eveKillSource);
        // Establish a cursor before the first connection so even a drop before the
        // first event can recover via either transport.
        if (!_sseBootstrap && _eveKillSource.Cursor == 0 && PollEnabled)
        {
            _sseBootstrap = true;
            await StepEveKillAsync(stop);
        }

        using var connection = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var idle = _time.CreateTimer(_ => connection.Cancel(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        var gap = false;
        var pending = new SortedDictionary<long, EveKillEntry>();
        try
        {
            await foreach (var entry in _eveKillStream!.ReadAsync(_eveKillSource.Cursor, Connected, connection.Token))
            {
                if (!Listening || !SseEnabled) return TimeSpan.Zero;
                if (pending.Count == 0) idle.Change(SseIdle, Timeout.InfiniteTimeSpan);
                if (entry.Sequence <= _eveKillSource.Cursor) continue;
                if (_eveKillSource.Cursor != 0 && entry.Sequence > _eveKillSource.Cursor + 1)
                {
                    // Concurrent publication can deliver adjacent sequence IDs out of order.
                    // Keep the committed cursor at the last contiguous entry until the gap closes.
                    if (pending.Count == 0) idle.Change(SseReorderWait, Timeout.InfiniteTimeSpan);
                    pending.TryAdd(entry.Sequence, entry);
                    if (pending.Count >= SseReorderLimit) throw new IOException("EVE-KILL SSE reorder buffer filled.");
                    continue;
                }
                Commit(entry);
                while (pending.Remove(_eveKillSource.Cursor + 1, out var next))
                    Commit(next);
                if (pending.Count == 0)
                    idle.Change(SseIdle, Timeout.InfiniteTimeSpan);
            }
            throw new IOException("EVE-KILL closed the event stream.");
        }
        catch (Exception ex) when (!stop.IsCancellationRequested && IsUpstreamFailure(ex))
        {
            gap |= pending.Count > 0;
            if (gap && !PollEnabled)
                foreach (var entry in pending.Values)
                {
                    if (entry.Sequence != _eveKillSource.Cursor + 1) BreakAt(entry.Sequence);
                    Commit(entry);
                }
            lock (_coverageGate)
            {
                var prior = _eveKillPush.Backoff;
                var retry = (ex as UpstreamUnavailableException)?.RetryAfter;
                var delay = retry > TimeSpan.Zero ? retry.Value
                    : TimeSpan.FromSeconds(prior == TimeSpan.Zero ? 2 : Math.Min(prior.TotalSeconds * 2, 60));
                _eveKillPush.State = "Retrying";
                _eveKillPush.Backoff = delay;
                BreakSequence(_eveKillPush);
                _usePoll = gap || prior > TimeSpan.Zero;
                _repairSseGap = gap && PollEnabled;
                _sseRetryAt = Now + (gap && delay < TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : delay);
                if (retry > TimeSpan.Zero)
                    _pollRetryAt = _pollRetryAt > Now + retry.Value ? _pollRetryAt : Now + retry.Value;
                _logger.LogWarning("Killfeed: EVE-KILL SSE: {Error}; retry in {Seconds:0}s",
                    _repairSseGap ? $"Gap after sequence {_eveKillSource.Cursor}; recovering from the poll feed" : ex.Message,
                    (_sseRetryAt - Now).TotalSeconds);
            }
            return PollEnabled && _usePoll ? TimeSpan.Zero : _sseRetryAt - Now;
        }
        finally
        {
            // Dispose the timer before disposing the token source, including an in-flight callback.
            await idle.DisposeAsync();
        }

        void Commit(EveKillEntry entry)
        {
            var valid = Valid(entry.Kill);
            if (!valid)
            {
                gap = true;
                if (PollEnabled) throw new JsonException("Invalid killmail in EVE-KILL SSE.");
                BreakAt(entry.Sequence);
            }
            else ProcessKill(entry.Kill!, source: ArrivalSource.EveKillSse);
            lock (_coverageGate)
            {
                _eveKillSource.Cursor = entry.Sequence;
                _sseContactAt = Now;
                if (valid) NoteSequenceContact(_eveKillPush, processed: true);
                _eveKillPush.Backoff = TimeSpan.Zero;
                _checkpointRevision++;
            }
            _usePoll = false;
        }

        void BreakAt(long sequence)
        {
            ResetSource(_eveKillSource, sequence - 1, Now);
            lock (_coverageGate)
            {
                BreakSequence(_eveKillPush);
                _eveKillPush.LastHeadAt = null;
            }
        }

        void Connected()
        {
            idle.Change(SseIdle, Timeout.InfiniteTimeSpan);
            lock (_coverageGate)
            {
                _eveKillPush.State = "Live";
                _sseContactAt = Now;
                _sseSession++;
                _eveKillPush.LastHeadAt = null;
                NoteSequenceContact(_eveKillPush);
                _coverageStarted ??= Now;
                _eveKillSource.State = "Standby";
                BreakSequence(_eveKillSource);
                _eveKillSource.From = null;
            }
        }
    }

    // Confirm the processed SSE prefix against the published head without blocking the event reader.
    internal async Task<TimeSpan> StepEveKillHeadAsync(CancellationToken stop)
    {
        var interval = TimeSpan.FromSeconds(20);
        long session;
        long cursor;
        DateTime observed;
        lock (_coverageGate)
        {
            if (!Listening || !SseEnabled || !Current(_eveKillPush, Freshness)) return interval;
            session = _sseSession;
            cursor = _eveKillSource.Cursor;
            observed = Now;
        }
        try
        {
            var head = await _eveKillStream!.HeadAsync(stop);
            lock (_coverageGate)
                if (head > 0 && head == cursor && cursor == _eveKillSource.Cursor && session == _sseSession
                    && Listening && SseEnabled && Current(_eveKillPush, Freshness) && observed >= Now - Freshness)
                    ReachedHead(_eveKillPush, completeThrough: null, emptySnapshotAt: observed);
        }
        catch (Exception ex) when (!stop.IsCancellationRequested && IsUpstreamFailure(ex))
        {
            _logger.LogDebug("Killfeed: EVE-KILL status: {Error}", ex.Message);
            if (ex is UpstreamUnavailableException { RetryAfter: { } retry } && retry > interval)
                return retry;
        }
        return interval;
    }

    internal async Task<TimeSpan> StepKillmailStreamAsync(CancellationToken stop)
    {
        if (!KillmailStreamEnabled || !StartStep(_killmailStreamSource)) return TimeSpan.FromSeconds(10);

        if (_killmailQueue is null)
        {
            lock (_coverageGate)
            {
                _killmailQueue = Guid.NewGuid().ToString("N");
                _checkpointRevision++;
            }
            // The provider tracks position by queue ID. Persist it before consuming the queue.
            await FlushCheckpointAsync();
        }
        try
        {
            var batch = await _killmailStream!.PollAsync(_killmailQueue, stop);
            if (!KillmailStreamEnabled || !Listening) return TimeSpan.Zero;
            foreach (var kill in batch)
                ProcessKill(kill, source: ArrivalSource.KillmailStream);
            lock (_coverageGate)
            {
                _killmailStreamSource.State = "Live";
                _killmailStreamSource.LastHeadAt = Now;
                _killmailStreamSource.Backoff = TimeSpan.Zero;
                if (batch.Count > 0) _checkpointRevision++;
            }
            return TimeSpan.Zero;
        }
        catch (Exception ex) when (!stop.IsCancellationRequested && IsUpstreamFailure(ex))
        {
            return Retry(_killmailStreamSource, "killmail.stream", ex);
        }
    }
}
