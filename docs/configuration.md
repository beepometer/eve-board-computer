# Configuration

Most settings live in the Windows board under **Settings**. Everything is also stored in `computer.json`, which you can edit by hand, and an Assistant can change settings with `eve_computer_write` using `action="configure"`.

## Where the files are

| | Windows | macOS |
|---|---|---|
| Data folder | `%LOCALAPPDATA%\EVE Board Computer\` | `~/Library/Application Support/EVE Board Computer/` |
| EVE logs | `Documents\EVE\logs` | `~/Documents/EVE/logs` |

The data folder holds `computer.json`, `computer-private.json`, the saved logins, paired phones, `history/`, the static data archive under `sde/` and `wormholes/`. The app downloads missing static data in the background.

## Settings without a switch on the board

| Key in `computer.json` | Default | What it does |
|---|---|---|
| `SystemReports` | `false` | Report recent player kills when you enter a system, with ESI hourly totals when available. |
| `VoiceCommands` | `false` | Press the hotkey and say a short command such as “status”, “any camps” or “mute”. Uses Windows' offline recognizer. Windows only. |
| `VoiceCommandHotkey` | `Ctrl+Alt+Space` | Hotkey for voice commands. It goes to the board, never to EVE. |
| `RedList` | `[]` | Pilot names that are always flagged in Local scans. An Assistant can edit it with `eve_redlist`. |
| `IntelExpiryMinutes` | `15` | How long a report from an intel channel counts. |
| `AutopilotReminderSeconds` | `20` | Seconds before the board repeats its reminder to re-engage autopilot (5–120). |

These have switches on Windows and are set by hand on macOS:

| Key | Default | What it does |
|---|---|---|
| `AutoReroute` | `true` | Steer a watched route around a reported camp. |
| `CampBrake` | `true` | Stop autopilot before a camped gate when no detour exists. |
| `Voice` | `false` | Speak urgent alerts. |
| `SpeechVoice` | `"George"` | `"George"`, `"Nicole"` or `"System"`. George and Nicole download the Kokoro model on first use and use system speech while it installs. |
| `WebUi` | `false` | Share the phone board. |
| `WebUiTailscale` | `false` | Share over Tailscale instead of the LAN. |
| `WebUiPort` | `8790` | Port of the phone board. |
| `ContractSource` | `"EveRef"` | `"EveRef"` or `"Esi"` for public contract searches. |

## Paths and environment

`DataPath` or `EVEBC_DATA` changes the data root, `Computer__DataPath` the settings folder, `Sde__Path` the archive folder, `EveSso__TokenFile` the token file, and `EveLogs__Path` the folder containing `Gamelogs` and `Chatlogs`. Use matching overrides for the board and in your Assistant's MCP environment. On macOS, use `0700` permissions for custom data and settings folders.

## Assistant tool list

Set `EVEBC_MCP_CATALOGUE=native` in the MCP server environment to list every enabled tool directly instead of the default flight set plus `eve_tool_index`. Use it if your client applies per-tool rules by name. Both profiles accept comma-separated tool names in `EVEBC_MCP_ALLOW` and `EVEBC_MCP_DENY` to restrict discovery and calls.
