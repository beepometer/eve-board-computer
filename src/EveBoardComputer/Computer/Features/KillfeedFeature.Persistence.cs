using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class KillfeedFeature
{
    private sealed record SourceCursor(long Cursor, DateTime? From, DateTime? Through);
    private sealed record Checkpoint(SourceCursor R2z2, SourceCursor EveKill, DateTime? Started,
        List<Window> Live, Dictionary<long, List<Window>> Systems, List<ThreatField.Kill> Sightings);

    private readonly string? _checkpointPath;
    private bool _restorePending = true;
    private DateTime _checkpointAt;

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

                Restore(_r2z2, saved.R2z2);
                Restore(_eveKillSource, saved.EveKill);
                _coverageStarted = saved.Started;
                _liveWindows = saved.Live.Where(Recent).ToList();
                _systemWindows = saved.Systems.ToDictionary(pair => pair.Key, pair => pair.Value.Where(Recent).ToList());

                // Restore evidence without replaying alerts. Both routes need the kills
                // leading up to the saved window, including kills away from a camp.
                foreach (var kill in saved.Sightings.OfType<ThreatField.Kill>().OrderBy(kill => kill.Received))
                {
                    if (kill.KillmailId > 0 && kill.Attackers is not null && kill.Time <= now && now - kill.Time <= ThreatField.Memory
                        && kill.Received is { } received && received >= kill.Time && received <= now && FirstReceipt(kill.KillmailId, received))
                        _threats.Add(kill with { Nearby = _pilot.JumpsTo(kill.SystemId) is <= 10 });
                }

                bool Recent(Window window) => window.Through <= now && window.Through >= now - ThreatField.Memory
                    && window.From <= window.Through;
                bool ValidCursor(SourceCursor source) => source.Cursor is >= 0 and < long.MaxValue
                    && !(source.From > now) && !(source.Through > now);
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
        source.State = "Catching up";
    }

    private void SaveCheckpoint(bool force = false)
    {
        lock (_coverageGate)
        {
            if (_checkpointPath is not { } path || _r2z2.Cursor == 0 && _eveKillSource.Cursor == 0) return;
            var now = Now;
            // Catch-up can replay this batch after a sudden exit.
            if (!force && now - _checkpointAt < TimeSpan.FromSeconds(6)) return;
            _checkpointAt = now;
            try
            {
                foreach (var (system, windows) in _systemWindows.ToArray())
                {
                    windows.RemoveAll(window => now - window.Through > ThreatField.Memory);
                    if (windows.Count == 0) _systemWindows.Remove(system);
                }
                var sightings = _threats.Recent(now - ThreatField.Memory).FindAll(kill => kill.KillmailId > 0);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(new Checkpoint(
                    Cursor(_r2z2), Cursor(_eveKillSource), _coverageStarted, _liveWindows, _systemWindows, sightings)));
                File.Move(path + ".tmp", path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not save killfeed checkpoint");
            }
        }
    }

    private static SourceCursor Cursor(Source source) => new(source.Cursor, source.From, source.Through);
}
