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

    [McpServerResource(UriTemplate = "eve://pilot/now", Name = "pilot_now", MimeType = "application/json"),
     Description("Where the pilot is and what they are doing right now (from the game log): docked or in space, system, autopilot, combat, the running session.")]
    public static string PilotNow(BoardComputer computer)
    {
        var s = computer.Session;
        var now = DateTime.UtcNow;
        return JsonSerializer.Serialize(new
        {
            character = computer.Summary.Character,
            where = s?.State.ToString(),
            system = s?.System ?? computer.Summary.System,
            station = s?.Station,
            autopilot = s?.Autopilot,
            in_combat = s?.InCombat(now),
            session = s?.Current(now) is { } r ? new { r.Start, bounty_isk = Math.Round(r.BountyIsk), isk_per_hour = r.IskPerHour, r.DamageTaken, r.DamageDealt, r.Jumps } : null
        }, Json);
    }

    [McpServerResource(UriTemplate = "eve://alerts/recent", Name = "alerts_recent", MimeType = "application/json"),
     Description("The board computer's last 30 alerts (kills nearby, intel, tackle, jump reports, watchers, session reports).")]
    public static string RecentAlerts(BoardComputer computer)
        => JsonSerializer.Serialize(computer.Recent(30).Select(a => new { a.Time, a.Priority, a.Kind, a.Text, a.Url }), Json);
}
