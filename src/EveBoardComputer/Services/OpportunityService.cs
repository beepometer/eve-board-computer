using System.Text.Json;
using EveBoardComputer.Esi;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services;

/// <summary>
/// "Where is money paid this week for what my ship can do?": CCP's Military Campaigns
/// (objectives with ISK/LP/standing per contribution) and the player Freelance Jobs board,
/// ranked for a solo pilot. Shared by eve_opportunities and the undock briefing.
/// </summary>
public static class OpportunityService
{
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

    /// <summary>The single best solo-PvE opportunity right now (for briefings), or null.</summary>
    public static async Task<Opportunity?> BestForSoloAsync(EsiClient esi, SdeTables tables, long? characterId, CancellationToken ct)
    {
        var pilot = await EligibilityAsync(esi, characterId, ct);
        var campaigns = await CampaignsAsync(esi, tables, "solo PvE", pilot.EmpireFaction, ct);
        var freelance = await FreelanceAsync(esi, "solo PvE", pilot.AgeDays, ct);
        return (campaigns?.Rows ?? []).Concat(freelance.Rows).OrderByDescending(r => r.Value).Select(r => r.Brief).FirstOrDefault();
    }

    /// <summary>The pilot's age (freelance age limits) and home empire (campaigns of their own empire first).</summary>
    internal static async Task<(int? AgeDays, long? EmpireFaction, long? CharacterId)> PilotAsync(EsiClient esi, CharacterDataService me, string? character, CancellationToken ct)
    {
        long characterId;
        try
        {
            characterId = me.ResolveCharacter(character).CharacterId;
        }
        catch (NotLoggedInException)
        {
            return (null, null, null); // not logged in: no filters
        }
        var eligibility = await EligibilityAsync(esi, characterId, ct);
        return (eligibility.AgeDays, eligibility.EmpireFaction, characterId);
    }

    private static async Task<(int? AgeDays, long? EmpireFaction)> EligibilityAsync(EsiClient esi, long? characterId, CancellationToken ct)
    {
        if (characterId is null) return (null, null);
        var info = await esi.GetAsync<CharacterPublicInfo>($"/characters/{characterId}/", ct);
        if (info is null) return (null, null);
        long? empire = info.RaceId switch { 1 => 500001, 2 => 500002, 4 => 500003, 8 => 500004, _ => null };
        return ((int)(DateTime.UtcNow - info.Birthday).TotalDays, empire);
    }

    // ---- military campaigns ----

    internal sealed record CampaignScan(List<(double Value, object Row, Opportunity Brief)> Rows, int Active, int DetailsRead);

