namespace EveBoardComputer.Computer;

/// <summary>How one alert type behaves (see <see cref="ComputerConfig.Events"/>).</summary>
public sealed class EventRule
{
    /// <summary>Off: the alert is not raised at all.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Raised and logged, but never spoken.</summary>
    public bool Speak { get; set; } = true;
    /// <summary>Override: 0 info (briefings only), 1 notable, 2 urgent (interrupts).</summary>
    public int? Priority { get; set; }

    /// <summary>Alert types the board computer raises, with a plain-language label.</summary>
    public static readonly (string Kind, string Label)[] Kinds =
    [
        ("combat", "Tackle and combat warnings"),
        ("kill", "Kills near me"),
        ("intel", "Intel channel reports"),
        ("system", "Jump reports"),
        ("notification", "Wars, attacks and important notifications"),
        ("session", "Session reports (ISK/hour, damage)"),
        ("debrief", "Debriefs after fights and loss autopsies"),
        ("instructor", "Instructor: why each fight call was made"),
        ("briefing", "Undock briefing"),
        ("skills", "Skill queue"),
        ("industry", "Industry jobs"),
        ("market", "Market orders"),
        ("planets", "Planetary extractors"),
        ("status", "Board computer status")
    ];

    /// <summary>Modes offered for each type, in display order.</summary>
    public static readonly string[] Modes = ["normal", "urgent", "notable", "briefing", "silent", "off"];

    public static EventRule? FromMode(string mode) => mode.Trim().ToLowerInvariant() switch
    {
        "normal" or "default" => null,
        "urgent" => new EventRule { Priority = 2 },
        "notable" => new EventRule { Priority = 1 },
        "briefing" or "info" => new EventRule { Priority = 0 },
        "silent" or "log" => new EventRule { Speak = false },
        "off" => new EventRule { Enabled = false },
        _ => throw new ArgumentException($"Unknown mode '{mode}'. Use: {string.Join(", ", Modes)}.")
    };

    public static string ModeOf(EventRule? rule) => rule switch
    {
        null => "normal",
        { Enabled: false } => "off",
        { Speak: false } => "silent",
        { Priority: 2 } => "urgent",
        { Priority: 1 } => "notable",
        { Priority: 0 } => "briefing",
        _ => "normal"
    };
}

/// <summary>
/// Board computer settings, saved to computer.json in the data folder; the secrets and module approvals
/// (<see cref="SettingsStore.PrivateKeys"/>) to computer-private.json next to it.
/// </summary>
public sealed class ComputerConfig
{
    /// <summary>Alert type (kill, intel, combat, system, skills, industry, notification, market, planets, status) → rule.</summary>
    public Dictionary<string, EventRule> Events { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Read out Local, d-scan and probe-scanner copies made in EVE (opt-in; tray app only).</summary>
    public bool ClipboardIntel { get; set; }
    /// <summary>Keep a monthly "how dangerous is this system normally" baseline from CCP's economic report.</summary>
    public bool DangerBaseline { get; set; } = true;
    /// <summary>Voice commands on a global hotkey (opt-in; tray app only).</summary>
    public bool VoiceCommands { get; set; }
    public string VoiceCommandHotkey { get; set; } = "Ctrl+Alt+Space";
    /// <summary>Turn EVE's own sound down while the computer speaks.</summary>
    public bool DuckEve { get; set; } = true;
    /// <summary>EVE's volume while ducked, as a fraction of its normal volume.</summary>
    public double DuckLevel { get; set; } = 0.35;
    /// <summary>Urgent alerts to the pilot's phone: an ntfy topic URL or a Discord webhook URL (https). Saved in computer-private.json.</summary>
    public string? PushUrl { get; set; }
    /// <summary>Push only after this many idle minutes at the PC (0 = always).</summary>
    public int PushIdleMinutes { get; set; } = 5;
    /// <summary>Philips Hue bridge address and the app key from pairing; lights flash on urgent alerts. Saved in computer-private.json.</summary>
    public string? HueBridge { get; set; }
    public string? HueKey { get; set; }
    public string HueGroup { get; set; } = "0";

    public bool Enabled { get; set; } = true;
    public bool Voice { get; set; } = true;
    /// <summary>-10 (slow) … 10 (fast).</summary>
    public int VoiceRate { get; set; } = 0;
    /// <summary>Windows voice name (null = best installed).</summary>
    public string? VoiceName { get; set; }
    /// <summary>"windows" (built-in voices) or "piper" (local neural voice; opt-in).</summary>
    public string VoiceEngine { get; set; } = "windows";
    public string PiperVoice { get; set; } = "en_GB-jenny_dioco-medium";
    /// <summary>Piper folder (piper\piper.exe + voices\*.onnx). Null = <see cref="DataPaths.Piper"/>.</summary>
    public string? PiperPath { get; set; }
    /// <summary>Soft chime before each spoken alert (tone depends on priority).</summary>
    public bool Chimes { get; set; } = true;
    /// <summary>Windows notifications (tray balloons) for urgent alerts.</summary>
    public bool Notifications { get; set; } = true;
    /// <summary>0.05 … 1.0</summary>
    public double Volume { get; set; } = 0.8;
    /// <summary>Alerts at or above this priority are spoken (0 info, 1 notable, 2 urgent).</summary>
    public int SpeakPriority { get; set; } = 1;
    /// <summary>Load optional modules from the data folder's "modules" directory (off by default; see optional/ in the repository).</summary>
    public bool OptionalModules { get; set; }
    /// <summary>Approved optional modules: folder name → SHA-256 of the DLL (a changed file is not loaded). Saved in computer-private.json.</summary>
    public Dictionary<string, string> ApprovedModules { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Web control center for phones and other screens on the pilot's network (opt-in; needs the pairing code).</summary>
    public bool WebUi { get; set; }
    public int WebUiPort { get; set; } = 8790;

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
    public bool Killfeed { get; set; } = true;
    public bool ChatIntel { get; set; } = true;
    public bool CombatAlerts { get; set; } = true;
    public bool SystemReports { get; set; } = true;
    public bool Watchers { get; set; } = true;
    /// <summary>Character to follow (name); default the only logged-in one.</summary>
    public string? Character { get; set; }
    /// <summary>
    /// Seconds the pilot takes to act on an exit call, part of the leave call's lead time (null: 3 s).
    /// Learned from debriefs and only ever changed when the pilot accepts the Trust page's proposal.
    /// </summary>
    public double? ReactionSeconds { get; set; }
    /// <summary>Instructor mode: a short spoken "why" after each fight call, retiring rule by rule as the pilot follows them.</summary>
    public bool Instructor { get; set; }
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
    System.Text.Json.JsonElement? Payload = null, string? Speech = null, bool Spoken = false);

/// <summary>The structured side of an alert, given by the rule that raises it (see <see cref="Alert"/>).</summary>
/// <param name="Payload">Any object; serialized once into the alert (keep it small: numbers and short strings).</param>
public sealed record AlertFacts(string? RuleId = null, double? Confidence = null, long? SystemId = null, string? Subject = null, object? Payload = null);

public sealed class ComputerOptions
{
    public string? DataPath { get; set; }

    /// <summary>Started on demand by Claude's process (--computer --on-demand): exit when another engine host is already active.</summary>
    public bool ExitIfPassive { get; set; }

    /// <summary>"tray" or "computer": which kind of process hosts the engine (reported over the engine channel).</summary>
    public string Host { get; set; } = "computer";

    public string Folder => string.IsNullOrWhiteSpace(DataPath)
        ? DataPaths.Root
        : DataPath;
}
