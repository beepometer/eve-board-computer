using System.ComponentModel;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// "Can I win this?" against a player (flight assistant phase D): their likely fits come from
/// their own lost ships of that hull (public killmails carry the whole fit), else from recent
/// losses of the hull by anyone. Each fit runs through the fitting engine against the pilot's
/// current ship, both ways; the verdict is a Monte Carlo win chance with damage applied at the
/// range the faster ship picks, heat, their skills from character age and hit quality, times a
/// bait penalty (see <see cref="DuelService"/>).
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class DuelTools
{
    [McpServerTool(Name = "eve_duel"), Description("Can I win a fight against this player? Takes a pilot name and the hull they fly (from Local, d-scan or the combat log). Their likely fits come from their own lost ships of that hull on zKillboard (else from recent losses of the hull by anyone); each runs through the fitting engine against your current ship, both ways: each side's real damage mix and repairs, tackle (scram/point/web), neuts, speed. The win chance is a Monte Carlo over the candidate fits (their own and newer losses weigh more), heat on or off, their skills from character age, hit quality, and range: each side's damage is applied at the range the faster ship would choose (turret tracking and falloff, missile explosion radius and velocity against signature and speed). A bait penalty comes from their corp's usual gang size on zKillboard, other players already on you and their corp mates in Local. Gives P(win) with a spread, a verdict per fit and overall, and where each side cannot apply damage.")]
    public static Task<string> Duel(
        DogmaService dogma, SdeService sdeService, CharacterDataService me, SearchService search, GameplayService gameplay, ZkillClient zkill,
        [Description("The other pilot's name (optional: without it, recent losses of the hull by anyone are used)")] string? pilot = null,
        [Description("The hull they fly, e.g. 'Comet'")] string ship = "",
        [Description("Fits to compare (default 3)")] int fits = 3,
        [Description("Optional: your character name or ID")] string? character = null,
        [Description("Optional: Local pilot names (one per line or comma-separated): their corp and alliance mates there count toward bait")] string? local = null,
        [Description("Optional: other players already shooting you in this fight")] int others_in_fight = 0,
        [Description("Optional: the weapon their hits show in your combat log, e.g. 'Light Neutron Blaster II': fits carrying it weigh more")] string? their_weapon = null,
        [Description("Optional: the biggest single hit you took from them (combat log damage): rules out fits that cannot hit that hard")] double? top_hit = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var context = new DuelService.Context(
                Math.Max(0, others_in_fight),
                local?.Replace("\r", "").Split(['\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                their_weapon is null && top_hit is null ? null : new DuelModel.Observed(their_weapon, top_hit));
            var r = await DuelService.RunAsync(dogma, sdeService, me, search, gameplay, zkill, pilot, ship, Math.Clamp(fits, 1, 5), character, ct, context);
            return Shape(r);
        });

    /// <summary>eve_duel's answer: the original fields as they were, the win chance, range and bait added.</summary>
    internal static object Shape(DuelService.Result r)
    {
        static double? Secs(double s) => double.IsInfinity(s) || double.IsNaN(s) ? null : Math.Round(s);
        var unknown = r.Fits.SelectMany(f => f.Unknown).ToList();
        return new
        {
            warning = FitInput.Warning(unknown, "stats exclude them"),
            unknown = unknown.Count > 0 ? unknown : null,
            pilot = r.Pilot, ship = r.Ship, verdict = r.Verdict,
            p_win = Math.Round(r.PWin, 3), p_win_low = Math.Round(r.PWinLow, 3), p_win_high = Math.Round(r.PWinHigh, 3), p_win_one_on_one = Math.Round(r.PWinDuel, 3),
            their_skill_multiplier = r.TheirSkill, their_age_days = r.TheirAgeDays,
            bait = r.Bait is { } b ? new
            {
                likely = b.Likely, penalty = b.Penalty, why = b.Why, corp_median_gang = b.MedianGang, corp_kills_sampled = b.KillsSampled,
                others_in_fight = b.OthersInFight, corp_mates_in_local = b.CorpMatesInLocal
            } : null,
            spoken = r.Spoken,
            fits = r.Fits.Select(f => new
            {
                source = f.Source, lost = f.When.ToString("yyyy-MM-dd"), verdict = f.Verdict,
                they_kill_you_s = Secs(f.TheyKillMeS),
                you_kill_them_s = Secs(f.IKillThemS),
                their_dps = Math.Round(f.Them.Dps), their_ehp_vs_you = Math.Round(f.Them.Ehp), their_speed = Math.Round(f.Them.Speed),
                your_dps = Math.Round(f.Me.Dps), your_ehp_vs_them = Math.Round(f.Me.Ehp), your_speed = Math.Round(f.Me.Speed),
                tackle = string.Join(", ", new[] { f.Scram ? "scram" : null, f.Point ? "point" : null, f.Web ? "web" : null, f.Neut ? "neut" : null }.Where(x => x is not null)),
                p_win = f.PWin, weight = Math.Round(f.Weight, 3),
                range = f.Range is { } g ? new
                {
                    you_pick = g.YouControl, km = g.RangeKm, your_best_km = g.YourBestKm, their_best_km = g.TheirBestKm,
                    your_damage_applied_pct = g.YouApplyPct, their_damage_applied_pct = g.TheyApplyPct,
                    your_dps_applied = Math.Round(g.YourDpsApplied), their_dps_applied = Math.Round(g.TheirDpsApplied),
                    notes = g.Notes
                } : null,
                they_kill_you_at_range_s = Secs(f.TheyKillMeAppliedS),
                you_kill_them_at_range_s = Secs(f.IKillThemAppliedS),
                fit = f.Fit,
                unknown = f.Unknown.Count > 0 ? f.Unknown : null,
                resolutions = FitInput.Notes(f.Resolutions)
            }),
            note = "Their skills are assumed all V for the paper numbers (their_dps, they_kill_you_s, you_kill_them_s); the win chance scales them by character age. "
                   + "p_win is a Monte Carlo over the fits (weight), heat on/off, skills, hit quality and who controls range, times the bait penalty; "
                   + "p_win_low/high are the 10th and 90th percentiles across fit and heat scenarios. Drones count 80% inside 60 km; piloting, links and boosters decide the rest."
        };
    }
}
