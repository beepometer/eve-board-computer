using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class KillfeedFeature
{
    private sealed record Checkpoint(long NextSequence, CoverageStatus Coverage, List<ThreatField.Kill> Sightings);

    private readonly string? _checkpointPath;
    private bool _restorePending = true;
    private DateTime _checkpointAt;

    private void RestoreCheckpoint()
    {
        if (!_restorePending) return;
        _restorePending = false;
        if (_checkpointPath is not { } path) return;

        try
        {
            if (!File.Exists(path)) return;
            var now = Now;
            var saved = JsonSerializer.Deserialize<Checkpoint>(File.ReadAllText(path));
            if (saved is not { NextSequence: > 0 and < long.MaxValue, Sightings: not null, Coverage: { } coverage }
                || coverage.State is not ("live" or "late" or "gap")
                || coverage.Through > now || coverage.From > coverage.Through
                || coverage.From is not null && coverage.Through is null) return;

            // Both routes need the sightings leading up to the saved window, including moves away
            // from a camp. Restore them without replaying alerts or counting them as new receipts.
            foreach (var kill in saved.Sightings.OfType<ThreatField.Kill>().OrderBy(kill => kill.Received))
            {
                if (kill.KillmailId > 0 && kill.Attackers is not null && kill.Time <= now && now - kill.Time <= ThreatField.Memory
                    && kill.Received is { } received && received >= kill.Time && received <= now && FirstReceipt(kill.KillmailId, received))
                    _threats.Add(kill with { Nearby = _pilot.JumpsTo(kill.SystemId) is <= 10 });
            }

            _nextSequence = saved.NextSequence;
            _coverage = coverage.State == "gap" ? coverage : coverage with { State = "late" };
            _logger.LogInformation("Killfeed: resuming R2Z2 from sequence {Sequence}", _nextSequence);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "Could not load killfeed checkpoint");
        }
    }

    private void SaveCheckpoint(bool force = false)
    {
        if (_checkpointPath is not { } path || _nextSequence == 0) return;
        var now = Now;
        // During catch-up, share a write across a few seconds of reads. A sudden exit
        // can replay that batch. A gap or a clean shutdown writes immediately.
        if (!force && now - _checkpointAt < TimeSpan.FromSeconds(6)) return;
        _checkpointAt = now;
        try
        {
            var sightings = _threats.Recent(now - ThreatField.Memory).FindAll(kill => kill.KillmailId > 0);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(new Checkpoint(_nextSequence, _coverage, sightings)));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not save killfeed checkpoint");
        }
    }
}
