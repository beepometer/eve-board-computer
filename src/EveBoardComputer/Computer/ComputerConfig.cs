namespace EveBoardComputer.Computer;

/// <summary>How one alert type behaves (see <see cref="ComputerConfig.Events"/>).</summary>
public sealed class EventRule
{
    /// <summary>Off: the alert is not raised at all.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Raised and logged, but never spoken.</summary>
    public bool Speak { get; set; } = true;
    /// <summary>Override: 1 notable or 2 urgent.</summary>
    public int? Priority { get; set; }

    /// <summary>Alert types the board computer raises, with a plain-language label.</summary>
    public static readonly (string Kind, string Label)[] Kinds =
    [
        ("combat", "Combat"),
        ("kill", "Nearby kills"),
        ("intel", "Intel reports"),
        ("system", "Jump reports"),
        ("notification", "Wars and notifications"),
        ("session", "Session reports"),
        ("briefing", "Undock briefing"),
        ("skills", "Skill queue"),
        ("industry", "Industry jobs"),
        ("market", "Market orders"),
        ("planets", "Planetary extractors"),
        ("status", "App status")
    ];

    /// <summary>Modes offered for each type, in display order.</summary>
    public static readonly string[] Modes = ["default", "urgent", "notable", "off"];

    public static EventRule? FromMode(string mode, bool speak = true) => mode.Trim().ToLowerInvariant() switch
    {
        "default" => speak ? null : new EventRule { Speak = false },
        "urgent" => new EventRule { Priority = 2, Speak = speak },
        "notable" => new EventRule { Priority = 1, Speak = speak },
        "off" => new EventRule { Enabled = false, Speak = speak },
        _ => throw new ArgumentException($"Unknown mode '{mode}'. Use: {string.Join(", ", Modes)}.")
    };

    public static string ModeOf(EventRule? rule) => rule switch
    {
        { Enabled: false } => "off",
        { Priority: 2 } => "urgent",
        { Priority: 1 } => "notable",
        _ => "default"
    };
}

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<ContractSource>))]
public enum ContractSource { EveRef, Esi }

