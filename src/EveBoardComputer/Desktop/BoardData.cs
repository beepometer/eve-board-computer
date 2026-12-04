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
    internal bool VoiceCommandsAvailable => services.GetService<Func<IVoiceCommands>>() is not null;
    private readonly IClipboardWatch? _sampleWatch = sample == "scans-clipboard-watch" ? new BoardSample.ClipboardWatcher() : null;
    internal IClipboardWatch? ClipboardWatch => _sampleWatch ?? services.GetService<IClipboardWatch>();
    internal string? Sample { get; } = sample;
    internal bool Demo => Sample is not null;
    internal DateTime Now => Computer.UtcNow;
    internal bool AssistantConnected => Demo ? Sample is "trading-order-receipt" or "trading-orders-ask" or "trading-buy-ask" or "trading-haul-plan" or "trading-haul-below-floor" or "fights-ask" or "fights-debrief" or "ship-assistant" or "scans-ask"
        : Get<AssistantActivity>().Clients().Any(c => c.LastUsed is not null);
    internal bool Multibox => Sample is "ship-multibox" or "ship-pilot-picker-open" or "route-multibox";
    internal IReadOnlyList<StoredCharacter> Pilots => Demo
        ? Sample!.StartsWith("first-run", StringComparison.Ordinal) || Sample is "trading-signed-out" or "route-public"
            || BoardSample.SettingsSignedOut(Sample) ? [] : BoardSample.Pilots(Now, Multibox, BoardSample.LimitedAccess(Sample))
        : Roster.Current?.Characters ?? [];
    internal StoredCharacter? Pilot => Pilots.FirstOrDefault(p => string.Equals(p.Name, Computer.Config.Character, StringComparison.OrdinalIgnoreCase)) ?? Pilots.FirstOrDefault();

    private bool FullInbox => Sample is "timers-inbox" or "timers-limited-access" or "timers-contract" or "timers-contract-partial" or "timers-contract-expired";
    internal bool BoardEnabled => Computer.Config.Enabled;
    internal bool ChecksEnabled => Computer.Config.Watchers;
    private bool Checking => BoardEnabled && ChecksEnabled;

    internal WatchersFeature.PilotDeadlines[] Deadlines => Demo ? Checking ? BoardSample.Deadlines(Now, FullInbox, BoardSample.LimitedAccess(Sample)) : []
        : Computer.Feature<WatchersFeature>()?.Deadlines() ?? [];
    internal WatchersFeature.TradingInboxPilot[] Orders => Demo
        ? !Checking ? [] : Sample!.StartsWith("timers", StringComparison.Ordinal) ? BoardSample.TimerOrders(Now)
            : BoardSample.TradingChecks(Now, Sample == "ship-single-order")
        : Computer.Feature<WatchersFeature>()?.TradingChecks() ?? [];

    internal ContractWatchFeature.PilotMatches[] WatchMatches => Demo ? FullInbox && Checking ? BoardSample.WatchMatches(Now) : []
        : Computer.Feature<ContractWatchFeature>()?.Matches() ?? [];

    internal (int Trading, int Timers) Counts()
    {
        if (Pilots.Count == 0 || !Computer.Summary.Active || !Checking)
            return default;
        var due = Deadlines.SelectMany(p => p.Checks).Where(c => c.State == "ready").SelectMany(c => c.Items)
            .Count(i => i.At is null || i.At <= Now.AddHours(1));
        due += WatchMatches.Sum(g => g.Items.Count(i => i.Expires > Now));
        return (Orders.Sum(p => p.Items.Count(i => i.Coverage == "ready")), due);
    }

    private readonly FightReview[]? _fights = sample is null ? null : BoardSample.FightHistory(services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime, sample);
    internal TrustFeature.EncounterSummary[] Encounters() => _fights is null ? Computer.Feature<TrustFeature>()?.Encounters() ?? []
        : _fights.Select(f => new TrustFeature.EncounterSummary(f.Id, f.PilotId, f.Pilot, f.Ship, f.System, f.At, f.Outcome))
            .OrderByDescending(f => f.At).ToArray();
    internal FightReview? Review(string id) => Demo ? _fights?.FirstOrDefault(f => f.Id == id) : Computer.Feature<TrustFeature>()?.Review(id);
}
