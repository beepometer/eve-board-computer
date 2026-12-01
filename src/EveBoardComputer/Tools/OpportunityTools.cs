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

    [McpServerTool(Name = "eve_opportunities"), Description("Rank active military campaign objectives and public freelance jobs by pilot rewards.")]
    public static Task<string> Opportunities(
        EsiClient esi,
        CharacterDataService me,
        SdeTables tables,
        [Description("campaigns | freelance | all (default)")] string kind = "all",
        [Description("Only this kind of work: 'solo PvE', 'exploration', 'mining', 'industry/trade', 'PvP / faction warfare', 'fleet support' (default: all)")] string? fit = null,
        [Description(CharacterParam)] string? character = null,
        CancellationToken ct = default,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var k = kind.Trim().ToLowerInvariant();
            if (k is not ("all" or "campaigns" or "freelance"))
                throw new ArgumentException("kind must be campaigns, freelance or all.", nameof(kind));
            fit = OpportunityService.ParseFit(fit);
            var pilot = await OpportunityService.PilotAsync(esi, me, character, ct);
            var page = new ReferencePage(new { tool = "eve_opportunities", k, fit, pilot.CharacterId, detail }, limit, cursor, ct);
            var campaigns = k is "all" or "campaigns" ? await OpportunityService.CampaignsAsync(esi, tables, fit, pilot.EmpireFaction, ct) : null;
            var freelance = k is "all" or "freelance" ? await OpportunityService.FreelanceAsync(esi, fit, pilot.AgeDays, ct) : null;
            var jobs = freelance is { PagesRead: > 0 }
                ? freelance.Rows.OrderByDescending(r => r.Value).ThenBy(r => r.Brief.Title, StringComparer.Ordinal).ToArray()
                : null;
            return ToolProjection.Decision(new
            {
                campaigns = campaigns?.Rows.OrderByDescending(r => r.Value).ThenBy(r => r.Brief.Title, StringComparer.Ordinal).Select(r => r.Row),
                campaign_coverage = k == "freelance" ? null : new
                {
                    listings_available = campaigns is not null,
                    active_campaigns = campaigns?.Active,
                    details_read = campaigns?.DetailsRead
                },
                freelance = jobs?.Select(r => r.Row),
                best_freelance = k == "all" && jobs is { Length: > 0 }
                    ? new { title = jobs[0].Brief.Title, isk = jobs[0].Brief.MaxIsk, fit = jobs[0].Brief.Fit }
                    : null,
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
            }, page, detail, k == "freelance" ? "freelance" : "campaigns",
                5, untrusted: true, preview: ["/notes"],
                projectRow: (row, path) => ToolProjection.Summary(row, rowPath: path));
        }, cancellationToken: ct);
}
