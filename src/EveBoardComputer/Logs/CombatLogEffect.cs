using System.Text.RegularExpressions;

namespace EveBoardComputer.Logs;

internal sealed partial record CombatLogEffect(string Kind, string Source, string Target)
{
    internal bool IsIncoming(string? listener)
        => Target.TrimEnd('!', '.').Equals("you", StringComparison.OrdinalIgnoreCase)
            || listener is not null && string.Equals(Player(Target)?.Name, listener, StringComparison.OrdinalIgnoreCase);

    internal static CombatLogEffect? Parse(string text)
    {
        var line = Effect().Match(text);
        if (!line.Success) return null;
        var endpoints = line.Groups[2].Value;
        var divider = " - to ";
        var split = endpoints.IndexOf(divider, StringComparison.OrdinalIgnoreCase);
        if (split < 0)
        {
            divider = " to ";
            split = endpoints.LastIndexOf(divider, StringComparison.OrdinalIgnoreCase);
        }
        if (split < 0) return null;

        var kind = line.Groups[1].Value.ToLowerInvariant() switch
        {
            "warp scramble attempt" => "scram",
            "warp disruption attempt" => "point",
            "stasis webifier" => "web",
            _ => "neut"
        };
        var target = endpoints[(split + divider.Length)..].Trim();
        if (target.EndsWith(" -", StringComparison.Ordinal)) target = target[..^2].TrimEnd();
        return new(kind, endpoints[..split].Trim(), target);
    }

    internal static (string Name, string Ship)? Player(string text)
    {
        var match = ShipAndPilot().Match(text);
        return match.Success ? (match.Groups[2].Value.Trim(), match.Groups[1].Value.Trim()) : null;
    }

    [GeneratedRegex(@"^(Warp scramble attempt|Warp disruption attempt|Stasis webifier|Energy neutralizer)\s+from\s+(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex Effect();

    // The client puts the ship first and the pilot last, with optional alliance and corporation tags.
    [GeneratedRegex(@"^([^\[\]]+?)\s+\[(?:[^\[\]]+\]\s+\[)*([^\[\]]+)\]$")]
    private static partial Regex ShipAndPilot();
}
