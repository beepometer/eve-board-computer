using System.ComponentModel;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class DuelTools
{
    [McpServerTool(Name = "eve_duel"), Description("Compare the current fit with recent loss fits for a hull.")]
    public static Task<string> Duel(
        DogmaService dogma, SdeService sdeService, CharacterDataService me, SearchService search, GameplayService gameplay, ZkillClient zkill,
        [Description("The other pilot's name (optional: without it, recent losses of the hull by anyone are used)")] string? pilot = null,
        [Description("The hull they fly, e.g. 'Comet'")] string ship = "",
        [Description("Fits to compare (default 3)")] int fits = 3,
        [Description("Optional: your character name or ID")] string? character = null,
        [Description("Optional: Local pilot names (one per line or comma-separated): counts their corp and alliance mates")] string? local = null,
        [Description("Optional: other players already shooting you in this fight")] int others_in_fight = 0,
        [Description("Optional: the weapon their hits show in your combat log, e.g. 'Light Neutron Blaster II': fits carrying it rank higher")] string? their_weapon = null,
        [Description("Optional: the biggest single hit you took from them (combat log damage): deprioritizes fits that cannot hit that hard")] double? top_hit = null,
        CancellationToken ct = default,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            var page = new ReferencePage(new { tool = "eve_duel", pilot, ship, fits, pilotId = who.CharacterId,
                local, others_in_fight, their_weapon, top_hit, detail }, limit, cursor, ct);
            var context = new DuelService.Context(
                Math.Max(0, others_in_fight),
                local?.Replace("\r", "").Split(['\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                their_weapon is null && top_hit is null ? null : new DuelModel.Observed(their_weapon, top_hit));
            var r = await DuelService.RunAsync(dogma, sdeService, me, search, gameplay, zkill, pilot, ship, Math.Clamp(fits, 1, 5), who.CharacterId.ToString(System.Globalization.CultureInfo.InvariantCulture), ct, context);
            return Project(r, page, detail);
        }, cancellationToken: ct);

    internal static object Project(DuelService.Result result, ReferencePage page, string? detail)
        => ToolProjection.Decision(Shape(result), page, detail, "fits", 5,
            preview: ["/unknown", "/assumptions"],
            projectRow: (row, path) => ToolProjection.Summary(row, ["/tackle", "/unknown"], ["/fit"], rowPath: path));

    internal static object Shape(DuelService.Result r)
    {
        static double? Secs(double s) => double.IsInfinity(s) || double.IsNaN(s) ? null : Math.Round(s);
        var unknown = r.Fits.SelectMany(f => f.Unknown).ToList();
        return new
        {
            warning = FitInput.Warning(unknown, "stats exclude them"),
            unknown = unknown.Count > 0 ? unknown : null,
            pilot = r.Pilot, ship = r.Ship, sampled_fits = r.Fits.Count,
            their_range_skill_multiplier = r.TheirSkill ?? 0.95, their_age_days = r.TheirAgeDays,
            nearby = r.Nearby is { } n ? new
            {
                corp_median_attackers = n.CorpMedianAttackers, corp_kills_sampled = n.CorpKillsSampled,
                others_in_fight = n.OthersInFight, corp_mates_in_local = n.CorpMatesInLocal
            } : null,
            fits = r.Fits.Select(f => new
            {
                source = f.Source, lost = f.When.ToString("yyyy-MM-dd"),
                they_kill_you_s = Secs(f.TheyKillMeS),
                you_kill_them_s = Secs(f.IKillThemS),
                their_dps = Math.Round(f.Them.Dps), their_ehp_vs_you = Math.Round(f.Them.Ehp), their_speed = Math.Round(f.Them.Speed),
                your_dps = Math.Round(f.Me.Dps), your_ehp_vs_them = Math.Round(f.Me.Ehp), your_speed = Math.Round(f.Me.Speed),
                their_repair_ehp_s = Math.Round(f.Them.RepairEhp), your_repair_ehp_s = Math.Round(f.Me.RepairEhp),
                tackle = new[] { f.Scram ? "scram" : null, f.Point ? "point" : null, f.Web ? "web" : null }.OfType<string>(),
                neutralizer = f.Neut,
                range = f.Range is { } g ? new
                {
                    faster_fit = g.YouControl ? "yours" : "theirs", km = g.RangeKm,
                    your_damage_applied_pct = g.YouApplyPct, their_damage_applied_pct = g.TheyApplyPct,
                    your_dps_applied = Math.Round(g.YourDpsApplied), their_dps_applied = Math.Round(g.TheirDpsApplied),
                    your_preferred = new { km = g.YourBestKm, your_dps = Math.Round(g.YourDpsAtYourBest), their_dps = Math.Round(g.TheirDpsAtYourBest) },
                    their_preferred = new { km = g.TheirBestKm, your_dps = Math.Round(g.YourDpsAtTheirBest), their_dps = Math.Round(g.TheirDpsAtTheirBest) }
                } : null,
                they_kill_you_at_range_s = Secs(f.TheyKillMeAppliedS),
                you_kill_them_at_range_s = Secs(f.IKillThemAppliedS),
                fit = f.Fit,
                unknown = f.Unknown.Count > 0 ? f.Unknown : null,
                resolutions = FitInput.Notes(f.Resolutions)
            }),
            assumptions = "Paper stats use all-V opponent skills. Range estimates scale their stats using character age and use the faster fit’s modeled preferred range. Tank times assume constant repairs and cold modules. Neutralizer drain, disengagement and fleet effects are outside the tank model. Drones apply 80% through 60 km. A missing tank time means the modeled damage cannot break that tank."
        };
    }
}
