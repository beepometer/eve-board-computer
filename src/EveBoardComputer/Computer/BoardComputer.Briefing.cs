using EveBoardComputer.Auth;
using EveBoardComputer.Esi;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

/// <summary>
/// Board computer: the undock briefing. Spoken when the pilot undocks (at most every 20 minutes),
/// three short sentences at most: training, money since yesterday, and the best-paying work for a
/// solo pilot right now. The system report for the undock system is spoken separately.
/// </summary>
public sealed partial class BoardComputer
{
    private DateTime _lastBriefing = DateTime.MinValue;
    private (DateTime At, OpportunityTools.Opportunity? Best) _bestOpportunity = (DateTime.MinValue, null);

    private async Task UndockBriefing(long characterId, CancellationToken stop)
    {
        if (DateTime.UtcNow - _lastBriefing < TimeSpan.FromMinutes(20))
            return;
        _lastBriefing = DateTime.UtcNow;
        try
        {
            var lines = await BriefingLinesAsync(characterId, stop);
            if (lines.Count > 0)
                Raise(1, "briefing", "Undock briefing: " + string.Join(" ", lines), string.Join(" ", lines));
        }
        catch (Exception ex) when (ex is EsiApiException or SsoException or HttpRequestException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "Undock briefing failed");
        }
    }

    /// <summary>The briefing sentences (also used by Claude's sitrep via <see cref="BriefingAsync"/>).</summary>
    internal async Task<List<string>> BriefingLinesAsync(long characterId, CancellationToken stop)
    {
        var lines = new List<string>();
        var who = _sso.Characters.FirstOrDefault(c => c.CharacterId == characterId);

        // Training: only worth a word when it needs attention
        if (who is not null)
        {
            var queue = await _me.GetAsync<List<SkillQueueEntry>>(who, "skillqueue", stop) ?? [];
            var end = queue.Select(q => q.FinishDate).OfType<DateTime>().DefaultIfEmpty().Max();
            if (queue.Count == 0)
                lines.Add("Your skill queue is empty.");
            else if (end != default && end - DateTime.UtcNow < TimeSpan.FromHours(24))
                lines.Add($"Skill queue ends in {Math.Max(1, (int)(end - DateTime.UtcNow).TotalHours)} hours.");
        }

        // Money: change since about a day ago, from the history snapshots
        var snaps = _history.Snapshots(characterId, DateTime.UtcNow.AddDays(-2)).Where(s => s.Wallet is not null).ToList();
        if (snaps.Count >= 2)
        {
            var now = snaps[^1];
            var dayAgo = snaps.LastOrDefault(s => s.Time <= now.Time.AddHours(-20)) ?? snaps[0];
            var delta = now.Wallet!.Value - dayAgo.Wallet!.Value;
            if (Math.Abs(delta) >= 1_000_000)
                lines.Add($"Wallet {(delta > 0 ? "up" : "down")} {PilotSession.Millions(Math.Abs(delta))} since yesterday.");
        }

        // Work: the best-paying campaign objective or freelance job for a solo pilot (cached 30 min)
        if (_tables is not null)
        {
            if (DateTime.UtcNow - _bestOpportunity.At > TimeSpan.FromMinutes(30))
                _bestOpportunity = (DateTime.UtcNow, await OpportunityTools.BestForSoloAsync(_me.Client, _me, _tables, characterId, stop));
            if (_bestOpportunity.Best is { } best && best.MaxIsk >= 1_000_000)
                lines.Add($"Best paying solo work: {best.Summary}.");
        }
        return lines;
    }

    /// <summary>For tools: the briefing for the followed (or given) character.</summary>
    public async Task<List<string>> BriefingAsync(long? characterId, CancellationToken stop)
    {
        var id = characterId ?? _who?.CharacterId ?? _sso.Characters.FirstOrDefault()?.CharacterId;
        return id is { } c ? await BriefingLinesAsync(c, stop) : ["No character is logged in."];
    }
}
