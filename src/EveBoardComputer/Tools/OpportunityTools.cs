using System.ComponentModel;
using System.Text.Json;
using EveBoardComputer.Esi;
using EveBoardComputer.Models;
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

    /// <summary>
    /// Campaign objectives carry CCP's own career path: Enforcer is PvE combat (including
    /// "kill these NPCs, salvage the loot, hand it in"), Soldier of Fortune is PvP and faction warfare.
    /// </summary>
    internal static string FitOfCampaign(string? career, string method) => method switch
    {
        "RemoteRepairArmorOrShield" => "fleet support",
        _ => career switch
        {
            "enforcer" => "solo PvE",
            "exploration" => "exploration",
            "industrialist" => method == "MineOre" ? "mining" : "industry/trade",
            "soldier-of-fortune" => "PvP / faction warfare",
            _ => Fit(method)
        }
    };

    /// <summary>How a contribution method fits a solo PvE pilot.</summary>
    internal static string Fit(string method) => method switch
    {
        "KillNPC" or "CompleteAgentMission" or "HackSomething" or "DamageShip" => "solo PvE",
        "MineOre" => "mining",
        "Manufacture" or "ItemTraded" or "DeliverItem" => "industry/trade",
        "KillCapsuleer" or "CaptureDefendFWComplex" or "CaptureFWComplex" or "DefendFWComplex" => "PvP / faction warfare",
        "RemoteRepairArmorOrShield" or "BoostShield" or "RepairArmor" => "fleet support",
        _ => "other"
    };

    public sealed record Opportunity(string Source, string Title, string Fit, double MaxIsk, string Summary);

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
            top = Math.Clamp(top, 1, 30);
            var pilot = await PilotAsync(esi, me, character, ct);
            var campaigns = k is "all" or "campaigns" ? await CampaignsAsync(esi, tables, fit, pilot.EmpireFaction, ct) : [];
            var freelance = k is "all" or "freelance" ? await FreelanceAsync(esi, fit, pilot.AgeDays, ct) : [];
            return new
            {
                campaigns = campaigns.OrderByDescending(r => r.Value).Take(top).Select(r => r.Row).ToList(),
                freelance = freelance.OrderByDescending(r => r.Value).Take(top).Select(r => r.Row).ToList(),
                notes = new[]
                {
                    "Campaign rewards are per contribution interval; max_per_pilot is the most one pilot can earn from that objective.",
                    "Freelance rewards are paid by the job's creator as you contribute; claim them in game.",
                    "Your own campaign contributions need the esi.activity.char:read permission (not requested yet)."
                }
            };
        });

    /// <summary>The single best solo-PvE opportunity right now (for briefings), or null.</summary>
    public static async Task<Opportunity?> BestForSoloAsync(EsiClient esi, CharacterDataService me, SdeTables tables, long? characterId, CancellationToken ct)
    {
        var pilot = await PilotAsync(esi, me, characterId?.ToString(), ct);
        var campaigns = await CampaignsAsync(esi, tables, "solo PvE", pilot.EmpireFaction, ct);
        var freelance = await FreelanceAsync(esi, "solo PvE", pilot.AgeDays, ct);
        return campaigns.Concat(freelance).OrderByDescending(r => r.Value).Select(r => r.Brief).FirstOrDefault();
    }

    /// <summary>The pilot's age (freelance age limits) and home empire (campaigns of their own empire first).</summary>
    private static async Task<(int? AgeDays, long? EmpireFaction)> PilotAsync(EsiClient esi, CharacterDataService me, string? character, CancellationToken ct)
    {
        try
        {
            var who = me.ResolveCharacter(character);
            var info = await esi.GetAsync<CharacterPublicInfo>($"/characters/{who.CharacterId}/", ct);
            if (info is null) return (null, null);
            long? empire = info.RaceId switch { 1 => 500001, 2 => 500002, 4 => 500003, 8 => 500004, _ => null };
            return ((int)(DateTime.UtcNow - info.Birthday).TotalDays, empire);
        }
        catch (NotLoggedInException)
        {
            return (null, null); // not logged in: no filters
        }
    }

    // ---- military campaigns ----

    private static async Task<List<(double Value, object Row, Opportunity Brief)>> CampaignsAsync(EsiClient esi, SdeTables tables, string? fit, long? empireFaction, CancellationToken ct)
    {
        var rows = new List<(double, object, Opportunity)>();
        var list = await esi.GetAsync<JsonElement>("/military-campaigns", ct);
        if (list.ValueKind != JsonValueKind.Object || !list.TryGetProperty("campaigns", out var cs))
            return rows;
        var active = cs.EnumerateArray().Where(c => c.GetProperty("state").GetString() == "Active").ToList();
        if (active.Count == 0)
            return rows;
        var defs = tables.Rows("militaryCampaignObjectives").ToDictionary(o => o.GetProperty("_key").GetString()!, o => o);
        var campaignDefs = tables.Rows("militaryCampaigns").ToDictionary(c => c.GetProperty("_key").GetString()!, c => c);
        var titles = campaignDefs.ToDictionary(kv => kv.Key, kv => SdeTables.Text(kv.Value, "title") ?? "Campaign");
        long? IssuerFaction(string campaignId) => campaignDefs.TryGetValue(campaignId, out var c) && c.TryGetProperty("issuer", out var i) ? SdeTables.Long(i, "factionID") : null;

        foreach (var campaign in active)
        {
            var id = campaign.GetProperty("id").GetString()!;
            var objectives = await esi.GetAsync<JsonElement>($"/military-campaigns/{id}/objectives", ct);
            if (objectives.ValueKind != JsonValueKind.Object || !objectives.TryGetProperty("objectives", out var objs)) continue;
            foreach (var o in objs.EnumerateArray().Where(o => o.GetProperty("state").GetString() == "Active"))
            {
                if (!defs.TryGetValue(o.GetProperty("id").GetString()!, out var def)) continue;
                var method = def.GetProperty("contributionMethodConfiguration").GetProperty("name").GetString() ?? "";
                var fits = FitOfCampaign(SdeTables.Text(def, "careerPath"), method);
                if (fit is not null && !fits.Equals(fit, StringComparison.OrdinalIgnoreCase)) continue;

                var target = SdeTables.Double(def, "targetProgress") ?? 0;
                var progress = o.GetProperty("progress").GetDouble();
                var maxPerPilot = SdeTables.Double(def, "maxProgressPerParticipant") ?? 0;
                var (iskPer, lpPer, interval) = Rewards(def);
                string? eta = null;
                if (o.TryGetProperty("started", out var st) && target > progress && progress > 0)
                {
                    var rate = progress / Math.Max((DateTime.UtcNow - st.GetDateTime()).TotalHours, 1);
                    var hours = (target - progress) / rate;
                    eta = hours > 24 * 60 ? "months at the current pace" : hours > 48 ? $"about {hours / 24:0} days at the current pace" : $"about {hours:0} hours at the current pace";
                }
                // A "cap" as large as the whole community target means no practical per-pilot cap
                var capped = maxPerPilot > 0 && maxPerPilot < target && maxPerPilot <= 100_000;
                var pilotIsk = capped ? iskPer * maxPerPilot / interval : 0;
                var pilotLp = capped ? lpPer * maxPerPilot / interval : 0;
                // Rank by what one contribution pays (LP valued at ~1,000 ISK), scaled by the cap when there is one
                var value = (iskPer + lpPer * 1000) / interval * (capped ? Math.Min(maxPerPilot, 1000) : 1000);
                var title = SdeTables.Text(def, "title") ?? "Objective";
                var campaignTitle = titles.GetValueOrDefault(def.TryGetProperty("campaignID", out var cid) ? cid.GetString() ?? "" : "", "Campaign");
                var ownEmpire = empireFaction is not null && IssuerFaction(id) == empireFaction;
                if (ownEmpire) value *= 2; // your own empire's campaign: nearer, and its standings matter to you
                rows.Add((value, new
                {
                    campaign = campaignTitle,
                    your_empire = ownEmpire ? true : (bool?)null,
                    objective = title,
                    what_counts = Plain(SdeTables.Text(def, "subtitle")),
                    fit = fits,
                    career = SdeTables.Text(def, "careerPath"),
                    reward_per_contribution = new { isk = iskPer, lp = lpPer, every = interval },
                    max_per_pilot = capped ? new { contributions = maxPerPilot, isk = Math.Round(pilotIsk), lp = Math.Round(pilotLp) } : null,
                    per_pilot_cap = capped ? null : "none (until the objective completes)",
                    progress_pct = target > 0 ? Math.Round(100 * progress / target, 1) : (double?)null,
                    contributors = o.TryGetProperty("participants", out var p) && p.TryGetProperty("contributors", out var pc) ? pc.GetInt32() : (int?)null,
                    time_left = eta
                }, new Opportunity("campaign", title, fits, value,
                    capped
                        ? $"{campaignTitle}, {title}, up to {PilotIsk(pilotIsk)}{(pilotLp > 0 ? $" and {Format.Number(pilotLp)} LP" : "")}"
                        : $"{campaignTitle}, {title}, {Format.Number(iskPer / interval)} ISK and {Format.Number(lpPer / interval)} LP each")));
            }
        }
        return rows;
    }

    /// <summary>CCP's rich text (font/color/link tags) as plain text.</summary>
    internal static string? Plain(string? text)
    {
        if (text is null) return null;
        var breaks = System.Text.RegularExpressions.Regex.Replace(text, @"<br\s*/?>", "\n", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var plain = System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(breaks, "<[^>]*>", "")).Trim();
        return plain.Length == 0 ? null : plain;
    }

    private static string PilotIsk(double isk) => Format.IskWords(isk);

    private static (double Isk, double Lp, double Interval) Rewards(JsonElement def)
    {
        if (!def.TryGetProperty("rewards", out var r)) return (0, 0, 1);
        double Amount(string kind) => r.TryGetProperty(kind, out var x) ? SdeTables.Double(x, "amountPerInterval") ?? 0 : 0;
        var interval = r.TryGetProperty("isk", out var isk) ? SdeTables.Double(isk, "progressInterval") ?? 1
            : r.TryGetProperty("lp", out var lp) ? SdeTables.Double(lp, "progressInterval") ?? 1 : 1;
        return (Amount("isk"), Amount("lp"), Math.Max(interval, 1));
    }

    // ---- freelance jobs ----

    private static readonly Dictionary<string, string> JobMethodFit = new(StringComparer.OrdinalIgnoreCase)
    {
        ["KillNPC"] = "solo PvE", ["DamageShip"] = "solo PvE", ["MineOre"] = "mining", ["DeliverItem"] = "industry/trade",
        ["ShipInsurance"] = "other", ["KillCapsuleer"] = "PvP / faction warfare", ["CaptureFWComplex"] = "PvP / faction warfare",
        ["DefendFWComplex"] = "PvP / faction warfare", ["BoostShield"] = "fleet support", ["RepairArmor"] = "fleet support"
    };

    private static async Task<List<(double Value, object Row, Opportunity Brief)>> FreelanceAsync(EsiClient esi, string? fit, int? ageDays, CancellationToken ct)
    {
        var jobs = new List<JsonElement>();
        string? after = null;
        for (var page = 0; page < 5; page++)
        {
            var path = after is null ? "/freelance-jobs" : $"/freelance-jobs?after={Uri.EscapeDataString(after)}";
            var list = await esi.GetAsync<JsonElement>(path, ct);
            if (list.ValueKind != JsonValueKind.Object || !list.TryGetProperty("freelance_jobs", out var js)) break;
            var batch = js.EnumerateArray().ToList();
            jobs.AddRange(batch);
            var next = list.TryGetProperty("cursor", out var c) && c.TryGetProperty("after", out var a) ? a.GetString() : null;
            if (batch.Count == 0 || next is null || next == after) break;
            after = next;
        }

        jobs = jobs.GroupBy(j => j.GetProperty("id").GetString()).Select(g => g.First()).ToList(); // pages can overlap
        static double Remaining(JsonElement j) => j.TryGetProperty("reward", out var r) ? SdeTables.Double(r, "remaining") ?? 0 : 0;
        var candidates = jobs.Where(j => j.GetProperty("state").GetString() == "Active" && Remaining(j) > 0)
            .OrderByDescending(Remaining).Take(40).ToList();

        var rows = new List<(double, object, Opportunity)>();
        foreach (var j in candidates)
        {
            JsonElement d;
            try { d = await esi.GetAsync<JsonElement>($"/freelance-jobs/{j.GetProperty("id").GetString()}", ct); }
            catch (EsiApiException) { continue; }
            if (d.ValueKind != JsonValueKind.Object) continue;
            var method = d.TryGetProperty("configuration", out var cfg) && cfg.TryGetProperty("method", out var m) ? m.GetString() ?? "" : "";
            var fits = JobMethodFit.GetValueOrDefault(method, "other");
            if (fit is not null && !fits.Equals(fit, StringComparison.OrdinalIgnoreCase)) continue;

            int? maxAge = null, minAge = null;
            if (d.TryGetProperty("access_and_visibility", out var av) && av.TryGetProperty("restrictions", out var rs))
            {
                maxAge = (int?)SdeTables.Long(rs, "maximum_age");
                minAge = (int?)SdeTables.Long(rs, "minimum_age");
            }
            if (ageDays is { } age && (maxAge is { } mx && age > mx || minAge is { } mn && age < mn)) continue;

            var hasContribution = d.TryGetProperty("contribution", out var con) && con.ValueKind == JsonValueKind.Object;
            var per = hasContribution ? SdeTables.Double(con, "reward_per_contribution") ?? 0 : 0;
            var cap = hasContribution ? SdeTables.Double(con, "contribution_per_participant_limit") : null;
            var remaining = Remaining(j);
            var pilotMax = cap is { } c2 && c2 > 0 ? Math.Min(per * c2, remaining) : remaining;
            var hasDetails = d.TryGetProperty("details", out var det) && det.ValueKind == JsonValueKind.Object;
            var name = j.GetProperty("name").GetString() ?? "Freelance job";
            rows.Add((pilotMax, new
            {
                name,
                type = method,
                fit = fits,
                description = hasDetails ? Plain(SdeTables.Text(det, "description")) : null,
                reward_remaining = Math.Round(remaining),
                reward_per_contribution = per,
                per_pilot_limit = cap,
                max_for_you = Math.Round(pilotMax),
                progress = j.TryGetProperty("progress", out var pr) ? $"{Format.Number(SdeTables.Double(pr, "current") ?? 0)} / {Format.Number(SdeTables.Double(pr, "desired") ?? 0)}" : null,
                expires = hasDetails && det.TryGetProperty("expires", out var ex) ? ex.GetString() : null,
                age_limit_days = maxAge,
                creator = hasDetails && det.TryGetProperty("creator", out var cr) && cr.TryGetProperty("corporation", out var corp) ? corp.GetProperty("name").GetString() : null
            }, new Opportunity("freelance", name, fits, pilotMax, $"freelance job {name}, up to {PilotIsk(pilotMax)}")));
        }
        return rows;
    }
}
