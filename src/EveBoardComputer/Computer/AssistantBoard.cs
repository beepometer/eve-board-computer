using System.Globalization;
using EveBoardComputer.Services;

namespace EveBoardComputer.Computer;

public sealed record HaulBoardRoute(string From, string To, long TypeId, long Units)
{
    private string QuotePrefix => FormattableString.Invariant($"haul:{From}:{To}:{TypeId}:{Units}:");

    internal string QuoteId(DateTimeOffset originAt, DateTimeOffset destinationAt)
        => QuotePrefix + FormattableString.Invariant($"{originAt.UtcTicks}:{destinationAt.UtcTicks}");

    internal bool Matches(string quoteId) => QuotedAt(quoteId) is not null;

    internal DateTimeOffset? QuotedAt(string quoteId) => QuoteTimes(quoteId)?.EvidenceAt;

    internal sealed record QuoteEvidence(DateTimeOffset Origin, DateTimeOffset Destination, string? Signature)
    {
        internal DateTimeOffset EvidenceAt => Origin < Destination ? Origin : Destination;
    }

    internal QuoteEvidence? QuoteTimes(string quoteId)
    {
        if (!quoteId.StartsWith(QuotePrefix, StringComparison.Ordinal)) return null;
        var parts = quoteId[QuotePrefix.Length..].Split(':');
        if (parts.Length is not (2 or 3) || !ReadTicks(parts[0], out var origin) || !ReadTicks(parts[1], out var destination))
            return null;
        return new(new(origin, TimeSpan.Zero), new(destination, TimeSpan.Zero), parts.Length == 3 ? parts[2] : null);

        static bool ReadTicks(string text, out long ticks) =>
            long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out ticks)
            && ticks > 0 && ticks <= DateTime.MaxValue.Ticks;
    }

    internal static HaulBoardRoute Parse(string quoteId)
    {
        var parts = quoteId.Length <= 160 ? quoteId.Split(':') : [];
        if (parts is ["haul", var from, var to, var item, var quantity, _, _, ..]
            && long.TryParse(item, NumberStyles.None, CultureInfo.InvariantCulture, out var typeId) && typeId > 0
            && long.TryParse(quantity, NumberStyles.None, CultureInfo.InvariantCulture, out var units) && units > 0)
        {
            var route = new HaulBoardRoute(TradeHubs.Resolve(from).Key, TradeHubs.Resolve(to).Key, typeId, units);
            if (route.From != route.To && route.Matches(quoteId)) return route;
        }
        throw new ArgumentException("Use the quote ID returned by eve_haul_planner.");
    }

}

public sealed record BoardResultDraft(string Kind, long PilotId, string ObjectRef, string Conclusion, string[] EvidenceRefs,
    DateTimeOffset EvidenceAt, string DedupeKey, DateTimeOffset? ExpiresAt = null, HaulBoardRoute? HaulRoute = null,
    decimal? FloorPrice = null, decimal? MaxSpend = null);

public sealed record BoardResult(Guid Id, string Actor, DateTimeOffset SavedAt, BoardResultDraft Draft, string? Invalidation = null);

internal sealed record BoardResultView(BoardResult Result, string State)
{
    public string? Label => State switch
    {
        "below_floor" => "Below your floor",
        "stale" => "Stale",
        "checking" => "Checking quotes",
        _ => null
    };
}

/// <summary>Persisted answers attached to board objects, with live checks for saved haul thresholds.</summary>
internal sealed class AssistantBoard(ComputerOptions options, MarketService market, TimeProvider time, HaulQuoteIds quoteIds) : IBoardFeature
{
    internal const string FightDebrief = "fight_debrief";
    internal const string HaulPlan = "haul_plan";
    private readonly AssistantFile _file = new(options.Folder, "assistant-board.json");
    private readonly object _gate = new();
    private readonly Dictionary<Guid, DateTimeOffset> _checkedUntil = [];
    private readonly SemaphoreSlim _wake = new(0, 1);
    private long _revision;

    public string Name => "assistant";
    internal long Revision => Interlocked.Read(ref _revision);
    internal event Action? Changed;

    internal IReadOnlyList<BoardResultView> Results(long pilotId, string? kind = null, string? objectRef = null, Guid? id = null)
        => Results(pilotId, kind, draft => objectRef is null || draft.ObjectRef == objectRef, id);

