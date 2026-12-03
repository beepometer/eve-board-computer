using System.Collections.Concurrent;
using EveBoardComputer.Auth;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace EveBoardComputer.Computer;

/// <summary>
/// The contract wishlist: new public contracts holding a watched ship or item at a good price, near
/// the pilot or at the hubs. Checked every 30 minutes per trading pilot, starting about four minutes after launch. The first check reports what is
/// already up in one line; later ones each new find.
/// </summary>
public sealed class ContractWatchFeature : IBoardFeature
{
    private readonly UniverseService _universe;
    private readonly CharacterDataService _me;
    private readonly SettingsStore _settings;
    private readonly AlertBus _alerts;
    private readonly IPilotContext _pilot;
    private readonly PositionFeature _position;
    private readonly ContractService? _contracts;
    private readonly FuzzworkClient? _fuzzwork;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<Guid, MatchCheck> _matches = new();
    private readonly Dictionary<Guid, HashSet<long>> _seen = new();

    private sealed record MatchCheck(WatchQuery Query, DateTime Attempted, DateTime? LastSuccess, string State, ContractMatch[] Items,
        DateTime? SnapshotAt = null, string? Coverage = null);
    private sealed record WatchQuery(string Want, int Jumps, double MinDiscount, double? MaxPrice, ContractSource Source);

    internal sealed record ContractMatch(long ContractId, long? PilotId, string Name, string Location, double Security, int? Jumps,
        double Price, bool Buyout, double? PartsValue, double? DiscountPct, DateTime Expires, DateTime Checked,
        IReadOnlyList<ContractAppraiser.Line> Included, long SystemId = 0, DateTime? SnapshotAt = null)
    {
        public string PickupRisk => Security <= 0 ? "Null-sec pickup" : Security < 0.5 ? "Low-sec pickup" : "High-sec pickup";
    }

    internal sealed record PilotMatches(long PilotId, string Pilot, DateTime? LastSuccess, string State, ContractMatch[] Items,
        DateTime? SnapshotAt = null, string? Coverage = null);

    private static WatchQuery? Query(ComputerConfig config)
        => config is { Enabled: true, Watchers: true, ContractWatch: { Length: > 0 } want }
            ? new(want, config.ContractJumps, config.ContractMinDiscount, config.ContractMaxPrice, config.ContractSource) : null;

    internal PilotMatches[] Matches()
    {
        if (Query(_settings.Current) is not { } query) return [];
        var now = Now;
        return _position.TradingPilots(requireOrdersScope: false).Select(who =>
        {
            var match = _matches.GetValueOrDefault(who.GrantId);
            if (match?.Query != query) return new PilotMatches(who.CharacterId, who.Name, null, "pending", []);
            var state = now - match.Attempted > Cadence.ContractsEvery + Cadence.WatchRound(false) ? "stale" : match.State;
            return new PilotMatches(who.CharacterId, who.Name, match.LastSuccess, state,
                state is "ready" or "partial" ? match.Items.Where(m => m.Expires > now).ToArray() : [], match.SnapshotAt, match.Coverage);
        }).ToArray();
    }

    internal static ContractMatch? FromAlert(Alert alert)
    {
        if (alert.RuleId != "contract.find" || alert.Payload is not { ValueKind: JsonValueKind.Object } payload
            || !payload.TryGetProperty("match", out var match) || match.ValueKind != JsonValueKind.Object) return null;
        return match.Deserialize<ContractMatch>(AlertJournal.LineJson) is { } detail && detail.PilotId == alert.CharacterId ? detail : null;
    }

    private readonly TimeProvider _time;

    /// <summary>The engine's clock (a fake one in replay tests).</summary>
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public ContractWatchFeature(UniverseService universe, CharacterDataService me, SettingsStore settings, AlertBus alerts, IPilotContext pilot,
        PositionFeature position, ILogger<ContractWatchFeature> logger, ContractService? contracts = null, FuzzworkClient? fuzzwork = null, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _universe = universe;
        _me = me;
        _settings = settings;
        _alerts = alerts;
        _pilot = pilot;
        _position = position;
        _logger = logger;
        _contracts = contracts;
        _fuzzwork = fuzzwork;
    }

    public string Name => "contracts";

    public async Task RunAsync(CancellationToken stop)
    {
        await Task.Delay(TimeSpan.FromMinutes(4), _time, stop);
        while (!stop.IsCancellationRequested)
        {
            if (Query(_settings.Current) is { } query)
            {
                var roster = _position.TradingPilots(requireOrdersScope: false);
                var grants = roster.Select(c => c.GrantId).ToHashSet();
                foreach (var grant in _matches.Keys.Where(k => !grants.Contains(k))) _matches.TryRemove(grant, out _);
                foreach (var grant in _seen.Keys.Where(k => !grants.Contains(k)).ToArray()) _seen.Remove(grant);
                var who = roster.MinBy(c => LastAttempt(c, query));
                if (who is not null && Cadence.JobDue(LastAttempt(who, query), Now, Cadence.ContractsEvery))
                    await CheckAsync(who, query, stop);
            }
            await Task.Delay(Cadence.PilotPollSpacing, _time, stop);
        }
    }

    private DateTime LastAttempt(StoredCharacter who, WatchQuery query)
        => _matches.GetValueOrDefault(who.GrantId) is { } previous && previous.Query == query ? previous.Attempted : default;

