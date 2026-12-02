using System.Collections.Concurrent;
using System.Threading.Channels;
using EveBoardComputer.Auth;
using EveBoardComputer.Esi;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

/// <summary>
/// The undock briefing. Spoken when the pilot undocks (at most every 20 minutes), three short
/// sentences at most: training, money since yesterday, and the best-paying work for a solo pilot
/// right now. The system report for the undock system is spoken separately (first).
/// </summary>
public sealed class BriefingFeature : IBoardFeature
{
    private readonly EveSsoService _sso;
    private readonly CharacterDataService _me;
    private readonly HistoryStore _history;
    private readonly AlertBus _alerts;
    private readonly IPilotContext _pilot;
    private readonly SdeTables? _tables;
    private readonly ILogger _logger;
    private readonly Channel<long> _undocks = Channel.CreateBounded<long>(new BoundedChannelOptions(4) { FullMode = BoundedChannelFullMode.DropOldest });
    private DateTime _lastBriefing = DateTime.MinValue;
    private readonly record struct OpportunityKey(long? CharacterId);

    private sealed class CachedOpportunity
    {
        public readonly SemaphoreSlim Gate = new(1);
        public DateTime FreshUntil;
        public OpportunityService.Opportunity? Best;
    }

    private readonly ConcurrentDictionary<OpportunityKey, CachedOpportunity> _opportunities = new();

    private readonly TimeProvider _time;

    /// <summary>The engine's clock (a fake one in replay tests).</summary>
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public BriefingFeature(EveSsoService sso, CharacterDataService me, HistoryStore history, AlertBus alerts, IPilotContext pilot,
        ILogger<BriefingFeature> logger, SdeTables? tables = null, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _sso = sso;
        _me = me;
        _history = history;
        _alerts = alerts;
        _pilot = pilot;
        _logger = logger;
        _tables = tables;
    }

    public string Name => "briefing";

    /// <summary>The followed pilot undocked (from the game log): brief them, unless they were briefed in the last 20 minutes.</summary>
    public void Undocked(long characterId) => _undocks.Writer.TryWrite(characterId);

    public async Task RunAsync(CancellationToken stop)
    {
        await foreach (var characterId in _undocks.Reader.ReadAllAsync(stop))
            await UndockBriefing(characterId, stop);
    }

    internal async Task UndockBriefing(long characterId, CancellationToken stop)
    {
        if (Now - _lastBriefing < TimeSpan.FromMinutes(20))
            return;
        _lastBriefing = Now;
        try
        {
            var lines = await BriefingLinesAsync(characterId, stop);
            if (lines.Count > 0)
                _alerts.Raise(1, "briefing", "Undock briefing: " + string.Join(" ", lines), string.Join(" ", lines), facts: new AlertFacts("briefing.undock", Payload: new { character_id = characterId }));
        }
        catch (Exception ex) when (ex is EsiApiException or SsoException or NotLoggedInException or HttpRequestException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "Undock briefing failed");
        }
    }

    /// <summary>The briefing sentences (also used by the MCP sitrep via <see cref="BriefingAsync"/>).</summary>
    internal async Task<List<string>> BriefingLinesAsync(long characterId, CancellationToken stop)
    {
        var lines = new List<string>();
        var who = _sso.Characters.FirstOrDefault(c => c.CharacterId == characterId);

        // Training: only worth a word when it needs attention
        if (who is not null)
        {
            var queue = await _me.GetAsync<List<SkillQueueEntry>>(who, "skillqueue", stop) ?? [];
            var end = queue.Select(q => q.FinishDate).OfType<DateTime>().DefaultIfEmpty().Max();
            var now = Now;
            if (queue.Count == 0 || end != default && end <= now)
                lines.Add("Your skill queue is empty.");
            else if (end != default && end - now < TimeSpan.FromHours(24))
            {
                var hours = Math.Max(1, (int)(end - now).TotalHours);
                lines.Add($"Skill queue ends in {hours} {(hours == 1 ? "hour" : "hours")}.");
            }
        }

        // Money: change since about a day ago, from the history snapshots
        var snaps = _history.Snapshots(characterId, Now.AddDays(-2)).Where(s => s.Wallet is not null).ToList();
        if (snaps.Count >= 2)
        {
            var now = snaps[^1];
            var dayAgo = snaps.LastOrDefault(s => s.Time <= now.Time.AddHours(-20)) ?? snaps[0];
            var delta = now.Wallet!.Value - dayAgo.Wallet!.Value;
            if (Math.Abs(delta) >= 1_000_000)
                lines.Add($"Wallet {(delta > 0 ? "up" : "down")} {PilotSession.Millions(Math.Abs(delta))} since yesterday.");
        }

        // Work: the best-paying campaign objective or freelance job for a solo pilot (cached 30 min)
        if (_tables is { } tables && await BestOpportunityAsync(tables, who?.CharacterId, stop) is { MaxIsk: >= 1_000_000 } best)
            lines.Add($"Best paying solo work: {best.Summary}.");
        return lines;
    }

    private async Task<OpportunityService.Opportunity?> BestOpportunityAsync(SdeTables tables, long? characterId, CancellationToken stop)
    {
        var cached = _opportunities.GetOrAdd(new OpportunityKey(characterId), static _ => new CachedOpportunity());
        await cached.Gate.WaitAsync(stop);
        try
        {
            if (Now >= cached.FreshUntil)
            {
                cached.Best = await OpportunityService.BestForSoloAsync(_me.Client, tables, characterId, stop);
                cached.FreshUntil = Now.AddMinutes(30);
            }
            return cached.Best;
        }
        finally { cached.Gate.Release(); }
    }

    /// <summary>For tools: the briefing for the followed (or given) character.</summary>
    public async Task<List<string>> BriefingAsync(long? characterId, CancellationToken stop)
    {
        var id = characterId ?? _pilot.Now.Who?.CharacterId ?? _sso.Characters.FirstOrDefault()?.CharacterId;
        return id is { } c ? await BriefingLinesAsync(c, stop) : ["No character is logged in."];
    }
}