    private IReadOnlyList<BoardResultView> Results(long pilotId, string? kind, Func<BoardResultDraft, bool> match, Guid? id = null)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            return Read().Where(r => r.Draft.PilotId == pilotId && (kind is null || r.Draft.Kind == kind) && (id is null || r.Id == id) && match(r.Draft))
                .TakeLast(100).Reverse().Select(r => new BoardResultView(r, State(r, now))).ToArray();
        }
    }

    internal IReadOnlyList<BoardResultView> FightResults(FightReview fight)
    {
        if (fight.PilotId is not { } pilot) return [];
        var loss = fight.KillmailId is { } mail ? FightReview.LossPrefix + mail : null;
        return Results(pilot, FightDebrief, draft => draft.ObjectRef == fight.Id || draft.ObjectRef == loss);
    }

    internal Guid Save(BoardResultDraft draft, string actor, Action<BoardResultDraft>? checkObject = null)
    {
        var now = time.GetUtcNow();
        draft = Validate(draft, now);
        BoardResult result;
        lock (_gate)
        {
            var rows = Read();
            if (rows.FirstOrDefault(r => r.Draft.PilotId == draft.PilotId && r.Draft.Kind == draft.Kind
                && r.Draft.DedupeKey == draft.DedupeKey) is { } existing)
            {
                var prior = existing.Draft;
                if (prior != (draft with { EvidenceRefs = prior.EvidenceRefs })
                    || !prior.EvidenceRefs.Order(StringComparer.Ordinal).SequenceEqual(draft.EvidenceRefs))
                    throw new ArgumentException("The dedupe key is already used with different terms. Use a new key.");
                return existing.Id;
            }
            if (draft.HaulRoute is { } route && !quoteIds.Verify(route, draft.ObjectRef, draft.EvidenceAt, now))
                throw new ArgumentException("Use the issued quote ID and evidence time from eve_haul_planner.");
            checkObject?.Invoke(draft);
            result = new BoardResult(Guid.NewGuid(), actor, now, draft);
            rows.Add(result);
            Save(rows);
            if (_wake.CurrentCount == 0) _wake.Release();
        }
        Publish();
        return result.Id;
    }

    internal static BoardResultDraft Validate(BoardResultDraft draft, DateTimeOffset now)
    {
        static string Required(string? text, int max, string label)
            => text?.Trim() is { Length: > 0 } value && value.Length <= max ? value
                : throw new ArgumentException($"{label} must contain 1–{max} characters.");

        if (draft.Kind is not (FightDebrief or HaulPlan)) throw new ArgumentException("Use fight_debrief or haul_plan.");
        if (draft.PilotId <= 0) throw new ArgumentException("A pilot ID is required.");
        if (draft.EvidenceAt == default || draft.EvidenceAt > now) throw new ArgumentException("Use the UTC time of the evidence.");
        if (draft.ExpiresAt is { } expires && expires <= draft.EvidenceAt)
            throw new ArgumentException("Expiry must follow the evidence time.");
        if (draft.EvidenceRefs is not { Length: > 0 and <= 20 }) throw new ArgumentException("Supply 1–20 evidence references.");
        var objectRef = Required(draft.ObjectRef, 160, "Object reference");
        var route = draft.HaulRoute;
        if (draft.Kind == HaulPlan)
        {
            if (route is not { TypeId: > 0, Units: > 0 } || string.IsNullOrWhiteSpace(route.From) || string.IsNullOrWhiteSpace(route.To))
                throw new ArgumentException("Provide the haul quote's hubs, type ID and units.");
            route = route with { From = TradeHubs.Resolve(route.From).Key, To = TradeHubs.Resolve(route.To).Key };
            if (route.From == route.To || !route.Matches(objectRef))
                throw new ArgumentException("Use the quote ID and route returned by the haul quote.");
            if (!HasThresholds(draft))
                throw new ArgumentException("A haul plan requires a positive floor price and max spend.");
        }
        else if (route is not null || draft.FloorPrice is not null || draft.MaxSpend is not null)
            throw new ArgumentException("Only haul plans have a haul route or price thresholds.");

        return draft with
        {
            ObjectRef = objectRef, HaulRoute = route,
            Conclusion = Required(ShareReport.Clean(draft.Conclusion), 320, "Conclusion"),
            DedupeKey = Required(draft.DedupeKey, 100, "Dedupe key"),
            EvidenceRefs = draft.EvidenceRefs.Select(r => Required(r, 240, "Evidence reference"))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
        };
    }

    public async Task RunAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            await RefreshAsync(stop);
            await _wake.WaitAsync(TimeSpan.FromSeconds(30), stop);
        }
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        List<BoardResult> candidates;
        var now = time.GetUtcNow();
        lock (_gate)
        {
            candidates = Read().Where(r => r.Invalidation is null && (r.Draft.ExpiresAt <= now
                || r.Draft.HaulRoute is not null && _checkedUntil.GetValueOrDefault(r.Id) <= now)).ToList();
        }
        if (candidates.Count == 0) return;

        var outcomes = new Dictionary<Guid, (string? Invalidation, DateTimeOffset? Until)>();
        foreach (var r in candidates.Where(r => r.Draft.ExpiresAt <= now || !Verified(r.Draft, now)))
            outcomes.Add(r.Id, ("stale", null));
        foreach (var group in candidates.Where(r => !outcomes.ContainsKey(r.Id))
            .GroupBy(r => (r.Draft.HaulRoute!.From, r.Draft.HaulRoute.To, r.Draft.HaulRoute.TypeId)))
        {
            var (from, to, typeId) = group.Key;
            var (asks, bids) = await MarketQuotes.PairAsync(market, TradeHubs.Resolve(from), TradeHubs.Resolve(to), typeId, ct);
            foreach (var result in group)
                outcomes.Add(result.Id, Evaluate(result.Draft, asks, bids, time.GetUtcNow()));
        }

        var changed = false;
        lock (_gate)
        {
            var rows = Read();
            var invalidated = false;
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (!outcomes.TryGetValue(row.Id, out var outcome)) continue;
                if (outcome.Invalidation is { } state)
                {
                    rows[i] = row with { Invalidation = state };
                    _checkedUntil.Remove(row.Id);
                    invalidated = true;
                }
                else if (outcome.Until is { } until)
                {
                    changed |= _checkedUntil.GetValueOrDefault(row.Id) <= now;
                    _checkedUntil[row.Id] = until;
                }
                else changed |= _checkedUntil.Remove(row.Id);
            }
            if (invalidated) Save(rows);
            changed |= invalidated;
        }
        if (changed) Publish();
    }

    internal static (string? Invalidation, DateTimeOffset? Until) Evaluate(BoardResultDraft draft,
        MarketQuotes.Quote origin, MarketQuotes.Quote destination, DateTimeOffset now)
    {
        if (draft.ExpiresAt <= now || !HasThresholds(draft)) return ("stale", null);
        if (origin.Coverage != "complete" || destination.Coverage != "complete"
            || origin.ObservedAt is null || destination.ObservedAt is null
            || origin.FreshUntil is not { } originUntil || originUntil <= now
            || destination.FreshUntil is not { } destinationUntil || destinationUntil <= now)
            return (null, null);

        var units = draft.HaulRoute!.Units;
        var buy = origin.BuyNow(units);
        var sell = destination.InstantSell(units);
        if (sell.Quantity == units && sell.ExactTotal is { } proceeds && proceeds / units < draft.FloorPrice!.Value)
            return ("below_floor", null);
        if (buy.Quantity != units || sell.Quantity != units || buy.ExactTotal is not { } cost
            || sell.ExactTotal is null || cost > draft.MaxSpend!.Value)
            return ("stale", null);
        return (null, originUntil < destinationUntil ? originUntil : destinationUntil);
    }

    private static bool HasThresholds(BoardResultDraft draft) => draft.FloorPrice is > 0 && draft.MaxSpend is > 0;

    private bool Verified(BoardResultDraft draft, DateTimeOffset now) => draft.HaulRoute is not { } route
        || HasThresholds(draft) && quoteIds.Verify(route, draft.ObjectRef, draft.EvidenceAt, now);

    private string State(BoardResult row, DateTimeOffset now)
    {
        if (row.Draft.ExpiresAt <= now || !Verified(row.Draft, now)) return "stale";
        if (row.Invalidation is { } invalidation) return invalidation;
        return row.Draft.HaulRoute is null || _checkedUntil.GetValueOrDefault(row.Id) > now ? "current" : "checking";
    }

    private List<BoardResult> Read() => _file.Locked(path => AssistantFile.Read<List<BoardResult>>(path) ?? []);
    private void Save(List<BoardResult> rows) => _file.Locked(path => { AssistantFile.Write(path, rows); return true; });

    private void Publish()
    {
        Interlocked.Increment(ref _revision);
        Changed?.Invoke();
    }
}
