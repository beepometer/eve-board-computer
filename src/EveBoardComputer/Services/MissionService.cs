using EveBoardComputer.Computer;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;
using EveBoardComputer.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Services;

/// <summary>
/// Plans a mission (waves from the EVE University wiki, NPC stats from the static data, the pilot's
/// fit) and arms the flight assistant with it, so the engine calls each wave as it comes. One path
/// for the phone page (<c>/api/mission</c>) and Claude's <c>eve_mission_plan</c>: in the engine host
/// the engine is local; in Claude's process it is reached over the engine channel.
/// </summary>
public sealed class MissionService(IHttpClientFactory httpFactory, DogmaService dogma, SdeService sde, CharacterDataService me, IServiceProvider services)
{
    /// <param name="Analysis">The plan as eve_mission_plan reports it.</param>
    /// <param name="Armed">Whether the engine took the plan.</param>
    /// <param name="Problem">Why it did not (no engine reachable, ...).</param>
    public sealed record Result(MissionTools.Plan Plan, object Analysis, bool? Armed, string? Problem);

    /// <summary>Plan the mission and arm the engine's fight with it (when an engine is reachable).</summary>
    public async Task<Result> ArmAsync(string name, int level, string? faction, string? character, CancellationToken ct)
    {
        var who = me.ResolveCharacter(character);
        var plan = await MissionTools.FetchAsync(httpFactory, name, level, faction, ct);
        var analysis = await MissionTools.AnalyzeAsync(plan, dogma, sde, me, who, ct, services.GetService(typeof(Sde.NpcCatalogStore)) as Sde.NpcCatalogStore);
        var (armed, problem) = await TryArmAsync(plan.Title, Waves(plan), ct, who.CharacterId);
        return new Result(plan, analysis, armed, problem);
    }

    /// <summary>Forget the armed mission.</summary>
    public async Task<bool> ClearAsync(CancellationToken ct) => (await TryArmAsync("", null, ct)).Armed == true;

    /// <summary>
    /// The engine's view of a plan: per wave its title, the trigger's names, what spawns, and the expected
    /// count per name (each name a row can be gets the row's count) for the wave call's paper damage.
    /// </summary>
    public static List<FightState.MissionWave> Waves(MissionTools.Plan plan)
        => plan.Waves.Select(w => new FightState.MissionWave(w.Title,
            w.Rows.FirstOrDefault(r => r.Trigger is not null) is { } trig ? string.Join("|", MissionTools.Variants(trig.Name)) : null,
            string.Join(", ", w.Rows.Select(r => $"{r.CountText} {r.Name}")))
        {
            Counts = w.Rows.Where(r => r.Expected.HasValue)
                .SelectMany(r => MissionTools.Variants(r.Name).Select(v => (Name: v, Count: r.Expected!.Value)))
                .GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Sum(x => x.Count), StringComparer.OrdinalIgnoreCase)
        }).ToList();

    internal async Task<(bool? Armed, string? Problem)> TryArmAsync(string title, List<FightState.MissionWave>? waves, CancellationToken ct, long? characterId = null)
    {
        if (services.GetService<IBoardComputerView>() is not { } view)
            return (false, "no board computer in this process");
        try
        {
            await view.FightMissionAsync(title, waves, ct, characterId);
            return (true, null);
        }
        catch (EngineOutcomeUncertainException ex)
        {
            return (null, ex.Message);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or IOException or TimeoutException or ArgumentException)
        {
            // Planning still worked: the pilot gets the plan, only the live calls are missing
            return (false, ex.Message);
        }
    }
}
