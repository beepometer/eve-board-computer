using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Modules;
using EveBoardComputer.Services;

namespace EveBoardComputer.Desktop;

internal static partial class BoardSample
{
    internal static readonly DateTime SettingsTime = new(2026, 12, 4, 8, 19, 11, DateTimeKind.Utc);

    internal static bool SettingsSignedOut(string? sample) => sample is "settings-characters-signed-out" or "settings-characters-keychain"
        or "settings-diagnostics-no-logs" or "settings-diagnostics-downloading" or "settings-diagnostics-retry" or "settings-diagnostics-ready";

    internal static StoredCharacter[] SettingsCharacters(string? sample, DateTime now) =>
        SettingsSignedOut(sample) || sample == "trading-signed-out" || sample?.StartsWith("first-run", StringComparison.Ordinal) == true ? [] :
        [.. Pilots(now).Select(p => p with { Scopes = [TradingOrderService.OrdersScope] }),
            new(3, "Demo Scout", "", SsoOptions.DefaultScopes.ToList(), now)];

    internal static ComputerConfig SettingsAlerts(string? sample)
        => sample is "settings-alerts-ntfy" or "settings-alerts-muted" or "settings-alerts-enabled"
            ? new() { Voice = true, PushUrl = "https://ntfy.sh/demo", PushEvents = AwayAlerts.Deadlines | AwayAlerts.Gate }
            : new() { Voice = sample is "settings-voice" or "settings-voice-open", VoiceCommands = sample == "settings-alerts-voice-commands" };

    internal static string[] SettingsPhones(string? sample) =>
        sample is "settings-alerts-paired" or "settings-alerts-enabled" or "settings-alerts-setup" or "settings-alerts-muted"
            or "settings-voice" or "settings-voice-open" ? ["Android · Chrome"] : [];

    internal static readonly Dictionary<string, long> IntelSystems = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Tama"] = 30002813, ["Kedama"] = 30002814
    };

    internal static readonly Dictionary<long, int> IntelDistances = new()
    {
        [30002813] = 0, [30002814] = 1
    };

    internal static ChatIntelFeature.ChannelLine[] IntelLines(DateTime now) =>
        [new("Kedama Intel", now.AddMinutes(-19), "Demo Scout", "Kedama clr"),
         new("Tama Intel", now.AddMinutes(-2), "Demo Scout", "TMA +5 on gate")];

    internal static AssistantClient[] SettingsClients()
    {
        DateTimeOffset used = new(2026, 11, 30, 9, 56, 0, TimeSpan.Zero);
        return [new("Claude Code", null), new("Codex", used.AddMinutes(-12)), new("MCP Inspector", used.AddDays(-1))];
    }

    internal static ModuleLoader.Found[] SettingsModules() => [new("Example", "", "example"), new("Sample", "", "sample")];

    internal static KillfeedFeature.FeedHealth SettingsFeed(DateTime now)
        => new(new("Retrying", now.AddMinutes(-2)), new("Live", now.AddSeconds(-8)), "Ready");
}
