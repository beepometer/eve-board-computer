namespace EveBoardComputer.Modules;

/// <summary>
/// An optional module: a separate assembly the pilot builds and drops into the data folder's
/// "modules" directory. Releases ship none. It runs inside the board computer with the user's
/// rights, so only modules the pilot approved in the tray (by the file's SHA-256) are loaded; a
/// changed file needs approving again. Each module gets its own load context and may reference
/// only this assembly (plus whatever it ships in its own folder).
/// </summary>
public interface IOptionalModule
{
    /// <summary>Short name shown in the tray, e.g. "HUD reader".</summary>
    string Name { get; }

    /// <summary>One line on what it does.</summary>
    string Description { get; }

    /// <summary>True when it does something outside the project's clean methods (e.g. reads the screen).</summary>
    bool GreyArea { get; }

    /// <summary>Runs until <paramref name="stop"/> is cancelled.</summary>
    Task RunAsync(IModuleHost host, CancellationToken stop);
}

/// <summary>
/// What a module may do: talk to the pilot, report readings, read snapshots of the pilot and the
/// fight, and keep its own settings. It gets no ESI tokens and no access to the app's settings.
/// </summary>
public interface IModuleHost
{
    /// <summary>The module's own folder (where its DLL lives) for calibration and other files.</summary>
    string Folder { get; }

    /// <summary>The module's own settings, kept in its folder.</summary>
    IModuleSettings Settings { get; }

    /// <summary>Write to the app's log, marked with the module's name.</summary>
    void Log(ModuleLogLevel level, string message, Exception? error = null);

    /// <summary>Raise an alert (0 info, 1 notable, 2 urgent).</summary>
    void Announce(int priority, string text, string? speech = null);

    /// <summary>A measurement, e.g. a <see cref="ShipStateReading"/>. The host sets <see cref="ModuleReading.Source"/>; kinds it does not know are ignored.</summary>
    void Report(ModuleReading reading);

    /// <summary>The followed pilot right now (a snapshot; read it again for fresh values).</summary>
    PilotContext Pilot { get; }

    /// <summary>The current fight as the flight assistant sees it (a snapshot).</summary>
    FightContext Fight { get; }
}

/// <summary>How much a module's log line matters.</summary>
public enum ModuleLogLevel
{
    /// <summary>Detail for debugging.</summary>
    Debug,
    /// <summary>Normal progress.</summary>
    Information,
    /// <summary>Something went wrong but the module carries on.</summary>
    Warning,
    /// <summary>The module cannot do its job.</summary>
    Error
}

/// <summary>Per-module string settings, saved in the module's folder (settings.json).</summary>
public interface IModuleSettings
{
    /// <summary>A value, or null when not set.</summary>
    string? Get(string key);

    /// <summary>Set or (with null) remove a value; saved at once.</summary>
    void Set(string key, string? value);
}