/// <summary>
/// Board computer settings, saved to computer.json in the data folder; the secrets and module approvals
/// (<see cref="SettingsStore.PrivateKeys"/>) to computer-private.json next to it.
/// </summary>
public sealed class ComputerConfig
{
    /// <summary>Alert type (kill, intel, combat, system, skills, industry, notification, market, planets, status) → rule.</summary>
    public Dictionary<string, EventRule> Events { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Automatically analyze Local and scanner copies owned by the foreground EVE client (tray only).</summary>
    public bool ClipboardIntel { get; set; }
    /// <summary>Keep a monthly "how dangerous is this system normally" baseline from CCP's economic report.</summary>
    public bool DangerBaseline { get; set; } = true;
    /// <summary>Voice commands on a global hotkey (opt-in; tray app only).</summary>
    public bool VoiceCommands { get; set; }
    public string VoiceCommandHotkey { get; set; } = "Ctrl+Alt+Space";
    /// <summary>HTTPS ntfy topic URL. Saved in computer-private.json.</summary>
    public string? PushUrl { get; set; }
    public string? VapidPrivateKey { get; set; }
    public AwayAlerts PushEvents { get; set; } = AwayAlerts.Deadlines;
    public bool Enabled { get; set; } = true;
    public bool Voice { get; set; }
    public string SpeechVoice { get; set; } = KokoroVoice.George.Name;
    /// <summary>Windows notifications (tray balloons) for urgent alerts.</summary>
    public bool Notifications { get; set; } = true;
    /// <summary>0 … 1.0</summary>
    public double Volume { get; set; } = 0.8;
    /// <summary>Load optional modules from the data folder's "modules" directory (off by default; see optional/ in the repository).</summary>
    public bool OptionalModules { get; set; }
    /// <summary>Approved optional modules: folder name → SHA-256 of the DLL (a changed file is not loaded). Saved in computer-private.json.</summary>
    public Dictionary<string, string> ApprovedModules { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Web control center for phones and other screens on the pilot's network (opt-in; devices pair with a PIN).</summary>
    public bool WebUi { get; set; }
    public bool WebUiTailscale { get; set; }
    public int WebUiPort { get; set; } = 8790;

    public ContractSource ContractSource { get; set; } = ContractSource.EveRef;

    /// <summary>Ships/items to watch public contracts for, comma-separated (e.g. "Confessor, Imperial Navy Heat Sink").</summary>
    public string? ContractWatch { get; set; }
    /// <summary>Announce a watched contract at this discount against its parts, % (or any price under ContractMaxPrice).</summary>
    public double ContractMinDiscount { get; set; } = 15;
    public double? ContractMaxPrice { get; set; }
    /// <summary>Watched contracts within this many jumps (plus Jita and Amarr).</summary>
    public int ContractJumps { get; set; } = 10;

    /// <summary>Jumps around the character that count as "near".</summary>
    public const int DefaultRadius = 5;
    public int Radius { get; set; } = DefaultRadius;
    /// <summary>Chat channels treated as intel (substring match, case-insensitive).</summary>
    public List<string> IntelChannels { get; set; } = ["intel"];
    public Dictionary<string, string> IntelAliases { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int IntelExpiryMinutes { get; set; } = 15;
    public bool Killfeed { get; set; } = true;
    public bool ZkillR2z2 { get; set; } = true;
    public bool EveKillSse { get; set; } = true;
    public bool EveKillPoll { get; set; } = true;
    public bool KillmailStream { get; set; } = true;
    public bool EveCynoCamps { get; set; } = true;
    public bool WarningLeadTime { get; set; }
    public bool AutoReroute { get; set; } = true;
    public bool CampBrake { get; set; } = true;
    public int AutopilotReminderSeconds { get; set; } = 20;
    public HashSet<long> ShortestRoutePilots { get; set; } = [];
    public bool ChatIntel { get; set; } = true;
    /// <summary>Record read-only own-ship HUD samples during Abyss runs in the Windows tray.</summary>
    public bool AbyssHudSampling { get; set; } = OperatingSystem.IsWindows();
    public bool CombatAlerts { get; set; } = true;
    public bool SystemReports { get; set; }
    public bool Watchers { get; set; } = true;
    /// <summary>Character to follow (name); default the only logged-in one.</summary>
    public string? Character { get; set; }
    public List<long> TradingAlts { get; set; } = [];
    /// <summary>
    /// Seconds the pilot takes to act on an exit call, part of the leave call's lead time (null: 3 s).
    /// Learned from debriefs and only ever changed when the pilot accepts the Trust page's proposal.
    /// </summary>
    public double? ReactionSeconds { get; set; }
    /// <summary>Your own KOS list: pilot, corporation or alliance names (case-insensitive).</summary>
    public List<string> RedList { get; set; } = [];
}

/// <summary>
/// One alert as the engine raised it: the text for people (and what was spoken), plus the
/// structured facts behind it for the event journal, the trust page and debriefs.
/// </summary>
/// <param name="Url">A link we built ourselves (zKillboard kill), never taken from chat or game text.</param>
/// <param name="RuleId">The rule that fired ("killfeed.kill", "threat.camp", "fight.call"…), stable across versions; the kind when none was given.</param>
/// <param name="Confidence">How sure the rule is, 0–1 (a camp's probability), when it has a measure.</param>
/// <param name="SystemId">The solar system it is about, when there is one.</param>
/// <param name="Subject">What it is about: a ship, a pilot, a gate, a module…</param>
/// <param name="Payload">The rule's numbers (jumps, kills, ISK…) as a JSON object.</param>
/// <param name="Speech">The spoken form, when it differs from the text.</param>
/// <param name="Spoken">Queued for speech (voice on, loud enough, not silenced by a rule).</param>
public sealed record Alert(DateTime Time, int Priority, string Kind, string Text, string? Url = null,
    string? RuleId = null, double? Confidence = null, long? SystemId = null, string? Subject = null,
    System.Text.Json.JsonElement? Payload = null, string? Speech = null, bool Spoken = false,
    Guid? Id = null, AlertDelivery? Delivery = null)
{
    public long? CharacterId { get; init; }
}

/// <summary>The structured side of an alert, given by the rule that raises it (see <see cref="Alert"/>).</summary>
/// <param name="Payload">Any object; serialized once into the alert (keep it small: numbers and short strings).</param>
public sealed record AlertFacts(string? RuleId = null, double? Confidence = null, long? SystemId = null, string? Subject = null,
    object? Payload = null, long? CharacterId = null);

public sealed class ComputerOptions
{
    public string? DataPath { get; set; }

    /// <summary>Started on demand by the MCP process (--computer --on-demand): exit when another engine host is already active.</summary>
    public bool ExitIfPassive { get; set; }

    /// <summary>"tray" or "computer": which kind of process hosts the engine (reported over the engine channel).</summary>
    public string Host { get; set; } = "computer";

    public string Folder => string.IsNullOrWhiteSpace(DataPath)
        ? DataPaths.Root
        : DataPath;
}