    private async Task CheckAsync(StoredCharacter who, WatchQuery query, CancellationToken stop)
    {
        if (_contracts is null || _fuzzwork is null || _pilot.Now.Sde is not { } sde) return;
        var now = Now;
        var previous = _matches.GetValueOrDefault(who.GrantId);
        if (previous?.Query != query) { previous = null; _seen.Remove(who.GrantId); }
        try
        {
            var options = new ContractFinder.Options(query.Want, query.Jumps, "jita,amarr", 0, 0,
                query.MaxPrice, false, "jita", 40, IncludeNeedsItems: false);
            var result = await ContractFinder.FindAsync(_contracts, sde, _universe, _me, _fuzzwork,
                options, who.CharacterId.ToString(System.Globalization.CultureInfo.InvariantCulture), stop);
            var checkedAt = Now;
            var snapshotAt = result.SnapshotAt?.UtcDateTime;
            var good = result.Deals.Where(d => Qualifies(d, query.MinDiscount, query.MaxPrice)).ToList();
            var state = result.Complete ? "ready" : "partial";
            _matches[who.GrantId] = new(query, now, result.Complete ? checkedAt : previous?.LastSuccess, state,
                good.Select(d => Describe(d, who.CharacterId, checkedAt, snapshotAt)).ToArray(),
                snapshotAt, $"{result.Known:N0}/{result.Listed:N0}");

            if (!_seen.TryGetValue(who.GrantId, out var seen))
                _seen[who.GrantId] = seen = [];
            var firstCheck = previous is null && (snapshotAt is not null || state == "ready");
            PublishMatches(_alerts, sde, query.Want, good, seen, firstCheck: firstCheck,
                characterId: who.CharacterId, checkedAt: checkedAt, snapshotAt: snapshotAt);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
        {
            _matches[who.GrantId] = new(query, now, previous?.LastSuccess,
                previous?.LastSuccess is null ? "unavailable" : "stale", previous?.Items ?? [], previous?.SnapshotAt, previous?.Coverage);
            _logger.LogDebug(ex, "Contract watch for {Pilot} failed", who.CharacterId);
        }
    }

    private static string MatchName(ContractFinder.Deal deal)
        => deal.Appraisal.Included.MaxBy(l => (l.UnitValue ?? 0) * l.Quantity)!.Name;

    private static bool FullyPriced(ContractFinder.Deal deal)
        => deal.Appraisal.Included.Count > 0 && deal.Appraisal.Included.All(l => l.UnitValue is > 0)
            && deal.Appraisal.Asked.Count == 0;

    internal static bool Qualifies(ContractFinder.Deal deal, double minDiscount, double? maxPrice)
        => deal.Appraisal.Included.Count > 0 && deal.Appraisal.Asked.Count == 0
            && !deal.Appraisal.Warnings.Any(w => w.StartsWith("The title", StringComparison.Ordinal))
            && (deal.Contract.Type != "auction" || deal.Contract.Buyout is > 0)
            && ((FullyPriced(deal) && deal.Appraisal.DiscountPct >= minDiscount)
                || (maxPrice is { } max && deal.Appraisal.Price <= max));

    internal static ContractMatch Describe(ContractFinder.Deal deal, long? characterId, DateTime checkedAt, DateTime? snapshotAt = null)
        => new(deal.ContractId, characterId, MatchName(deal), deal.Location, Sde.Galaxy.RoundSecurity(deal.Security), deal.Jumps,
            deal.Appraisal.Price, deal.Contract.Type == "auction", FullyPriced(deal) ? deal.Appraisal.Value : null,
            FullyPriced(deal) ? deal.Appraisal.DiscountPct : null, deal.Contract.DateExpired, checkedAt, deal.Appraisal.Included, deal.SystemId, snapshotAt);

    internal static void PublishMatches(AlertBus alerts, Sde.SdeLite sde, string watch,
        IEnumerable<ContractFinder.Deal> deals, HashSet<long> seen, bool firstCheck, long? characterId = null, DateTime? checkedAt = null, DateTime? snapshotAt = null)
    {
        var fresh = deals.Where(d => !seen.Contains(d.ContractId)).DistinctBy(d => d.ContractId).ToList();
        if (firstCheck)
        {
            if (fresh.Count > 0 && alerts.Raise(1, "market",
                $"{fresh.Count} matching {(fresh.Count == 1 ? "contract" : "contracts")} for {watch}.",
                $"{fresh.Count} {(fresh.Count == 1 ? "contract matches" : "contracts match")} your watch list.",
                facts: new AlertFacts("contract.first", Subject: watch, Payload: new { Count = fresh.Count }, CharacterId: characterId)) is not null)
                seen.UnionWith(fresh.Select(d => d.ContractId));
            return;
        }

        foreach (var d in fresh.Take(3))
        {
            var match = Describe(d, characterId, checkedAt ?? DateTime.UtcNow, snapshotAt);
            var what = match.Name;
            var where = sde.Systems.GetValueOrDefault(d.SystemId)?.Name ?? d.Location;
            var jumps = d.Jumps is { } j ? $", {j} jump{(j == 1 ? "" : "s")}" : "";
            if (alerts.Raise(1, "market",
                $"Contract: {what} · {Format.Isk(match.Price)} ISK · {d.Location}",
                $"Contract find. {what} in {where}{jumps}.",
                key: $"contract:{d.ContractId}", cooldown: TimeSpan.FromDays(30),
                facts: new AlertFacts("contract.find", null, d.SystemId, what,
                    new { contract_id = d.ContractId, Match = match },
                    characterId)) is not null)
                seen.Add(d.ContractId);
        }
    }
}
