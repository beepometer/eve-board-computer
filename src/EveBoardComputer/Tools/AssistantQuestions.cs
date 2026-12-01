using System.Globalization;
using System.Reflection;
using ModelContextProtocol.Server;
using EveBoardComputer.Computer;

namespace EveBoardComputer.Tools;

internal sealed record AskQuestion(string Label, string Instruction)
{
    internal string Text(ShareReport share, bool pilot = false, bool ship = false, bool location = false)
        => Instruction + "\n\n" + share.Text(pilot, ship, location);

    internal string Text(ShareReport share, FightShareFields fields) => Instruction + "\n\n" + share.Text(fields);
}

internal sealed record AssistantPrompt(string Name, MethodInfo Method)
{
    public override string ToString() => CultureInfo.CurrentCulture.TextInfo.ToTitleCase(Name.Replace('_', ' '));

    internal string Text(string?[] inputs) => (string)Method.Invoke(null, inputs)!;
}

internal static class AssistantQuestions
{
    internal static IReadOnlyList<AssistantPrompt> Prompts { get; } = typeof(EvePrompts).GetMethods()
        .Where(method => method.GetCustomAttribute<McpServerPromptAttribute>()?.Name is not null)
        .Select(method => new AssistantPrompt(method.GetCustomAttribute<McpServerPromptAttribute>()!.Name!, method))
        .ToArray();

    internal static AskQuestion Fight(Guid shareId) => new("Debrief",
        EvePrompts.PostFight("").TrimEnd()
        + $"\nRead eve_computer (action=fight_share, id={shareId:D}). Follow next_cursor and use summary.evidence_at when saving."
        + $" If the evidence supports a conclusion, save a short fight_debrief with eve_board_save (objectRef={shareId:D}). Use the share ID as the evidence reference. "
        + CatalogueTools.DiscoveryHint);

    internal static AskQuestion Scan(ScanMemory.ScanResult scan) => scan.Previous is { } previous
        ? new("Explain", $"Explain what changed between these two EVE Online {scan.Kind} captures. "
            + "Distinguish observed changes from possible explanations.\n"
            + $"Earlier capture ID: {previous.Id}\nCurrent capture ID: {scan.CaptureId}\n"
            + $"Earlier capture · {ShareReport.Stamp(previous.At)}\n" + string.Join('\n', previous.Lines))
        : new("Copy prompt", $"Review this EVE Online scan. Summarize the copied evidence and flag missing context.\nCapture ID: {scan.CaptureId}");

    internal static AskQuestion Order(long pilotId, long orderId) => new("Check relist", FormattableString.Invariant(
        $"Should I relist EVE order {orderId} for pilot {pilotId}? Use eve_me_orders with view=open, character={pilotId} and orderId={orderId}. Compare depth, observed fills, relist fees and available cost basis. Give one action supported by the evidence.")
        + " " + CatalogueTools.DiscoveryHint);

    internal static AskQuestion Haul(long pilotId, string quoteId, HaulBoardRoute route) => new("Plan", FormattableString.Invariant(
        $"Plan the haul for pilot {pilotId} using quote {quoteId}: {route.Units} units of type {route.TypeId}, {route.From} to {route.To}. Refresh this load with eve_haul_planner (quoteId={quoteId}). Check the route with eve_route_danger (view=risk). If the evidence supports the trip, save a haul_plan with eve_board_save using the refreshed quote_id, evidence_at and haul_route. Ask for my floor price and max spend if needed.")
        + " " + CatalogueTools.DiscoveryHint);
}
