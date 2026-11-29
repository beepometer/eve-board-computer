namespace EveBoardComputer.Computer;

/// <summary>Board computer settings, saved to computer.json in the data folder.</summary>
public sealed class ComputerConfig
{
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
    /// <summary>Jumps around the character that count as "near".</summary>
    public int Radius { get; set; } = 5;
    /// <summary>Chat channels treated as intel (substring match, case-insensitive).</summary>
    public List<string> IntelChannels { get; set; } = ["intel"];
    public bool Killfeed { get; set; } = true;
    public bool ChatIntel { get; set; } = true;
    public bool CombatAlerts { get; set; } = true;
    public bool SystemReports { get; set; } = true;
    public bool Watchers { get; set; } = true;
    /// <summary>Character to follow (name); default the only logged-in one.</summary>
    public string? Character { get; set; }
    /// <summary>Your own KOS list: pilot, corporation or alliance names (case-insensitive).</summary>
    public List<string> RedList { get; set; } = [];
}

/// <param name="Url">A link we built ourselves (zKillboard kill), never taken from chat or game text.</param>
public sealed record Alert(DateTime Time, int Priority, string Kind, string Text, string? Url = null);

public sealed class ComputerOptions
{
    public string? DataPath { get; set; }

    public string Folder => string.IsNullOrWhiteSpace(DataPath)
        ? DataPaths.Root
        : DataPath;
}
