using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;
using EveBoardComputer.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Services;

/// <summary>Look up a wiki mission variant, preview its triggers, and track it for the followed pilot.</summary>
public sealed class MissionService(IHttpClientFactory httpFactory, DogmaService dogma, SdeService sde, CharacterDataService me, IServiceProvider services)
{
    private const string WikiApi = "https://wiki.eveuniversity.org/api.php";

    internal async Task<List<string>> FindAsync(string name, int level, string? faction, CancellationToken ct)
        => (await FindPlansAsync(name, level, faction, ct)).Select(p => p.Page).ToList();

    internal async Task<List<(string Page, MissionTools.Plan Plan)>> FindPlansAsync(
        string name, int level, string? faction, CancellationToken ct)
    {
        name = name.Trim();
        if (name.Length == 0) throw new ArgumentException("Enter a mission name.", nameof(name));
        using var http = ThirdPartyHttp.Create(httpFactory);
        using var doc = JsonDocument.Parse(await http.GetStringAsync(
            $"{WikiApi}?action=opensearch&search={Uri.EscapeDataString(name)}&limit=50&format=json", ct));
        var candidates = doc.RootElement[1].EnumerateArray().Select(t => t.GetString()).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var matches = new List<(string Page, MissionTools.Plan Plan)>();
        var resolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var title in candidates)
        {
            // The title can rule out a level. An unlabelled page needs its mission tables and metadata checked.
            if (level > 0 && title.Contains("(Level ", StringComparison.OrdinalIgnoreCase) &&
                !title.Contains($"(Level {level})", StringComparison.OrdinalIgnoreCase)) continue;
            var plan = await ReadPlanAsync(http, title, ct);
            if (PlanProblem(plan, level, faction) is null && resolved.Add(plan!.Url))
                matches.Add((title, LabelVariant(plan!)));
        }
        return matches;
    }

    internal async Task<MissionTools.Plan> PreviewAsync(string title, int level, string? faction, CancellationToken ct)
    {
        using var http = ThirdPartyHttp.Create(httpFactory);
        var plan = await ReadPlanAsync(http, title, ct);
        if (PlanProblem(plan, level, faction) is { } problem) throw new ArgumentException(problem);
        return LabelVariant(plan!);
    }

    private static async Task<MissionTools.Plan?> ReadPlanAsync(HttpClient http, string title, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await http.GetStringAsync($"{WikiApi}?action=parse&page={Uri.EscapeDataString(title)}&prop=wikitext&redirects=1&format=json&formatversion=2", ct));
        if (!doc.RootElement.TryGetProperty("parse", out var page))
        {
            if (doc.RootElement.TryGetProperty("error", out var error) &&
                error.TryGetProperty("code", out var code) && code.GetString() == "missingtitle") return null;
            throw new HttpRequestException("EVE University could not return the mission page.");
        }
        return MissionTools.Parse(page.GetProperty("title").GetString()!, page.GetProperty("wikitext").GetString() ?? "");
    }

    private static string? PlanProblem(MissionTools.Plan? plan, int level, string? faction)
    {
        if (plan is null) return "Mission page unavailable.";
        if (plan.Waves.Count == 0) return "No NPC tables.";
        if (level > 0 && (plan.Level is { } actual ? actual != level
            : !plan.Title.Contains($"(Level {level})", StringComparison.OrdinalIgnoreCase)))
            return "Mission level does not match.";
        if (!string.IsNullOrWhiteSpace(faction) && !plan.Title.Contains(faction.Trim(), StringComparison.OrdinalIgnoreCase)
            && plan.Faction?.Contains(faction.Trim(), StringComparison.OrdinalIgnoreCase) != true)
            return "Mission faction does not match.";
        return null;
    }

    private static MissionTools.Plan LabelVariant(MissionTools.Plan plan)
    {
        var variant = plan.Title;
        if (plan.Faction is { } confirmedFaction && !variant.Contains(confirmedFaction, StringComparison.OrdinalIgnoreCase))
            variant += $" ({confirmedFaction})";
        if (plan.Level is { } confirmedLevel && !variant.Contains($"(Level {confirmedLevel})", StringComparison.OrdinalIgnoreCase))
            variant += $" (Level {confirmedLevel})";
        return plan with { Title = variant };
    }

    internal async Task<object> AnalyzeAsync(string name, int level, string? faction, string? character, CancellationToken ct)
    {
        var candidates = await FindPlansAsync(name, level, faction, ct);
        var plan = candidates.FirstOrDefault(t => t.Page.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)).Plan
            ?? (candidates.Count == 1 ? candidates[0].Plan : null);
        if (plan is null)
        {
            if (candidates.Count == 0) return new { status = "not_found" };
            return new
            {
                status = "choose_variant",
                variants = candidates.Take(8).Select(p => new { name = p.Page, p.Plan.Level, p.Plan.Faction }),
                omitted = Math.Max(0, candidates.Count - 8)
            };
        }
        var who = me.ResolveCharacter(character);
        return await MissionTools.AnalyzeAsync(plan, dogma, sde, me, who, ct, services.GetService<NpcCatalogStore>());
    }

    public static List<FightState.MissionWave> Waves(MissionTools.Plan plan)
        => plan.Waves.Select(w =>
        {
            var triggers = w.Rows.Where(r => r.Trigger is not null).Take(2).ToList();
            var trigger = triggers.Count == 1 ? triggers[0] : null;
            return new FightState.MissionWave(w.Title,
                trigger is null ? null : string.Join("|", MissionTools.Variants(trigger.Name)),
                string.Join(", ", w.Rows.Select(r => $"{r.CountText} {r.Name}")))
            {
                Pocket = w.Pocket,
                TriggerEffect = trigger?.Trigger,
                Counts = w.Rows.Where(r => r.Expected.HasValue && r.CountQualifier is null)
                    .SelectMany(r => MissionTools.Variants(r.Name).Select(v => (Name: v, Count: r.Expected!.Value)))
                    .GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Sum(x => x.Count), StringComparer.OrdinalIgnoreCase)
            };
        }).ToList();

    internal async Task<(bool? Armed, string? Problem)> TryArmAsync(string title, List<FightState.MissionWave>? waves, CancellationToken ct, long characterId)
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
            return (false, ex.Message);
        }
    }
}
