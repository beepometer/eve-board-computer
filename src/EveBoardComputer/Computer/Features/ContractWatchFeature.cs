using System.Collections.Concurrent;
using EveBoardComputer.Auth;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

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
    private readonly IHttpClientFactory? _httpFactory;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<Guid, MatchCheck> _matches = new();
    private readonly Dictionary<Guid, HashSet<long>> _seen = new();

    private sealed record MatchCheck(WatchQuery Query, DateTime Attempted, DateTime? LastSuccess, string State,
        IReadOnlyList<ContractFinder.Deal> Deals);
    private sealed record WatchQuery(string Want, int Jumps, double MinDiscount, double? MaxPrice);

    internal sealed record ContractMatch(string Name, string Location, double Price, double? DiscountPct, DateTime Expires);
    internal sealed record PilotMatches(long PilotId, string Pilot, DateTime? LastSuccess, string State, ContractMatch[] Items);

    private static WatchQuery? Query(ComputerConfig config)
        => config is { Enabled: true, Watchers: true, ContractWatch: { Length: > 0 } want }
            ? new(want, config.ContractJumps, config.ContractMinDiscount, config.ContractMaxPrice) : null;

    internal PilotMatches[] Matches()
    {
        if (Query(_settings.Current) is not { } query) return [];
        var now = Now;
        return _position.TradingPilots(requireOrdersScope: false).Select(who =>
        {
            var match = _matches.GetValueOrDefault(who.GrantId);
            if (match?.Query != query) return new PilotMatches(who.CharacterId, who.Name, null, "pending", []);
            var stale = now - match.Attempted > Cadence.ContractsEvery + Cadence.WatchRound(false);
            return new PilotMatches(who.CharacterId, who.Name, match.LastSuccess, stale ? "stale" : match.State,
                stale ? [] : match.Deals.Where(d => d.Contract.DateExpired > now).Select(d => new ContractMatch(
                    MatchName(d), d.Location, d.Appraisal.Price, d.Appraisal.Unvalued ? null : d.Appraisal.DiscountPct,
                    d.Contract.DateExpired)).ToArray());
        }).ToArray();
    }

    private readonly TimeProvider _time;

    /// <summary>The engine's clock (a fake one in replay tests).</summary>
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public ContractWatchFeature(UniverseService universe, CharacterDataService me, SettingsStore settings, AlertBus alerts, IPilotContext pilot,
        PositionFeature position, ILogger<ContractWatchFeature> logger, ContractService? contracts = null, IHttpClientFactory? httpFactory = null, TimeProvider? time = null)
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
        _httpFactory = httpFactory;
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
        if (_contracts is null || _httpFactory is null || _pilot.Now.Sde is not { } sde) return;
        var now = Now;
        var previous = _matches.GetValueOrDefault(who.GrantId);
        if (previous?.Query != query) { previous = null; _seen.Remove(who.GrantId); }
        try
        {
            var options = new ContractFinder.Options(query.Want, query.Jumps, "jita,amarr", 0, 0,
                query.MaxPrice, false, "jita", 40, TimeSpan.FromMinutes(3));
            var result = await ContractFinder.FindAsync(_contracts, sde, _universe, _me, _httpFactory,
                options, who.CharacterId.ToString(System.Globalization.CultureInfo.InvariantCulture), stop);
            var good = result.Deals.Where(d => d.Appraisal.Included.Count > 0
                && !d.Appraisal.Warnings.Any(w => w.StartsWith("You must also") || w.StartsWith("The title"))
                && ((!d.Appraisal.Unvalued && d.Appraisal.DiscountPct >= query.MinDiscount)
                    || (query.MaxPrice is { } max && d.Appraisal.Price <= max))).ToList();
            _matches[who.GrantId] = new(query, now, result.Complete ? Now : previous?.LastSuccess,
                result.Complete ? "ready" : "partial", good);

            if (!_seen.TryGetValue(who.GrantId, out var seen))
                _seen[who.GrantId] = seen = [];
            PublishMatches(_alerts, sde, query.Want, good.Where(d => !d.Appraisal.Unvalued), seen,
                firstCheck: previous is null && result.Complete, who.CharacterId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
        {
            _matches[who.GrantId] = new(query, now, previous?.LastSuccess,
                previous?.LastSuccess is null ? "unavailable" : "stale", []);
            _logger.LogDebug(ex, "Contract watch for {Pilot} failed", who.CharacterId);
        }
    }

    private static string MatchName(ContractFinder.Deal deal)
        => deal.Appraisal.Included.MaxBy(l => (l.UnitValue ?? 0) * l.Quantity)!.Name;

    internal static void PublishMatches(AlertBus alerts, Sde.SdeLite sde, string watch,
        IEnumerable<ContractFinder.Deal> deals, HashSet<long> seen, bool firstCheck, long? characterId = null)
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
            var what = MatchName(d);
            var where = sde.Systems.GetValueOrDefault(d.SystemId)?.Name ?? d.Location;
            var jumps = d.Jumps is { } j ? $", {j} jump{(j == 1 ? "" : "s")}" : "";
            if (alerts.Raise(1, "market",
                $"Contract: {what}{(d.Appraisal.Included.Count > 1 ? $" + {d.Appraisal.Included.Count - 1} more" : "")} for {ContractAppraiser.Isk(d.Appraisal.Price)} in {d.Location} ({d.Appraisal.DiscountPct:0}% under parts{jumps}). Contract {d.ContractId}.",
                $"Contract find. {what} in {where}, {d.Appraisal.DiscountPct:0} percent under market{jumps}.",
                key: $"contract:{d.ContractId}", cooldown: TimeSpan.FromDays(30),
                facts: new AlertFacts("contract.find", null, d.SystemId, what,
                    new { contract_id = d.ContractId, price = d.Appraisal.Price, discount_pct = Math.Round(d.Appraisal.DiscountPct, 1), jumps = d.Jumps },
                    characterId)) is not null)
                seen.Add(d.ContractId);
        }
    }
}
