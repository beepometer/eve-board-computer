using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.WebUi;

namespace EveBoardComputer.Desktop;

internal static partial class BoardSample
{
    internal sealed class ClipboardWatcher : IClipboardWatch
    {
        public bool Enabled { get; set; } = true;
        public Task<string?> AnalyzeAsync(Action refresh, CancellationToken stop) => Task.FromResult<string?>(null);
    }

    internal static string PrimaryEncounterId { get; } = WebUiDemo.LoadDemo()["fight"]!["Id"]!.GetValue<string>();

    internal static readonly Guid FightQuestionId = new("16700000-0000-0000-0000-000000000002");

    internal static FightReview[] Fights(DateTime now) =>
    [
        WebUiDemo.Detail<FightReview>("fight", now),
        WebUiDemo.Detail<FightReview>("fight-partial", now.AddMinutes(-18)) with { System = "Vard" },
        WebUiDemo.Detail<FightReview>("loss", now)
    ];

    internal static FightReview[] FightHistory(DateTime now, string? sample)
    {
        if (sample == "fights-empty") return [];
        var encounters = Fights(now);
        if (sample != "fights-scroll") return encounters;
        var loss = encounters[^1];
        return [.. encounters,
            loss with { Id = "fight-dal", System = "Dal", At = loss.At.AddHours(-1) },
            loss with { Id = "fight-siseide", System = "Siseide", At = loss.At.AddHours(-2) }];
    }

    internal static List<ScanMemory.ScanResult> Scans(DateTime now) => WebUiDemo.ScanDetails(now);

    internal static ContractWatchFeature.ContractMatch Contract(DateTime now, bool partial = false) =>
        WebUiDemo.Detail<ContractWatchFeature.ContractMatch>(partial ? "contract-partial" : "contract", now);

    internal static ContractWatchFeature.PilotMatches[] WatchMatches(DateTime now) =>
    [
        new(1, "Demo Pilot", now.AddMinutes(-10), "ready", [Contract(now)]),
        new(2, "Demo Trader", null, "partial", [Contract(now, partial: true)])
    ];

    internal static Alert LossEvent(DateTime now) => WebUiDemo.Detail<Alert>("loss-event", now);

    internal static Alert[] TimerHistory(DateTime now)
    {
        var match = Contract(now);
        return
        [
            Camp(now),
            new Alert(match.Checked, 1, "market", $"{match.Name} · {Format.Isk(match.Price)} ISK · Amarr", RuleId: "contract.find",
                Payload: System.Text.Json.JsonSerializer.SerializeToElement(new { contract_id = match.ContractId, match }, AlertJournal.LineJson))
                { CharacterId = match.PilotId },
            LossEvent(now)
        ];
    }

    internal static WatchersFeature.TradingInboxPilot[] TimerOrders(DateTime now) =>
        TradingChecks(new DateTimeOffset(now.AddSeconds(1)));
}
