using EveBoardComputer.Auth;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace EveBoardComputer.Computer;

/// <summary>
/// The contract wishlist: new public contracts holding a watched ship or item at a good price, near
/// the pilot or at the hubs. Checked every 30 minutes (when ESI refreshes public contracts) on the
/// watchers' pace, the first time about four minutes after start. The first check reports what is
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
    private readonly EveClientProbe _client;
    private readonly ContractService? _contracts;
    private readonly IHttpClientFactory? _httpFactory;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _wake = new(0);
    private readonly HashSet<long> _seen = [];
    private bool _primed;
    private DateTime _checkedAt = DateTime.MinValue;
    private sealed record MatchCheck(long PilotId, ComputerConfig Config, DateTime At, bool Complete, ContractMatch[] Items);
    private volatile MatchCheck? _matches;

    internal sealed record ContractMatch(long ContractId, long? PilotId, string Name, string Location, double Security, int? Jumps,
        double Price, bool Buyout, double? PartsValue, double? DiscountPct, DateTime Expires, DateTime Checked,
        IReadOnlyList<ContractAppraiser.Line> Included)
    {
        public string PickupRisk => Security <= 0 ? "Null-sec pickup" : Security < 0.5 ? "Low-sec pickup" : "High-sec pickup";
    }

    internal sealed record MatchList(string Want, DateTime? Checked, bool Partial, ContractMatch[]? Items);

    internal MatchList? Matches(long? pilotId)
    {
        var config = _settings.Current;
        if (string.IsNullOrWhiteSpace(config.ContractWatch)) return null;
        var match = CurrentCheck(pilotId, config);
        var now = Now;
        return new(config.ContractWatch, match?.At, match?.Complete == false,
            match?.Items.Where(d => d.Expires > now).ToArray());
    }

    internal ContractMatch? FindMatch(long pilotId, long id)
        => CurrentCheck(pilotId, _settings.Current)?.Items.FirstOrDefault(m => m.ContractId == id);

    private MatchCheck? CurrentCheck(long? pilotId, ComputerConfig config)
        => _matches is { } m && m.PilotId == pilotId && m.Config.ContractWatch == config.ContractWatch
            && m.Config.ContractJumps == config.ContractJumps && m.Config.ContractMinDiscount == config.ContractMinDiscount
            && m.Config.ContractMaxPrice == config.ContractMaxPrice ? m : null;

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
        PositionFeature position, EveClientProbe client, ILogger<ContractWatchFeature> logger, ContractService? contracts = null, IHttpClientFactory? httpFactory = null, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _universe = universe;
        _me = me;
        _settings = settings;
        _alerts = alerts;
        _pilot = pilot;
        _position = position;
        _client = client;
        _logger = logger;
        _contracts = contracts;
        _httpFactory = httpFactory;
        position.CameOnline += () => _wake.Release();
    }

    public string Name => "contracts";

    public async Task RunAsync(CancellationToken stop)
    {
        // The watchers' rhythm: first round after 20 s, the first contract check a round after four minutes
        await Task.Delay(TimeSpan.FromSeconds(20), _time, stop);
        var started = Now;
        while (!stop.IsCancellationRequested)
        {
            var config = _settings.Current;
            var now = Now;
            if (config.Enabled && config.Watchers && _position.PickCharacter() is { } who
                && now - started >= TimeSpan.FromMinutes(4) && Cadence.JobDue(_checkedAt, now, Cadence.ContractsEvery))
            {
                _checkedAt = now;
                await CheckAsync(who, stop);
            }
            await Cadence.WaitOrWake(_wake, Cadence.WatchRound(_pilot.Now.Online || _client.Running(Now)), stop, _time);
        }
    }

    internal async Task CheckAsync(StoredCharacter who, CancellationToken stop)
    {
        var config = _settings.Current;
        if (_contracts is null || _httpFactory is null || _pilot.Now.Sde is not { } sde || string.IsNullOrWhiteSpace(config.ContractWatch)) return;
        try
        {
            var o = new ContractFinder.Options(config.ContractWatch, Math.Clamp(config.ContractJumps, 0, 30), "jita,amarr", 0, 0,
                config.ContractMaxPrice, false, "jita", 40, TimeSpan.FromMinutes(3));
            var r = await ContractFinder.FindAsync(_contracts, sde, _universe, _me, _httpFactory, o, who.Name, stop);
            var checkedAt = Now;
            var good = r.Deals.Where(d => Qualifies(d, config))
                .ToList();
            _matches = new MatchCheck(who.CharacterId, config, checkedAt, r.Complete,
                good.Select(d => Describe(d, who.CharacterId, checkedAt)).ToArray());
            PublishMatches(_alerts, sde, config.ContractWatch, good, _seen, firstCheck: !_primed, who.CharacterId, checkedAt);
            _primed = true;
        }
        catch (Exception ex) when (ex is Esi.EsiApiException or HttpRequestException or ArgumentException or System.Text.Json.JsonException or TaskCanceledException)
        {
            _logger.LogDebug(ex, "Contract watch failed");
        }
    }

    private static string MatchName(ContractFinder.Deal deal)
        => deal.Appraisal.Included.MaxBy(l => (l.UnitValue ?? 0) * l.Quantity)!.Name;

    private static bool FullyPriced(ContractFinder.Deal deal)
        => deal.Appraisal.Included.Count > 0 && deal.Appraisal.Included.All(l => l.UnitValue is > 0)
            && deal.Appraisal.Asked.Count == 0;

    internal static bool Qualifies(ContractFinder.Deal deal, ComputerConfig config)
        => deal.Appraisal.Asked.Count == 0 && !deal.Appraisal.Warnings.Any(w => w.StartsWith("The title", StringComparison.Ordinal))
            && (deal.Contract.Type != "auction" || deal.Contract.Buyout is > 0)
            && ((FullyPriced(deal) && deal.Appraisal.DiscountPct >= config.ContractMinDiscount)
                || (config.ContractMaxPrice is { } max && deal.Appraisal.Price <= max));

    internal static ContractMatch Describe(ContractFinder.Deal deal, long? characterId, DateTime checkedAt)
        => new(deal.ContractId, characterId, MatchName(deal), deal.Location, Math.Round(deal.Security, 1), deal.Jumps,
            deal.Appraisal.Price, deal.Contract.Type == "auction", FullyPriced(deal) ? deal.Appraisal.Value : null,
            FullyPriced(deal) ? deal.Appraisal.DiscountPct : null, deal.Contract.DateExpired, checkedAt, deal.Appraisal.Included);

    internal static void PublishMatches(AlertBus alerts, Sde.SdeLite sde, string watch,
        IEnumerable<ContractFinder.Deal> deals, HashSet<long> seen, bool firstCheck, long? characterId = null, DateTime? checkedAt = null)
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
            var match = Describe(d, characterId, checkedAt ?? DateTime.UtcNow);
            var what = match.Name;
            var where = sde.Systems.GetValueOrDefault(d.SystemId)?.Name ?? d.Location;
            var jumps = d.Jumps is { } j ? $", {j} jump{(j == 1 ? "" : "s")}" : "";
            if (alerts.Raise(1, "market",
                $"Contract: {what} · {ContractAppraiser.Isk(match.Price)} ISK · {d.Location}",
                $"Contract find. {what} in {where}{jumps}.",
                key: $"contract:{d.ContractId}", cooldown: TimeSpan.FromDays(30),
                facts: new AlertFacts("contract.find", null, d.SystemId, what,
                    new { contract_id = d.ContractId, Match = match },
                    characterId)) is not null)
                seen.Add(d.ContractId);
        }
    }
}
