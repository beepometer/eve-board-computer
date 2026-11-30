using EveBoardComputer.Sde;

namespace EveBoardComputer.Computer;

internal sealed record GateReport(string System, string Gate, int Jumps, string Side, string Kind,
    DateTime? At, DateTime? Observed, string Source, string Coverage, string Evidence,
    string? Elsewhere = null, DateTime? ElsewhereAt = null, int? QuietMinutes = null)
{
    internal const int KillWindowMinutes = 60;
    internal static readonly string KillWindow = $"Kills · {KillWindowMinutes} min";

    internal static GateReport FromCamp(ThreatField.Camp camp, RouteWatch.Leg leg, SdeLite sde,
        string coverage, DateTime? checkedThrough)
    {
        var quiet = checkedThrough - camp.LastKill;
        return new(sde.Systems[leg.System].Name, sde.GateName(camp.GateId)!, leg.Jumps,
            leg.Side(sde, camp.GateId)!, camp.Probability >= 0.7 ? "likely_camp" :
                camp.Probability >= 0.5 ? "possible_camp" : "gate_kill",
            camp.LastKill, camp.Received, "zKill", coverage, camp.Reasons,
            camp.Elsewhere is { } id ? sde.Systems.GetValueOrDefault(id)?.Name : null,
            camp.ElsewhereAt, camp.ObservedKills >= 2 && quiet is { TotalMinutes: >= 10 } span ? (int)span.TotalMinutes : null);
    }

    internal static ThreatField.Attacker Attacker(SdeLite sde, long? id, long? corp, long? alliance, long? ship, long? weapon)
        => new(id, corp, alliance, Type(sde, ship)?.GroupId, Type(sde, ship)?.Name, Type(sde, weapon)?.GroupId == 72);

    internal static SdeType? Type(SdeLite sde, long? id) => id is { } type ? sde.Types.GetValueOrDefault(type) : null;
}
