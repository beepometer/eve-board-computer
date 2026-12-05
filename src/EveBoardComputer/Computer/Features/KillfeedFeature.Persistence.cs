using System.Text.Json;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class KillfeedFeature
{
    private sealed record SourceCursor(long Cursor, DateTime? From, DateTime? Through, SequenceProgress? Progress,
        DateTime? SequenceThrough);
    private sealed record Checkpoint(SourceCursor R2z2, SourceCursor EveKill, DateTime? Started,
        List<Window> Live, List<Window>? Sequences, Dictionary<long, List<Window>> Systems, List<ThreatField.Kill> Sightings,
        GateCampHistory.Snapshot History, string? KillmailQueue);

    private const string CheckpointFile = "killfeed-checkpoint.json";

    // A manual route check can run in a different process from the engine. Read only
    // its historical evidence once per check; the caller supplies its own live mails.
    private sealed record HistoricalEvidence(GateCampHistory.Snapshot? History);

    internal static ThreatField RouteField(HazardPriorStore hazard, DateTime now)
    {
        var field = new ThreatField(hazard.LogitShift);
        var path = Path.Combine(Path.GetDirectoryName(hazard.FilePath)!, CheckpointFile);
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (JsonSerializer.Deserialize<HistoricalEvidence>(file)?.History is { Groups: not null, Hours: not null } history)
                field.RestoreHistory(history, now);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { /* System profiles remain available when the engine has no readable checkpoint. */ }
        return field;
    }

    private readonly string? _checkpointPath;
    private bool _restorePending = true;
    private long _checkpointRevision;
    private long _savedRevision;
    private readonly SemaphoreSlim _checkpointWriter = new(1, 1);

    private void RestoreCheckpoint()
    {
        lock (_coverageGate)
        {
            if (!_restorePending) return;
            _restorePending = false;
            if (_checkpointPath is not { } path || !File.Exists(path)) return;

            try
            {
                var now = Now;
                var saved = JsonSerializer.Deserialize<Checkpoint>(File.ReadAllText(path));
                if (saved is not { R2z2: not null, EveKill: not null, Live: not null, Systems: not null, Sightings: not null }) return;
                if (saved.Started > now || !ValidCursor(saved.R2z2) || !ValidCursor(saved.EveKill)) return;

                if (saved.History is { Groups: not null, Hours: not null }) _threats.RestoreHistory(saved.History, now);
                Restore(_r2z2, saved.R2z2);
                // Start at the current pointer when the last verified frontier is outside
                // the board's evidence window.
                var r2z2Through = new[] { _r2z2.SequenceThrough, _r2z2.Through, _r2z2.From }.Max();
                _r2z2NeedsHead = _r2z2.Cursor > 0 && !(r2z2Through >= now - ThreatField.Memory);
                Restore(_eveKillSource, saved.EveKill);
                if (Guid.TryParseExact(saved.KillmailQueue, "N", out _)) _killmailQueue = saved.KillmailQueue;
                _coverageStarted = saved.Started;
                _liveWindows = saved.Live.Where(Recent).ToList();
                _sequenceWindows = saved.Sequences?.Where(Recent).ToList() ?? [];
                _systemWindows = saved.Systems.ToDictionary(pair => pair.Key, pair => pair.Value.Where(Recent).ToList());

                // Restore evidence without replaying alerts. Both routes need the kills
                // leading up to the saved window, including kills away from a camp.
                foreach (var kill in saved.Sightings.OfType<ThreatField.Kill>().OrderBy(kill => kill.Received))
                {
                    if (kill.KillmailId > 0 && kill.Attackers is not null && kill.Time <= now && now - kill.Time <= ThreatField.Memory
                        && kill.Received is { } received && received >= kill.Time && received <= now && FirstReceipt(kill.KillmailId, received))
                        _threats.Add(kill, learn: false);
                }

                bool Recent(Window window) => window.Through <= now && window.Through >= now - ThreatField.Memory
                    && window.From <= window.Through;
                bool ValidCursor(SourceCursor source) => source.Cursor is >= 0 and < long.MaxValue
                    && !(source.From > now) && !(source.Through > now) && !(source.SequenceThrough > now)
                    && !(source.Progress?.Contact > now) && !(source.Progress?.Pending > now);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _logger.LogWarning(ex, "Could not load killfeed checkpoint");
            }
        }
    }

    private static void Restore(Source source, SourceCursor cursor)
    {
        source.Cursor = cursor.Cursor;
        source.From = cursor.From;
        source.Through = cursor.Through;
        source.Progress = cursor.Progress;
        source.SequenceThrough = cursor.SequenceThrough;
        source.State = "Catching up";
    }

    private async Task<TimeSpan> StepCheckpointAsync(CancellationToken stop)
    {
        await FlushCheckpointAsync();
        return TimeSpan.FromMinutes(1);
    }

    internal async Task FlushCheckpointAsync()
    {
        if (_checkpointPath is not { } path) return;
        await _checkpointWriter.WaitAsync();
        try
        {
            Checkpoint snapshot;
            long revision;
            lock (_coverageGate)
            {
                revision = _checkpointRevision;
                if (revision == _savedRevision) return;
                var cutoff = Now - ThreatField.Memory;
                foreach (var (system, windows) in _systemWindows.ToArray())
                {
                    windows.RemoveAll(window => window.Through < cutoff);
                    if (windows.Count == 0) _systemWindows.Remove(system);
                }
                var evidence = _threats.Checkpoint(Now);
                snapshot = new(Cursor(_r2z2), Cursor(_eveKillSource), _coverageStarted,
                    _liveWindows.Where(window => window.Through >= cutoff).ToList(),
                    _sequenceWindows.Where(window => window.Through >= cutoff).ToList(),
                    _systemWindows.ToDictionary(pair => pair.Key, pair => pair.Value.ToList()),
                    evidence.Sightings, evidence.History, _killmailQueue);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using (var file = File.Create(path + ".tmp"))
                await JsonSerializer.SerializeAsync(file, snapshot);
            File.Move(path + ".tmp", path, overwrite: true);
            _savedRevision = revision;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not save killfeed checkpoint");
        }
        finally { _checkpointWriter.Release(); }
    }

    private static SourceCursor Cursor(Source source)
        => new(source.Cursor, source.From, source.Through, source.Progress, source.SequenceThrough);
}
