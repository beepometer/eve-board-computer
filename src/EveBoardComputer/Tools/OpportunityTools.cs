using System.ComponentModel;
using EveBoardComputer.Esi;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// "Where is money paid this week for what my ship can do?": CCP's Military Campaigns
/// (objectives with ISK/LP/standing per contribution) and the player Freelance Jobs board,
/// ranked for a solo pilot. Both are public ESI feeds added in 2025-2026.
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class OpportunityTools
{
    private const string CharacterParam = "Optional: character name or ID (needed only when several are logged in)";

    [McpServerTool(Name = "eve_opportunities"), Description("Where ISK, LP and standings are being paid right now: CCP's active Military Campaign objectives (what counts, ISK/LP per contribution, the per-pilot cap, progress and estimated time left) and the player Freelance Jobs board (job type, reward left, reward per contribution, per-pilot cap, age limits — jobs your character is too old/young for are dropped). Ranked by what one pilot can earn; filter with 'fit' ('solo PvE', 'exploration', 'mining', 'industry/trade', 'PvP / faction warfare', 'fleet support').")]
    public static Task<string> Opportunities(
        EsiClient esi,
        CharacterDataService me,
        SdeTables tables,
        [Description("campaigns | freelance | all (default)")] string kind = "all",
        [Description("Only this kind of work: 'solo PvE', 'exploration', 'mining', 'industry/trade', 'PvP / faction warfare', 'fleet support' (default: all)")] string? fit = null,
        [Description("Results per list (default 10)")] int top = 10,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var k = kind.Trim().ToLowerInvariant();
            if (k is not ("all" or "campaigns" or "freelance"))
                throw new ArgumentException("kind must be campaigns, freelance or all.", nameof(kind));
            fit = OpportunityService.ParseFit(fit);
            top = Math.Clamp(top, 1, 30);
            var pilot = await OpportunityService.PilotAsync(esi, me, character, ct);
            var campaigns = k is "all" or "campaigns" ? await OpportunityService.CampaignsAsync(esi, tables, fit, pilot.EmpireFaction, ct) : [];
            var freelance = k is "all" or "freelance" ? await OpportunityService.FreelanceAsync(esi, fit, pilot.AgeDays, ct) : null;
            return new
            {
                campaigns = campaigns.OrderByDescending(r => r.Value).Take(top).Select(r => r.Row).ToList(),
                freelance = freelance?.Rows.OrderByDescending(r => r.Value).Take(top).Select(r => r.Row).ToList(),
                freelance_coverage = freelance is null ? null : new
                {
                    listings_complete = freelance.ListingsComplete,
                    pages_read = freelance.PagesRead,
                    jobs_observed = freelance.Observed,
                    candidates = freelance.Candidates,
                    details_checked = freelance.Checked,
                    details_failed = freelance.Failed,
                    complete = freelance.ListingsComplete && freelance.Checked == freelance.Candidates
                },
                notes = new[]
                {
                    "Campaign rewards are per contribution interval; max_per_pilot is the most one pilot can earn from that objective.",
                    "Freelance rewards are paid by the job's creator as you contribute; claim them in game.",
                    "Your own campaign contributions need the esi.activity.char:read permission (not requested yet)."
                }
            };
        });
}
