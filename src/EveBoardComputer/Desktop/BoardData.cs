using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Desktop;

/// <summary>Read-only snapshots for the shell. Sample selection belongs to the render harness.</summary>
internal sealed class BoardData(IServiceProvider services, string? sample)
{
    internal readonly BoardComputer Computer = services.GetRequiredService<BoardComputer>();
    internal readonly CharacterRoster Roster = services.GetRequiredService<CharacterRoster>();
    internal T Get<T>() where T : notnull => services.GetRequiredService<T>();
    internal string? Sample { get; } = sample;
    internal bool Demo => Sample is not null;
    internal DateTime Now => Computer.UtcNow;
    internal bool AssistantConnected => Demo ? Sample is "trading-orders-ask" or "trading-buy-ask" or "trading-haul-plan" or "trading-haul-below-floor" or "fights-ask" or "fights-debrief" or "ship-assistant"
        : Get<AssistantActivity>().Clients().Any(c => c.LastUsed is not null);
    internal bool Multibox => Sample is "ship-multibox" or "ship-pilot-picker-open";
    internal IReadOnlyList<StoredCharacter> Pilots => Demo
        ? Sample!.StartsWith("first-run") || Sample == "trading-signed-out" ? [] : BoardSample.Pilots(Now, Multibox)
        : Roster.Current?.Characters ?? [];
    internal StoredCharacter? Pilot => Pilots.FirstOrDefault(p => string.Equals(p.Name, Computer.Config.Character, StringComparison.OrdinalIgnoreCase)) ?? Pilots.FirstOrDefault();

    internal WatchersFeature.PilotDeadlines[] Deadlines => Demo ? BoardSample.Deadlines(Now)
        : Computer.Feature<WatchersFeature>()?.Deadlines() ?? [];
    internal WatchersFeature.TradingInboxPilot[] Orders => Demo ? BoardSample.TradingChecks(Now, Sample == "ship-single-order")
        : Computer.Feature<WatchersFeature>()?.TradingChecks() ?? [];

    internal (int Trading, int Timers) Counts()
    {
        if (Pilots.Count == 0 || !Computer.Summary.Active || Computer.Config is not { Enabled: true, Watchers: true })
            return default;
        var due = Deadlines.SelectMany(p => p.Checks).Where(c => c.State == "ready").SelectMany(c => c.Items)
            .Count(i => i.At is null || i.At <= Now.AddHours(1));
        if (!Demo) due += Computer.Feature<ContractWatchFeature>()?.Matches().Sum(g => g.Items.Count(i => i.Expires > Now)) ?? 0;
        return (Orders.Sum(p => p.Items.Count(i => i.Coverage == "ready")), due);
    }

    private readonly FightReview[]? _fights = sample is null ? null : BoardSample.Fights(services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime);
    internal TrustFeature.EncounterSummary[] Encounters() => _fights is null ? Computer.Feature<TrustFeature>()?.Encounters() ?? []
        : _fights.Select(f => new TrustFeature.EncounterSummary(f.Id, f.PilotId, f.Pilot, f.Ship, f.System, f.At, f.Outcome))
            .OrderByDescending(f => f.At).ToArray();
    internal FightReview? Review(string id) => Demo ? _fights?.FirstOrDefault(f => f.Id == id) : Computer.Feature<TrustFeature>()?.Review(id);
}
