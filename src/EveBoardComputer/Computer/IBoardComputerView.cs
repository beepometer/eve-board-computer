using System.Text.Json.Nodes;

namespace EveBoardComputer.Computer;

/// <summary>
/// What MCP tools and resources may see and do with the board computer. In the engine host
/// (tray or --computer) this is the engine itself (<see cref="LocalBoardComputerView"/>); in the MCP
/// MCP process it is <see cref="RemoteBoardComputer"/>, which asks the engine host over the
/// per-user engine channel. Results are plain data so they cross the channel unchanged.
/// </summary>
public interface IBoardComputerView
{
    /// <summary>Engine state for eve_computer status.</summary>
    Task<object> StatusAsync(CancellationToken ct);
    Task<List<Alert>> RecentAsync(int count, CancellationToken ct);
    /// <summary>The requested or followed pilot right now, from the game log.</summary>
    Task<PilotNow> PilotAsync(CancellationToken ct, long? characterId = null);
    Task<List<string>> BriefingAsync(long? characterId, CancellationToken ct);
    Task<object> FightAsync(CancellationToken ct);
    Task<object> ThreatsAsync(CancellationToken ct);
    /// <param name="raisedAt">When the caller asked; the engine drops the line if it could not speak it in time.</param>
    Task SayAsync(string text, int priority, DateTime raisedAt, CancellationToken ct);
    /// <summary>The settings with secrets hidden (<see cref="SettingsStore.Redacted"/>).</summary>
    Task<ComputerConfig> ConfigAsync(CancellationToken ct);
    /// <summary>Apply an MCP settings patch (<see cref="SettingsScope.Claude"/>, strict): all of it or nothing.</summary>
    Task<ComputerConfig> ConfigureAsync(JsonObject patch, CancellationToken ct, string actor = "Assistant");
    Task FightAnchorAsync(double? shield, double? armor, double? hull, string source, CancellationToken ct);
    Task FightRepairerAsync(bool running, CancellationToken ct);
    Task FightMissionAsync(string title, List<FightState.MissionWave>? waves, CancellationToken ct, long? characterId = null);
    /// <summary>The route the board computer watches ahead (null request: just read it); see <see cref="RouteFeature"/>.</summary>
    Task<object> RouteAsync(RouteRequest? request, CancellationToken ct, long? characterId = null);
    /// <summary>Intel reporter observations (<see cref="ReporterReliability"/>).</summary>
    Task<object> IntelAsync(CancellationToken ct);
    Task<object> AssistantReadAsync(string action, long pilotId, string? kind, string? objectRef, string? id,
        Guid? tripId, int count, CancellationToken ct);
    Task<Guid> BoardSaveAsync(BoardResultDraft draft, string actor, CancellationToken ct);
    Task<WatchRuleView> WatchProposeAsync(WatchRuleDraft draft, string actor, CancellationToken ct);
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
        if (reporters is null) throw new InvalidOperationException("Reporter observations unavailable.");
        return Task.FromResult<object>(new
        {
            open_reports = reporters.Open,
            reporters = reporters.Rows().Select(r => new
            {
                reporter = r.Reporter, reports = r.Reports, repeats = r.Repeats, kill_matches = r.KillMatches,
                unverified = r.Unverified, no_coverage = r.NoCoverage, last_report = r.LastReport
            }).ToList()
        });
    }

    public Task<object> RouteAsync(RouteRequest? request, CancellationToken ct, long? characterId = null)
    {
        if (route is null) throw new InvalidOperationException("This board computer has no route watch.");
        ct.ThrowIfCancellationRequested();
        return request is null
            ? Task.FromResult(computer.ForPilot(characterId, route.Status))
            : route.ApplyAsync(request, characterId, ct);
    }

    public Task<object> StatusAsync(CancellationToken ct) => Task.FromResult(computer.Status());

    public Task<List<Alert>> RecentAsync(int count, CancellationToken ct) => Task.FromResult(computer.Recent(Math.Clamp(count, 1, 300)));

    public Task<PilotNow> PilotAsync(CancellationToken ct, long? characterId = null)
        => Task.FromResult(computer.PilotState(characterId));

    public Task<List<string>> BriefingAsync(long? characterId, CancellationToken ct) => computer.BriefingAsync(characterId, ct);

    public Task<object> FightAsync(CancellationToken ct) => Task.FromResult(computer.FightSnapshot());

    public Task<object> ThreatsAsync(CancellationToken ct) => Task.FromResult(computer.ThreatSnapshot());


    public Task SayAsync(string text, int priority, DateTime raisedAt, CancellationToken ct)
    {
        computer.Say(text, Math.Clamp(priority, 0, 2), raisedAt);
        return Task.CompletedTask;
    }

    public Task<ComputerConfig> ConfigAsync(CancellationToken ct) => Task.FromResult(SettingsStore.Redacted(computer.Config));

    public Task<ComputerConfig> ConfigureAsync(JsonObject patch, CancellationToken ct, string actor = "Assistant")
        => Task.FromResult(SettingsStore.Redacted(computer.Settings.Apply(patch, SettingsScope.Claude, strict: true, actor: actor, source: WriteSource.Assistant)));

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
        computer.ForPilot(characterId, fix =>
        {
            if (fix.Who is { } who) computer.FightFor(who.CharacterId).SetMission(title, waves);
            else computer.FightMission(title, waves);
            return true;
        });
        return Task.CompletedTask;
    }

    public Task<object> AssistantReadAsync(string action, long pilotId, string? kind, string? objectRef, string? id,
        Guid? tripId, int count, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (pilotId <= 0) throw new ArgumentException("A positive pilot ID is required.");
        if (!computer.KnowsPilot(pilotId)) throw new EngineCharacterMismatchException("The pilot is not linked.");
        count = Math.Clamp(count, 1, 50);
        Guid? watchId = action == "watches" && id is not null ? ParseId(id) : null;
        return Task.FromResult<object>(action switch
        {
            "board" => new { pilot_id = pilotId, items = BoardItems().Take(count).ToArray() },
            "receipts" => new { pilot_id = pilotId, receipts = (computer.Receipts
                ?? throw new InvalidOperationException("Write receipts unavailable."))
                .For(pilotId, kind, objectRef ?? id).Take(count).ToArray() },
            "watches" => new { pilot_id = pilotId, watches = (computer.Feature<AssistantWatches>()
                ?? throw new InvalidOperationException("Assistant watches unavailable."))
                .Views(pilotId).Where(w => (tripId is null || w.TripId == tripId)
                    && (watchId is null || w.Id == watchId)).Take(count).Select(w => new
                    {
                        w.Id, w.TripId, w.Destination, w.Trigger, w.MaxJumps, w.Delivery, w.ExpiresAt, w.Actor,
                        w.State, armed = w.State is "armed" or "waiting", w.LastMatch
                    }).ToArray() },
            _ => throw new ArgumentException("Use board, receipts or watches.", nameof(action))
        });

        static Guid ParseId(string value) => Guid.TryParse(value, out var parsed) && parsed != Guid.Empty
            ? parsed : throw new ArgumentException("Use the board item or watch ID.", "id");

        IReadOnlyList<BoardResultView> BoardItems()
        {
            var board = computer.Feature<AssistantBoard>() ?? throw new InvalidOperationException("The Assistant board is unavailable.");
            if (id is null && objectRef is not null && (kind is null or AssistantBoard.FightDebrief)
                && computer.Feature<TrustFeature>()?.Review(objectRef) is { } fight && fight.PilotId == pilotId)
                return board.FightResults(fight);
            return board.Results(pilotId, kind, objectRef, id is null ? null : ParseId(id));
        }
    }

    public Task<Guid> BoardSaveAsync(BoardResultDraft draft, string actor, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var board = computer.Feature<AssistantBoard>() ?? throw new InvalidOperationException("The assistant board is unavailable.");
        var trust = computer.Feature<TrustFeature>();
        if (draft.Kind == AssistantBoard.FightDebrief && Guid.TryParse(draft.ObjectRef, out var shareId))
        {
            var share = trust?.SharedFight(shareId) ?? throw new ArgumentException("Fight share unavailable.");
            if (draft.PilotId != 0 && draft.PilotId != share.PilotId)
                throw new ArgumentException("The encounter is unavailable for this pilot.");
            draft = draft with { ObjectRef = share.Encounter, PilotId = share.PilotId };
        }
        return Task.FromResult(board.Save(draft, actor, result =>
        {
            if (result.Kind == AssistantBoard.FightDebrief)
            {
                if (trust?.Review(result.ObjectRef) is not { } fight || fight.PilotId != result.PilotId)
                    throw new ArgumentException("The encounter is unavailable for this pilot.");
            }
            else if (!computer.KnowsPilot(result.PilotId))
                throw new ArgumentException("The pilot is not linked.");
        }));
    }

    public Task<WatchRuleView> WatchProposeAsync(WatchRuleDraft draft, string actor, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var watches = computer.Feature<AssistantWatches>() ?? throw new InvalidOperationException("Assistant watches unavailable.");
        return Task.FromResult(watches.Propose(draft, actor));
    }

    public Task<object> TrustAsync(string part, int count, CancellationToken ct)
    {
        var trust = computer.Feature<TrustFeature>()
            ?? throw new InvalidOperationException("The trust feature is not running in this engine host.");
        if (part.StartsWith("fight_share:", StringComparison.Ordinal))
        {
            if (!Guid.TryParse(part[12..], out var id) || trust.SharedFight(id) is not { } share)
                throw new ArgumentException("Fight share unavailable.");
            return Task.FromResult<object>(new { evidence = share.Evidence, evidence_at = share.At });
        }
        if (part.StartsWith("fight:", StringComparison.Ordinal))
            return Task.FromResult<object>(trust.Review(part[6..]) ?? throw new ArgumentException("Encounter unavailable."));
        return Task.FromResult(trust.Snapshot(part, count));
    }
}