    internal static async Task<CampaignScan?> CampaignsAsync(EsiClient esi, SdeTables tables, string? fit, long? empireFaction, CancellationToken ct)
    {
        var rows = new List<(double, object, Opportunity)>();
        var list = await esi.GetAsync<JsonElement>("/military-campaigns", ct);
        if (list.ValueKind != JsonValueKind.Object || !list.TryGetProperty("campaigns", out var cs) || cs.ValueKind != JsonValueKind.Array)
            return null;
        var active = cs.EnumerateArray().Where(c => c.GetProperty("state").GetString() == "Active")
            .OrderBy(c => c.GetProperty("id").GetString(), StringComparer.Ordinal).ToList();
        if (active.Count == 0)
            return new(rows, 0, 0);
        var defs = tables.Rows("militaryCampaignObjectives").ToDictionary(o => o.GetProperty("_key").GetString()!, o => o);
        var campaignDefs = tables.Rows("militaryCampaigns").ToDictionary(c => c.GetProperty("_key").GetString()!, c => c);
        var titles = campaignDefs.ToDictionary(kv => kv.Key, kv => SdeTables.Text(kv.Value, "title") ?? "Campaign");
        long? IssuerFaction(string campaignId) => campaignDefs.TryGetValue(campaignId, out var c) && c.TryGetProperty("issuer", out var i) ? SdeTables.Long(i, "factionID") : null;

        var detailsRead = 0;
        foreach (var campaign in active)
        {
            var id = campaign.GetProperty("id").GetString()!;
            var objectives = await esi.GetAsync<JsonElement>($"/military-campaigns/{id}/objectives", ct);
            if (objectives.ValueKind != JsonValueKind.Object || !objectives.TryGetProperty("objectives", out var objs)
                || objs.ValueKind != JsonValueKind.Array) continue;
            detailsRead++;
            foreach (var o in objs.EnumerateArray().Where(o => o.GetProperty("state").GetString() == "Active")
                .OrderBy(o => o.GetProperty("id").GetString(), StringComparer.Ordinal))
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
                    campaign_id = id,
                    objective_id = o.GetProperty("id").GetString(),
                    campaign = campaignTitle,
                    your_empire = ownEmpire ? true : (bool?)null,
                    objective = title,
                    what_counts = Plain(SdeTables.Text(def, "subtitle")),
                    fit = fits,
                    career = SdeTables.Text(def, "careerPath"),
                    reward_per_contribution = new { isk = Format.IskAmount(iskPer), lp = lpPer, every = interval },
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
        return new(rows, active.Count, detailsRead);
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

    internal static string? ParseFit(string? fit)
    {
        if (fit is null) return null;
        return new[] { "solo PvE", "exploration", "mining", "industry/trade", "PvP / faction warfare", "fleet support" }
            .FirstOrDefault(value => value.Equals(fit.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("Unknown fit filter.", nameof(fit));
    }

    internal sealed record FreelanceScan(List<(double Value, object Row, Opportunity Brief)> Rows,
        int PagesRead, bool ListingsComplete, int Observed, int Candidates, int Checked, int Failed);

    internal static async Task<FreelanceScan> FreelanceAsync(EsiClient esi, string? fit, int? ageDays, CancellationToken ct)
    {
        var jobs = new List<JsonElement>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? after = null;
        var pagesRead = 0;
        var listingsComplete = false;
        for (var page = 0; page < 5; page++)
        {
            var path = after is null ? "/freelance-jobs" : $"/freelance-jobs?after={Uri.EscapeDataString(after)}";
            var list = await CharacterDataService.TryReadAsync(() => esi.GetAsync<JsonElement>(path, ct), ct);
            if (list.ValueKind != JsonValueKind.Object || !list.TryGetProperty("freelance_jobs", out var js)
                || js.ValueKind != JsonValueKind.Array) break;
            var batch = js.EnumerateArray().ToList();
            pagesRead++;
            jobs.AddRange(batch);
            var next = list.TryGetProperty("cursor", out var c) && c.ValueKind == JsonValueKind.Object
                && c.TryGetProperty("after", out var a) ? a.GetString() : null;
            if (batch.Count == 0 || next is null)
            {
                listingsComplete = true;
                break;
            }
            if (!cursors.Add(next)) break;
            after = next;
        }

        jobs = jobs.DistinctBy(j => j.GetProperty("id").GetString()).ToList();
        static double Remaining(JsonElement j) => j.TryGetProperty("reward", out var r) ? SdeTables.Double(r, "remaining") ?? 0 : 0;
        var candidates = jobs.Where(j => j.GetProperty("state").GetString() == "Active" && Remaining(j) > 0)
            .OrderByDescending(Remaining).ThenBy(j => j.GetProperty("id").GetString(), StringComparer.Ordinal).ToList();
        var checkedJobs = 0;
        var failures = 0;

        var rows = new List<(double, object, Opportunity)>();
        foreach (var j in candidates.Take(40))
        {
            var jobId = j.GetProperty("id").GetString();
            var d = await CharacterDataService.TryReadAsync(() => esi.GetAsync<JsonElement>($"/freelance-jobs/{jobId}", ct), ct);
            if (d.ValueKind != JsonValueKind.Object || !d.TryGetProperty("configuration", out var cfg)
                || cfg.ValueKind != JsonValueKind.Object || !cfg.TryGetProperty("method", out var methodValue)
                || methodValue.GetString() is not { Length: > 0 } method)
            {
                failures++;
                continue;
            }
            checkedJobs++;
            if (d.TryGetProperty("state", out var state) && state.GetString() != "Active") continue;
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
                job_id = jobId,
                name,
                type = method,
                fit = fits,
                description = hasDetails ? Plain(SdeTables.Text(det, "description")) : null,
                reward_remaining = Math.Round(remaining),
                reward_per_contribution = Format.IskAmount(per),
                per_pilot_limit = cap,
                max_for_you = Math.Round(pilotMax),
                progress = j.TryGetProperty("progress", out var pr) ? $"{Format.Number(SdeTables.Double(pr, "current") ?? 0)} / {Format.Number(SdeTables.Double(pr, "desired") ?? 0)}" : null,
                expires = hasDetails && det.TryGetProperty("expires", out var ex) ? ex.GetString() : null,
                age_limit_days = maxAge,
                creator = hasDetails && det.TryGetProperty("creator", out var cr) && cr.TryGetProperty("corporation", out var corp) ? corp.GetProperty("name").GetString() : null
            }, new Opportunity("freelance", name, fits, pilotMax, $"freelance job {name}, up to {PilotIsk(pilotMax)}")));
        }
        return new(rows, pagesRead, listingsComplete, jobs.Count, candidates.Count, checkedJobs, failures);
    }
}
