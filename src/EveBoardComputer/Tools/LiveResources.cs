using System.ComponentModel;
using System.Text.Json;
using EveBoardComputer.Computer;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>Live board-computer state as MCP resources: readable by the client without a tool call.</summary>
[McpServerResourceType]
public static class LiveResources
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    private static readonly JsonSerializerOptions JournalJson = new() { WriteIndented = false, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    [McpServerResource(UriTemplate = "eve://pilot/now", Name = "pilot_now", MimeType = "application/json"),
     Description("Where the pilot is and what they are doing right now (from the game log): docked or in space, system, autopilot, combat, the running session.")]
    public static async Task<string> PilotNow(IBoardComputerView computer, CancellationToken ct)
    {
        try
        {
            var p = await computer.PilotAsync(ct);
            var r = p.Session;
            return JsonSerializer.Serialize(new
            {
                character = p.Character,
                where = p.Where,
                system = p.System,
                station = p.Station,
                autopilot = p.Autopilot,
                in_combat = p.InCombat,
                session = r is null ? null : new { r.Start, bounty_isk = Math.Round(r.BountyIsk), isk_per_hour = Format.IskAmount(r.IskPerHour), r.DamageTaken, r.DamageDealt, r.Jumps }
            }, Json);
        }
        catch (InvalidOperationException ex)
        {
            return JsonSerializer.Serialize(new { error = ex.Message }, Json);
        }
    }

    [McpServerResource(UriTemplate = "eve://alerts/recent", Name = "alerts_recent", MimeType = "application/json"),
     Description("The board computer's last 30 alerts from its event journal (kills nearby, intel, tackle, jump reports, watchers, session reports), each with the rule that fired, its confidence, system, subject and numbers.")]
    public static async Task<string> RecentAlerts(IBoardComputerView computer, CancellationToken ct)
    {
        try
        {
            // The engine's event journal: the text plus the rule that fired and its facts
            return JsonSerializer.Serialize((await computer.RecentAsync(30, ct)).Select(a => new
            {
                a.Time, a.Priority, a.Kind, a.Text, a.Url, rule = a.RuleId, confidence = a.Confidence, system_id = a.SystemId,
                subject = a.Subject, payload = a.Payload, spoken = a.Spoken
            }), JournalJson);
        }
        catch (InvalidOperationException ex)
        {
            return JsonSerializer.Serialize(new { error = ex.Message }, Json);
        }
    }
}
