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
    {
        name = name.Trim();
        faction = faction?.Trim();
        using var http = ThirdPartyHttp.Create(httpFactory);
        var prefix = string.IsNullOrEmpty(faction) ? name : $"{name} ({faction}";
        var titles = await SearchAsync(prefix);
        if (titles.Count == 0 && prefix != name)
            titles = await SearchAsync(name);
        return titles.Where(t => level <= 0 || t.Contains($"(Level {level})", StringComparison.OrdinalIgnoreCase)
                || !t.Contains("(Level ", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(t => !string.IsNullOrEmpty(faction) && t.Contains(faction, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(t => level > 0 && t.Contains($"(Level {level})", StringComparison.OrdinalIgnoreCase)).ToList();

        async Task<List<string>> SearchAsync(string search)
        {
            using var doc = JsonDocument.Parse(await http.GetStringAsync($"{WikiApi}?action=opensearch&search={Uri.EscapeDataString(search)}&limit=50&format=json", ct));
            return doc.RootElement[1].EnumerateArray().Select(t => t.GetString()).OfType<string>().ToList();
        }
    }

    internal async Task<MissionTools.Plan> PreviewAsync(string title, int level, string? faction, CancellationToken ct)
    {
        using var http = ThirdPartyHttp.Create(httpFactory);
        using var doc = JsonDocument.Parse(await http.GetStringAsync($"{WikiApi}?action=parse&page={Uri.EscapeDataString(title)}&prop=wikitext&redirects=1&format=json&formatversion=2", ct));
        if (!doc.RootElement.TryGetProperty("parse", out var page))
            throw new ArgumentException("Mission page unavailable.");
        var plan = MissionTools.Parse(page.GetProperty("title").GetString()!, page.GetProperty("wikitext").GetString() ?? "");
        if (plan.Waves.Count == 0) throw new ArgumentException("No NPC tables.");
        if (level > 0 && (plan.Level is { } actual ? actual != level
            : !plan.Title.Contains($"(Level {level})", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Mission level does not match.");
        if (!string.IsNullOrWhiteSpace(faction) && !plan.Title.Contains(faction.Trim(), StringComparison.OrdinalIgnoreCase)
            && plan.Faction?.Contains(faction.Trim(), StringComparison.OrdinalIgnoreCase) != true)
            throw new ArgumentException("Mission faction does not match.");
        var variant = plan.Title;
        if (plan.Faction is { } confirmedFaction && !variant.Contains(confirmedFaction, StringComparison.OrdinalIgnoreCase))
            variant += $" ({confirmedFaction})";
        if (plan.Level is { } confirmedLevel && !variant.Contains($"(Level {confirmedLevel})", StringComparison.OrdinalIgnoreCase))
            variant += $" (Level {confirmedLevel})";
        return plan with { Title = variant };
    }

    internal async Task<object> AnalyzeAsync(string name, int level, string? faction, string? character, CancellationToken ct)
    {
        var who = me.ResolveCharacter(character);
        var candidates = await FindAsync(name, level, faction, ct);
        var title = candidates.FirstOrDefault(t => t.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? (candidates.Count == 1 ? candidates[0] : null);
        if (title is null)
            throw new ArgumentException(candidates.Count == 0 ? "Mission not found."
                : $"Choose a mission variant: {string.Join(", ", candidates.Take(8))}.");
        var plan = await PreviewAsync(title, level, faction, ct);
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
