using System.Text.Json;

namespace EveBoardComputer.Computer;

/// <summary>Local observations matched to logged jumps on their arrival side. Departure-side gate approach has no log timestamp.</summary>
internal sealed class WarningLeadTime(string folder, object? fileGate = null)
{
    private static readonly TimeSpan WarningLifetime = TimeSpan.FromMinutes(30);
    private readonly object _fileGate = fileGate ?? new();
    private readonly List<Warning> _pending = [];
    private PilotTracker.Movement? _completed;
    internal string Path { get; } = System.IO.Path.Combine(folder, "warning-lead-time.jsonl");

    private sealed record Warning(Guid Id, long Pilot, long PilotSystem, long From, long To, string Side,
        string Source, DateTime? Event, DateTime? Receipt, DateTime Cue);
    private sealed record Match(Guid Id, DateTime LoggedJump, bool? BeforeJump);
    internal sealed record Summary(int Before, int Matched, bool Available = true);

    internal void Record(PilotFix fix, RouteWatch.Leg leg, string side, string source, DateTime? at, DateTime? received,
        DateTime cue, PilotTracker.Movement? lastCrossing)
    {
        if (fix.Who is not { } pilot || (side == "arrival" ? leg.Prev : leg.Next) is not { } other)
            return;
        var arrival = side == "arrival";
        var warning = new Warning(Guid.NewGuid(), pilot.CharacterId, fix.SystemId, arrival ? other : leg.System,
            arrival ? leg.System : other, side, source, at, received, cue);
        if (!Append(warning) || !arrival) return;
        // The cue may be raised while a jump races with a feed callback.
        if (lastCrossing is { At: { } reached } && Matches(warning, lastCrossing) && fix.SystemId == leg.System)
            Resolve(warning, reached);
        else
            _pending.Add(warning);
    }

    internal void Move(PilotTracker.Movement move)
    {
        if (!move.GateCrossing || move.At is not { } at) return;
        foreach (var row in _pending.Where(w => Matches(w, move) && move.Observed - w.Cue <= WarningLifetime).ToList())
        {
            if (_completed is { } completed && Matches(row, completed)
                && (move.Observed > completed.Observed + RouteWatch.LogArrivalWindow
                    || at < completed.Observed - RouteWatch.LogArrivalWindow || at > completed.Observed))
                continue;
            Resolve(row, at);
            _pending.Remove(row);
        }
    }

    private static bool Matches(Warning warning, PilotTracker.Movement move)
        => warning.Pilot == move.CharacterId && warning.From == move.From && warning.To == move.To;

    private void Resolve(Warning warning, DateTime at)
    {
        // The EVE log has one-second precision. The same second is ambiguous.
        bool? early = warning.Cue < at ? true : warning.Cue >= at.AddSeconds(1) ? false : null;
        Append(new Match(warning.Id, at, early));
    }

    internal void RouteCompleted(PilotTracker.Movement position)
    {
        if (position.At is not null) return;
        _completed = position;
    }

    internal void Prune(DateTime now, RouteWatch.State? route)
    {
        var remaining = route is { Following: true } ? route.Systems.Skip(Math.Max(0, route.Index - 1)).ToList() : [];
        var edges = remaining.Zip(remaining.Skip(1)).ToHashSet();
        if (_completed is { } position && now - position.Observed > RouteWatch.LogArrivalWindow) _completed = null;
        _pending.RemoveAll(w => now - w.Cue > WarningLifetime ||
            !edges.Contains((w.From, w.To)) && (_completed is not { } completed || !Matches(w, completed)));
    }

    internal void Reset()
    {
        _pending.Clear();
        _completed = null;
    }

    internal Summary ReadSummary()
    {
        lock (_fileGate) return ReadFile();
    }

    private Summary ReadFile()
    {
        var before = 0;
        var matched = 0;
        try
        {
            using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                try
                {
                    using var row = JsonDocument.Parse(line);
                    if (row.RootElement.ValueKind != JsonValueKind.Object
                        || !row.RootElement.TryGetProperty(nameof(Match.BeforeJump), out var early)) continue;
                    if (early.ValueKind is JsonValueKind.True or JsonValueKind.False) matched++;
                    if (early.ValueKind == JsonValueKind.True) before++;
                }
                catch (JsonException) { /* Skip a damaged row. */ }
            }
            return new(before, matched);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new(0, 0); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(0, 0, Available: false);
        }
    }

    private bool Append<T>(T row)
    {
        try
        {
            Directory.CreateDirectory(folder);
            lock (_fileGate) JsonLineAppend.Write(Path, JsonSerializer.Serialize(row));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
