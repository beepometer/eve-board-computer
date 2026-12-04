# Configuration

The desktop board hosts the engine on Windows, macOS and Linux. Open **Settings** to configure characters, phone access, alerts and assistants. For headless use, start the executable with `--computer`. An MCP client uses `--mcp` or the Windows MCP launcher.

## EVE logs

In **Settings → Diagnostics**, the **Combat logs** row shows whether the board found your logs. Hover over a missing-folder status to see the path it tried. The default is `Documents/EVE/logs` on Windows and `~/Documents/EVE/logs` on macOS. Linux also searches Steam and common Wine prefixes. [Linux discovery](linux.md#eve-logs)

Set the `EveLogs__Path` environment variable to the absolute path of the `logs` folder containing `Gamelogs` or `Chatlogs`, then restart the engine. Use the same override wherever you launch the board or a headless engine that reads those logs.

## Alerts

Use **Settings → Alerts** to enable desktop notifications and spoken urgent alerts. A reroute’s **Stop** action turns off further reroutes for that route and keeps the current waypoints. If saving fails, use **Stop** again to retry. [macOS alerts](mac.md#notifications-login-and-speech) · [Linux alerts](linux.md#desktop-features)

In `computer.json`, `Voice` enables spoken alerts and `SpeechVoice` selects `George`, `Nicole` or `System` where available. The first use of George or Nicole downloads the Kokoro model. The board uses the system voice during installation if one is available. Spoken alerts and voice commands have independent settings.

On Windows, enable **Voice commands** in **Settings → Alerts** to use the offline recognizer and the global board shortcut. Set `VoiceCommandHotkey` in `computer.json` to use a different shortcut. On macOS and Linux the setting is hidden. If `VoiceCommands` is enabled in the file on one of those systems, the board logs that the setting was ignored to `app.log`.

## Data location

`EVEBC_DATA` or `DataPath` overrides the data root. `Computer__DataPath` overrides the settings folder, and `Sde__Path` overrides the static-data archive folder. Use the same overrides when launching the board and its MCP client.

## Where the files are

| | Data folder | EVE logs |
|---|---|---|
| Windows | `%LOCALAPPDATA%\EVE Board Computer\` | `Documents\EVE\logs` |
| macOS | `~/Library/Application Support/EVE Board Computer/` | `~/Documents/EVE/logs` |
| Linux | `~/.local/share/EVE Board Computer/` | found under Steam and Wine prefixes |

The data folder holds `computer.json`, paired phones, `history/`, the static data archive under `sde/` and `wormholes/`. The app downloads missing static data in the background.

## Other settings in `computer.json`

Most settings have a switch under **Settings**. These are set in the file, or by an Assistant with `eve_computer_write` using `action="configure"`:

| Key | Default | What it does |
|---|---|---|
| `SystemReports` | `false` | Report recent player kills when you enter a system, with ESI hourly totals when available. |
| `RedList` | `[]` | Pilot names that are always flagged in Local scans. An Assistant can edit it with `eve_redlist`. |
| `IntelExpiryMinutes` | `15` | How long a report from an intel channel counts. |
| `AutopilotReminderSeconds` | `20` | Seconds before the board repeats its reminder to re-engage autopilot (5–120). |
| `WebUiPort` | `8790` | Port of the phone board. |

## Assistant tool list

Set `EVEBC_MCP_CATALOGUE=native` in the MCP server environment to list every enabled tool directly instead of the default flight set plus `eve_tool_index`. Use it if your client applies per-tool rules by name. Both profiles accept comma-separated tool names in `EVEBC_MCP_ALLOW` and `EVEBC_MCP_DENY` to restrict discovery and calls.
