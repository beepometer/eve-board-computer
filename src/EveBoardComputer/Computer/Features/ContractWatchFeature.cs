using EveBoardComputer.Auth;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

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
    private sealed record MatchCheck(long PilotId, ComputerConfig Config, DateTime At, bool Complete, List<ContractFinder.Deal> Deals);
    private volatile MatchCheck? _matches;

    internal object? PhoneMatches(long? pilotId)
    {
        var config = _settings.Current;
        if (string.IsNullOrWhiteSpace(config.ContractWatch)) return null;
        var match = _matches is { } m && m.PilotId == pilotId && m.Config.ContractWatch == config.ContractWatch
            && m.Config.ContractJumps == config.ContractJumps && m.Config.ContractMinDiscount == config.ContractMinDiscount
            && m.Config.ContractMaxPrice == config.ContractMaxPrice ? m : null;
        return new
        {
            Want = config.ContractWatch, Checked = match?.At, Partial = match?.Complete == false,
            Items = match?.Deals.Where(d => d.Contract.DateExpired > Now).Select(d => new
            {
                Name = MatchName(d), d.Location, d.Appraisal.Price, d.Appraisal.DiscountPct, Expires = d.Contract.DateExpired
            }).ToList()
        };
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
            var good = r.Deals.Where(d => d.Appraisal.Warnings.Count(w => w.StartsWith("You must also") || w.StartsWith("The title")) == 0
                    && (d.Appraisal.DiscountPct >= config.ContractMinDiscount || (config.ContractMaxPrice is { } max && d.Appraisal.Price <= max)))
                .ToList();
            _matches = new MatchCheck(who.CharacterId, config, Now, r.Complete, good);
            PublishMatches(_alerts, sde, config.ContractWatch, good, _seen, firstCheck: !_primed, who.CharacterId);
            _primed = true;
        }
        catch (Exception ex) when (ex is Esi.EsiApiException or HttpRequestException or ArgumentException or System.Text.Json.JsonException or TaskCanceledException)
        {
            _logger.LogDebug(ex, "Contract watch failed");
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
