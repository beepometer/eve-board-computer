using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class KillfeedFeature
{
    private static readonly TimeSpan SseIdle = TimeSpan.FromSeconds(40);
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

    private bool SseEnabled => _eveKillStream is not null && _settings.Current.EveKillSse;
    private bool PollEnabled => _eveKill is not null && _settings.Current.EveKillPoll;
    private bool KillmailStreamEnabled => _killmailStream is not null && _settings.Current.KillmailStream;

    internal async Task<TimeSpan> StepEveKillLiveAsync(CancellationToken stop)
    {
        if (!Listening) return TimeSpan.FromSeconds(10);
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
        try
        {
            await foreach (var entry in _eveKillStream!.ReadAsync(_eveKillSource.Cursor, Connected, connection.Token))
            {
                if (!Listening || !SseEnabled) return TimeSpan.Zero;
                idle.Change(SseIdle, Timeout.InfiniteTimeSpan);
                if (entry.Sequence <= _eveKillSource.Cursor) continue;
                var valid = Valid(entry.Kill);
                if ((_eveKillSource.Cursor != 0 && entry.Sequence != _eveKillSource.Cursor + 1) || !valid)
                {
                    gap = true;
                    if (PollEnabled) throw new JsonException("Gap in EVE-KILL SSE; recovering from the poll feed.");
                    ResetSource(_eveKillSource, entry.Sequence - 1, Now);
                    lock (_coverageGate)
                    {
                        BreakSequence(_eveKillPush);
                        _eveKillPush.LastHeadAt = null;
                    }
                }
                if (valid) ProcessKill(entry.Kill!, source: ArrivalSource.EveKillSse);
                lock (_coverageGate)
                {
                    _eveKillSource.Cursor = entry.Sequence;
                    _sseContactAt = Now;
                    if (valid) NoteSequenceContact(_eveKillPush, processed: true);
                    else BreakSequence(_eveKillPush);
                    _eveKillPush.Backoff = TimeSpan.Zero;
                    _checkpointRevision++;
                }
                _usePoll = false;
            }
            throw new IOException("EVE-KILL closed the event stream.");
        }
        catch (Exception ex) when (!stop.IsCancellationRequested && IsUpstreamFailure(ex))
        {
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
                _sseRetryAt = Now + (gap && delay < TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : delay);
                if (retry > TimeSpan.Zero)
                    _pollRetryAt = _pollRetryAt > Now + retry.Value ? _pollRetryAt : Now + retry.Value;
                _logger.LogWarning("Killfeed: EVE-KILL SSE: {Error}; retry in {Seconds:0}s",
                    ex.Message, (_sseRetryAt - Now).TotalSeconds);
            }
            return PollEnabled && _usePoll ? TimeSpan.Zero : _sseRetryAt - Now;
        }
        finally
        {
            // Dispose the timer before disposing the token source, including an in-flight callback.
            await idle.DisposeAsync();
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
