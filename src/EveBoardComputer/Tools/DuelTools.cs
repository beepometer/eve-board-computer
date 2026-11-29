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
/// current ship, both ways: time to kill each other with the other's damage mix, tackle, neuts,
/// speed. Paper numbers: range, tracking, heat and piloting decide the rest.
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class DuelTools
{
    [McpServerTool(Name = "eve_duel"), Description("Can I win a fight against this player? Takes a pilot name and the hull they fly (from Local, d-scan or the combat log). Their likely fits come from their own lost ships of that hull on zKillboard (else from recent losses of the hull by anyone); each runs through the fitting engine against your current ship, both ways: time to kill each other with each side's real damage mix and repairs, tackle (scram/point/web), neuts, speed. Gives a verdict per fit and overall. Paper numbers: range, tracking, overheating and piloting decide the rest.")]
    public static Task<string> Duel(
        DogmaService dogma, SdeService sdeService, CharacterDataService me, SearchService search, GameplayService gameplay, ZkillClient zkill,
        [Description("The other pilot's name (optional: without it, recent losses of the hull by anyone are used)")] string? pilot = null,
        [Description("The hull they fly, e.g. 'Comet'")] string ship = "",
        [Description("Fits to compare (default 3)")] int fits = 3,
        [Description("Optional: your character name or ID")] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var r = await DuelService.RunAsync(dogma, sdeService, me, search, gameplay, zkill, pilot, ship, Math.Clamp(fits, 1, 5), character, ct);
            return new
            {
                pilot = r.Pilot, ship = r.Ship, verdict = r.Verdict,
                fits = r.Fits.Select(f => new
                {
                    source = f.Source, lost = f.When.ToString("yyyy-MM-dd"), verdict = f.Verdict,
                    they_kill_you_s = double.IsInfinity(f.TheyKillMeS) ? (double?)null : Math.Round(f.TheyKillMeS),
                    you_kill_them_s = double.IsInfinity(f.IKillThemS) ? (double?)null : Math.Round(f.IKillThemS),
                    their_dps = Math.Round(f.Them.Dps), their_ehp_vs_you = Math.Round(f.Them.Ehp), their_speed = Math.Round(f.Them.Speed),
                    your_dps = Math.Round(f.Me.Dps), your_ehp_vs_them = Math.Round(f.Me.Ehp), your_speed = Math.Round(f.Me.Speed),
                    tackle = string.Join(", ", new[] { f.Scram ? "scram" : null, f.Point ? "point" : null, f.Web ? "web" : null, f.Neut ? "neut" : null }.Where(x => x is not null)),
                    fit = f.Fit
                }),
                note = "Their skills are assumed all V (the worst case for you); damage is on paper, before range, tracking and heat."
            };
        });

}
