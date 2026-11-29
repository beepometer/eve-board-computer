using System.Text.Json.Nodes;

namespace EveBoardComputer.Computer;

/// <summary>
/// What Claude's tools and resources may see and do with the board computer. In the engine host
/// (tray or --computer) this is the engine itself (<see cref="LocalBoardComputerView"/>); in Claude's
/// MCP process it is <see cref="RemoteBoardComputer"/>, which asks the engine host over the
/// per-user engine channel. Results are plain data so they cross the channel unchanged.
/// </summary>
public interface IBoardComputerView
{
    /// <summary>Engine state for eve_computer status.</summary>
    Task<object> StatusAsync(CancellationToken ct);
    Task<List<Alert>> RecentAsync(int count, CancellationToken ct);
    /// <summary>The followed pilot right now, from the game log.</summary>
    Task<PilotNow> PilotAsync(CancellationToken ct, long? characterId = null);
    Task<List<string>> BriefingAsync(long? characterId, CancellationToken ct);
    Task<object> FightAsync(CancellationToken ct);
    Task<object> ThreatsAsync(CancellationToken ct);
    Task<object> VoicesAsync(CancellationToken ct);
    /// <param name="raisedAt">When the caller asked; the engine drops the line if it could not speak it in time.</param>
    Task SayAsync(string text, int priority, DateTime raisedAt, CancellationToken ct);
    /// <summary>The settings with secrets hidden (<see cref="SettingsStore.Redacted"/>).</summary>
    Task<ComputerConfig> ConfigAsync(CancellationToken ct);
    /// <summary>Apply a settings patch as Claude (<see cref="SettingsScope.Claude"/>, strict): all of it or nothing.</summary>
    Task<ComputerConfig> ConfigureAsync(JsonObject patch, CancellationToken ct);
    Task FightAnchorAsync(double? shield, double? armor, double? hull, string source, CancellationToken ct);
    Task FightRepairerAsync(bool running, CancellationToken ct);
    Task FightMissionAsync(string title, List<FightState.MissionWave>? waves, CancellationToken ct, long? characterId = null);
    /// <summary>The route the board computer watches ahead (null request: just read it); see <see cref="RouteFeature"/>.</summary>
    Task<object> RouteAsync(RouteRequest? request, CancellationToken ct, long? characterId = null);
    /// <summary>The intel reporters' learned reliability (<see cref="ReporterReliability"/>).</summary>
    Task<object> IntelAsync(CancellationToken ct);
    /// <summary>The Trust page (flight assistant phase E): <paramref name="part"/> is trust (calibration, proposals), debriefs, autopsies or all.</summary>
    Task<object> TrustAsync(string part, int count, CancellationToken ct)
        => throw new InvalidOperationException("This board computer keeps no trust ledger (an older engine host?).");
}

/// <summary>The command addressed a different character than the engine follows.</summary>
public sealed class EngineCharacterMismatchException(string message) : InvalidOperationException(message) { }

/// <summary>The followed pilot's live state (from the game log; nulls before any log line).</summary>
public sealed record PilotNow(
    string? Character, string? Where, string? System, string? Station, bool? Autopilot, bool? InCombat,
    DateTime? LastLogLine, PilotSession.Report? Session, long? CharacterId = null);

/// <summary>The engine host's own view: straight calls into the running engine.</summary>
public sealed class LocalBoardComputerView(BoardComputer computer, RouteFeature? route = null, ReporterReliability? reporters = null) : IBoardComputerView
{
    public Task<object> IntelAsync(CancellationToken ct)
    {
        if (reporters is null) throw new InvalidOperationException("This board computer keeps no reporter reliability.");
        var now = DateTime.UtcNow;
        return Task.FromResult<object>(new
        {
            mean = Math.Round(reporters.Mean(now), 2),
            open_reports = reporters.Open,
            reporters = reporters.Rows(now).Select(r => new
            {
                reporter = r.Reporter, reports = r.Reports, confirmed = r.Confirmed, missed = r.Missed, reliability = r.Reliability, last_report = r.LastReport
            }).ToList(),
            note = $"A report of hostiles counts as confirmed by a player kill in that system (from {ReporterReliability.Before.TotalMinutes:0} minutes before to {ReporterReliability.Window.TotalMinutes:0} after) or by another reporter naming it in that time; otherwise half a miss. Reliability = (confirmed + {ReporterReliability.PriorStrength:0} x mean) / (resolved + {ReporterReliability.PriorStrength:0}), evidence halving every {ReporterReliability.HalfLifeDays:0} days. Names are kept on this PC only (intel-reporters.json)."
        });
    }

    public Task<object> RouteAsync(RouteRequest? request, CancellationToken ct, long? characterId = null)
    {
        if (route is null) throw new InvalidOperationException("This board computer has no route watch.");
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(computer.ForCharacter(characterId, _ => request is null ? route.Status() : route.Apply(request)));
    }

    public Task<object> StatusAsync(CancellationToken ct) => Task.FromResult(computer.Status());

    public Task<List<Alert>> RecentAsync(int count, CancellationToken ct) => Task.FromResult(computer.Recent(Math.Clamp(count, 1, 300)));

    public Task<PilotNow> PilotAsync(CancellationToken ct, long? characterId = null)
        => Task.FromResult(computer.PilotState(characterId));

    public Task<List<string>> BriefingAsync(long? characterId, CancellationToken ct) => computer.BriefingAsync(characterId, ct);

    public Task<object> FightAsync(CancellationToken ct) => Task.FromResult(computer.FightSnapshot());

    public Task<object> ThreatsAsync(CancellationToken ct) => Task.FromResult(computer.ThreatSnapshot());

    public Task<object> VoicesAsync(CancellationToken ct) => Task.FromResult(computer.Voices());

    public Task SayAsync(string text, int priority, DateTime raisedAt, CancellationToken ct)
    {
        computer.Say(text, Math.Clamp(priority, 0, 2), raisedAt);
        return Task.CompletedTask;
    }

    public Task<ComputerConfig> ConfigAsync(CancellationToken ct) => Task.FromResult(SettingsStore.Redacted(computer.Config));

    public Task<ComputerConfig> ConfigureAsync(JsonObject patch, CancellationToken ct)
        => Task.FromResult(SettingsStore.Redacted(computer.Settings.Apply(patch, SettingsScope.Claude, strict: true)));

    public Task FightAnchorAsync(double? shield, double? armor, double? hull, string source, CancellationToken ct)
    {
        computer.FightAnchor(shield, armor, hull, source);
        return Task.CompletedTask;
    }

    public Task FightRepairerAsync(bool running, CancellationToken ct)
    {
        computer.FightRepairer(running);
        return Task.CompletedTask;
    }

    public Task FightMissionAsync(string title, List<FightState.MissionWave>? waves, CancellationToken ct, long? characterId = null)
    {
        ct.ThrowIfCancellationRequested();
        computer.ForCharacter(characterId, _ =>
        {
            computer.FightMission(title, waves);
            return true;
        });
        return Task.CompletedTask;
    }

    public Task<object> TrustAsync(string part, int count, CancellationToken ct)
        => Task.FromResult(computer.Feature<TrustFeature>()?.Snapshot(part, count)
                           ?? throw new InvalidOperationException("The trust feature is not running in this engine host."));
}
