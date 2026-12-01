namespace EveBoardComputer.Computer;

/// <summary>Tank warning keys and factual display of calls saved by older builds.</summary>
internal static class FightCallText
{
    internal static bool IsTankWarning(string? rule)
        => rule is "fight.tank_thinning" or "fight.hull_soon" or "fight.losing" or "fight.leave";

    internal static bool Retired(string? rule) => rule is "fight.kill_order" or "fight.crystal" or "fight.ammo";

    internal static bool Live(string? rule)
        => rule is "fight.under_fire" or "fight.tackle" or "fight.hull_soon" or "fight.capacitor";

    internal static string ReviewText(Alert alert)
        => alert.Delivery is { } cue && Live(alert.RuleId)
            ? cue.Source is { } source ? $"{cue.Title} · {source}" : cue.Title
            : ForDisplay(alert.RuleId, alert.Speech ?? alert.Text);

    internal static string ForDisplay(string? rule, string text) => rule switch
    {
        "fight.leave" => KeepPilot(text, "Hull approaching (estimate)."),
        "fight.losing" => KeepPilot(text, "Tank thinning."),
        "fight.tackled_fading" => CutAfter(text, " Focus "),
        "fight.capacitor" => CutAfter(CutAfter(text, " Pulse the repairer."), " Pulse the rep."),
        "fight.range" => CutAfter(text, " Longer-range ammo, or Sharpshooter mode.").Replace(" Check range.", "", StringComparison.Ordinal),
        "fight.tracking" => CutAfter(text, " Slow down, change orbit, or let them come to you.")
            .Replace(" of your shots miss: tracking.", " of recent shots missed.", StringComparison.Ordinal)
            .Replace(" Tracking.", "", StringComparison.Ordinal),
        "session.report" when text.Contains("Check your tank with eve_fit_stats", StringComparison.Ordinal)
            || text.Contains("their transversal is too high", StringComparison.Ordinal)
            || text.Contains("a tracking problem (tracking computer", StringComparison.Ordinal)
            || text.Contains("the site may be too hard for this fit", StringComparison.Ordinal)
            || text.Contains("no tank pressure worth changing the fit for", StringComparison.Ordinal)
            => CutAfter(text, ". ", includeSeparator: true),
        _ => text
    };

    internal static string? FindingForDisplay(string text)
    {
        if (text.StartsWith("Kill order: ", StringComparison.Ordinal)) return null;
        if (text.StartsWith("Tank fading after a tackle attempt: next time ", StringComparison.Ordinal))
        {
            var start = text.IndexOf(" (", StringComparison.Ordinal);
            var end = text.LastIndexOf(") or keep range.", StringComparison.Ordinal);
            return start >= 0 && end > start + 2 ? $"Tank fading after a tackle attempt from {text[(start + 2)..end]}."
                : "Tank fading after a tackle attempt.";
        }
        if (text.StartsWith("The tank went down to ", StringComparison.Ordinal) && text.Contains(" with no leave call:", StringComparison.Ordinal))
            return CutAfter(text, " with no leave call:") + ".";
        return HistoricalSummary(text)
            .Replace(" Start aligning at the first call.", "", StringComparison.Ordinal)
            .Replace(": load a longer-range crystal before the next pocket.", ".", StringComparison.Ordinal)
            .Replace(": tracking. Slow your orbit or let them come in.", ".", StringComparison.Ordinal)
            .Replace(": pulse the repairer, or fit for longer cap.", " (estimate).", StringComparison.Ordinal);
    }

    internal static AutopsyEvent? HistoricalTimeline(AutopsyEvent moment)
    {
        if (!moment.Text.StartsWith("Call: ", StringComparison.Ordinal)) return moment;
        var text = moment.Text[6..];
        if (text.StartsWith("Primary ", StringComparison.Ordinal)
            || text.StartsWith("Primary: ", StringComparison.Ordinal)
            || text.Contains(" hole. ", StringComparison.Ordinal))
            return null;
        var factual = CutAfter(text, " Focus ");
        factual = CutAfter(factual, " Pulse the rep.")
            .Replace(" Check range.", "", StringComparison.Ordinal)
            .Replace(" Tracking.", "", StringComparison.Ordinal);
        return moment with { Text = "Call: " + HistoricalSummary(factual) };
    }

    internal static string HistoricalSummary(string text) => text
        .Replace("Losing. Plan exit.", "Tank thinning.", StringComparison.Ordinal)
        .Replace("Warp out now.", "Hull approaching (estimate).", StringComparison.Ordinal)
        .Replace("The tank estimate never showed it coming: check the ship profile, pin your HP (\"armor sixty\"), or it was one big volley.",
            "The tank estimate showed no rise in pressure before the loss.", StringComparison.Ordinal);

    private static string KeepPilot(string text, string message)
        => text.IndexOf(" · ", StringComparison.Ordinal) is var split && split >= 0 ? text[..(split + 3)] + message : message;

    private static string CutAfter(string text, string suffix, bool includeSeparator = false)
        => text.IndexOf(suffix, StringComparison.Ordinal) is var split && split >= 0 ? text[..(split + (includeSeparator ? 1 : 0))] : text;
}
