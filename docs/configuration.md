# Configuration

The desktop board hosts the engine on Windows, macOS and Linux. Open **Settings** to configure characters, phone access, alerts and assistants. For headless use, start the executable with `--computer`. An MCP client uses `--mcp` or the Windows MCP launcher.

## EVE sign-in

Choose **Connect EVE** from Setup or Characters, or **Add character** for an alt. A board sign-in requests the full character-data scope set, waypoint access for **Set destination & watch**, and permission to open orders and contracts in EVE. Use **Data access** in Characters to add these permissions to a linked character. The board can also ask for a missing waypoint or open-window permission when you use the action.

An assistant's `eve_auth_login` requests the character-data scopes by default. Set `EveSso__Scopes` to a space-separated list to override its default. For a linked character, an explicit scope request adds that scope and its dependencies to existing grants. Use `scope="read"` to add the full character-data set. Fitting writes, mail sends and organization, contact writes, fleet writes, and calendar responses are granted separately from board sign-in. [Security](../SECURITY.md)

## EVE logs

In **Settings → Diagnostics**, the **Combat logs** row shows whether the board found your logs. Hover over a missing-folder status to see the path it tried. The default is `Documents/EVE/logs` on Windows and `~/Documents/EVE/logs` on macOS. Linux also searches Steam and common Wine prefixes. [Linux discovery](linux.md#eve-logs)

Set the `EveLogs__Path` environment variable to the absolute path of the `logs` folder containing `Gamelogs` or `Chatlogs`, then restart the engine. Use the same override wherever you launch the board or a headless engine that reads those logs.

## Alerts

Use **Settings → Alerts** to enable desktop notifications and spoken urgent alerts. On the phone, **Stop reroutes** on a **Detour set** banner turns off further reroutes for that route and keeps the current waypoints. If saving fails, tap **Retry stop**. The desktop action is **Stop**. [macOS alerts](mac.md#notifications-login-and-speech) · [Linux alerts](linux.md#desktop-features)

In `computer.json`, `Voice` enables spoken alerts and `SpeechVoice` selects `George`, `Nicole` or `System` where available. The first use of George or Nicole downloads the Kokoro model. The board uses the system voice during installation if one is available. Spoken alerts and voice commands have independent settings.

On Windows, enable **Voice commands** in **Settings → Alerts** to use the offline recognizer and the global board shortcut. Set `VoiceCommandHotkey` in `computer.json` to use a different shortcut. On macOS and Linux the setting is hidden. If `VoiceCommands` is enabled in the file on one of those systems, the board logs that the setting was ignored to `app.log`.

## Data location

`EVEBC_DATA` or `DataPath` overrides the data root. `Computer__DataPath` overrides the settings folder, and `Sde__Path` overrides the static-data archive folder. Use the same overrides when launching the board and its MCP client.

## Where the files are

| | Data folder | EVE logins in that folder | EVE logs |
|---|---|---|---|
| Windows | `%LOCALAPPDATA%\EVE Board Computer\` | `tokens.bin`, encrypted for your Windows user with DPAPI | `Documents\EVE\logs` |
| macOS | `~/Library/Application Support/EVE Board Computer/` | `tokens.json`, owner-only file (`0600`) and folder (`0700`) | `~/Documents/EVE/logs` |
| Linux | `~/.local/share/EVE Board Computer/` | `tokens.json`, owner-only file (`0600`) and folder (`0700`) | found under Steam and Wine prefixes |

On macOS and Linux, filesystem permissions protect the unencrypted refresh tokens.

The data folder holds `computer.json`, paired phones, `history/`, the static data archive under `sde/` and `wormholes/`. The app downloads missing static data in the background.

## Other settings in `computer.json`

Most settings have a switch under **Settings**. These are set in the file, or by an Assistant with `eve_computer_write` using `action="configure"`:

| Key | Default | What it does |
|---|---|---|
| `SystemReports` | `false` | Report recent player kills when you enter a system, with ESI hourly totals when available. |
| `RedList` | `[]` | Pilot names that are always flagged in Local scans. An Assistant can edit it with `eve_redlist`. |
| `IntelExpiryMinutes` | `15` | How long a report from an intel channel counts. |
| `AutopilotReminderSeconds` | `20` | Seconds before the board repeats its reminder to re-engage autopilot (5–120). |
| `Events` | `{}` | Per-event overrides. Use `route.autopilot_waiting` for **Autopilot waiting**, or pass `events="route.autopilot_waiting=off"` to `eve_computer_write` to turn it off. |
| `MaxDetourExtraJumps` | `10` | Extra jumps Auto reroute may add to the remaining route. Set **Route → Max detour** or pass `maxDetourExtraJumps` to `eve_computer_write`. |
| `WebUiPort` | `8790` | Port of the phone board. |

## Assistant tool list

Set `EVEBC_MCP_CATALOGUE=native` in the MCP server environment to list every enabled tool directly instead of the default flight set plus `eve_tool_index`. Use it if your client applies per-tool rules by name. Both profiles accept comma-separated tool names in `EVEBC_MCP_ALLOW` and `EVEBC_MCP_DENY` to restrict discovery and calls.
