<p align="center"><img src="src/EveBoardComputer/Assets/app-256.png" width="96" alt="EVE Board Computer"></p>

<h1 align="center">EVE Board Computer</h1>

<p align="center"><b>Live intel and combat alerts for EVE Online.</b> Check watched gates, see fresh combat cues, and catch pilot deadlines from a phone or second screen.</p>

<p align="center"><i>Fan-made, unofficial. Not affiliated with or endorsed by CCP Games.</i></p>

## Quick start

1. Download `eve-board-computer-win-x64.zip` from [Releases](https://github.com/beepometer/eve-board-computer/releases). Unzip it and run `eve-board-computer.exe` on Windows.
2. Select **Connect EVE** and sign in with CCP in your browser. The static data download runs alongside sign-in.
3. Start EVE and check **Combat logs** in **Home**. When static data is ready, select **Check route** and enter a destination.
4. To add a phone, select **Pair phone** from the tray or **Settings → Devices**. Scan the Tailscale or LAN QR code, or open the address and enter the four-digit PIN.

## On your PC

**Home** shows the followed pilot, data and combat log readiness, and the top current warning. Open **Check route**, **Inbox**, or **Review last fight** directly.

<p align="center">
  <img src="docs/images/window-home.png" width="440" alt="Desktop Home with the followed pilot, data readiness, and a gate warning">
  <img src="docs/images/window-settings-devices-pairing.png" width="440" alt="Devices showing a Tailscale pairing QR code and four-digit PIN">
</p>

The tray has **Open**, **Analyze clipboard**, **Review last fight**, **Mute 30 min** or **Resume**, **Pair phone**, and **Quit**. Copy Local, d-scan, or probe results from EVE before selecting **Analyze clipboard**. Results go to Inbox.

Windows alerts surface player contact, tackle attempts, and likely camps at the next gate. Mute pauses Windows alerts, speech, and away push while events continue to appear in Inbox.

Use **Settings** to add or follow a character, manage devices, or connect Claude. **Notifications** has separate opt-ins for away alerts and speech. **Diagnostics** holds raw logs, data updates, and optional intel channels and clipboard monitoring.

## On your phone or second screen

| View | What you can do |
|---|---|
| **Now** | See your pilot, system, combat-log coverage, and fresh combat cues alongside the armed mission trigger or watched gate. |
| **Intel** | Check the watched route, nearby threats, and timestamped scans analyzed on the PC. Tap a report for evidence or expand **Killfeed** for coverage. |
| **Inbox** | Check deadlines, contract watch matches, the last fight, and event history. |

<p align="center">
  <img src="docs/images/web-now.png" width="200" alt="Now showing the pilot, a fresh scram attempt, and the next watched gate">
  <img src="docs/images/web-intel.png" width="200" alt="Intel showing a watched route, nearby threats, and PC scans">
  <img src="docs/images/web-inbox.png" width="200" alt="Inbox showing pilot deadlines, contract matches, and the last fight">
</p>
<p align="center"><i>Phone pages with sample data.</i></p>

### Routes

Use **Check route** on Home to preview gate reports, then **Set destination & watch** to confirm the pilot and replace their in-game waypoints. The phone's **Intel** tab shows the watched route and gate reports as you travel.

## Optional Claude integration

Use Claude Code or Claude Desktop to ask about fits, training, markets, missions, or the route ahead. Open **Settings → Integrations** to copy the setup command or get the Claude Desktop extension.

Add the server for Claude Code from a terminal.

```
claude mcp add eve-board-computer -s user -- "C:\path\to\eve-board-computer.exe"
```

For Claude Desktop, install `eve-board-computer.mcpb` from Releases. The bundle supplies the MCP server. Run the tray app for the visual interface.

Try *“Give me a sitrep”*, *“Check this fit for Abyssal T2”*, or *“Set my destination to Amamake”*. See the [strategist prompt](docs/strategist-prompt.md) for more.

The tray app hosts the engine. Claude uses a local named pipe restricted to your Windows account. If the tray is closed, the MCP server can start the engine in the background. EVE Board Computer uses CCP's API, game logs and public data. It does not automate game input or read game memory or the screen.

## Optional audio settings

Turn on **Speak urgent alerts** in **Settings → Notifications** to use local Windows speech. Adjust **Volume (%)** and select **Play sample** to hear it.

## Privacy and data

- Everything runs **on your PC**. Data lives in `%LOCALAPPDATA%\EVE Board Computer`.
- EVE logins use CCP's SSO with PKCE; refresh tokens are encrypted with **Windows DPAPI** (only your Windows account can read them).
- Read permissions are requested for your character; the action permissions are used only when you (or Claude, at your request) take an action.
- Outgoing connections: CCP (ESI, SSO, static data, monthly economic report), zKillboard, EVE-KILL, EVE-Scout, Fuzzwork, Mokaam, EVE Tycoon, WormholeSystems data on GitHub, EVE University wiki, and the optional voice downloads; your own ntfy/Discord/Hue only if you set them up. No telemetry.
- Your game logs (`Documents\EVE\logs`) are read locally and never uploaded.

## Building from source

Requires the .NET 10 SDK on Windows.

```
dotnet build EveBoardComputer.sln -c Release
dotnet test  EveBoardComputer.sln -c Release
dotnet publish src/EveBoardComputer -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```

Tests that need EVE's static data use `EVEBC_SDE_ZIP` (path to the SDE zip) and skip without it.
Modes: no arguments = tray, stdin pipe = MCP server (or `--mcp`), `--computer` = headless board computer. Only the tray or `--computer` hosts the engine and writes `computer.json`; the MCP process is a client of it. Screenshots with sample data: `--tray --render-ui <folder>` (window) and `--tray --render-web <folder>` (phone pages); see [CONTRIBUTING.md](CONTRIBUTING.md#screenshots).

## Credits

- Built on [pfh59/eve-mcp-server](https://github.com/pfh59/eve-mcp-server) (MIT) — the original public ESI tool layer.
- Wormhole statics: [Pathfinder](https://github.com/exodus4d/pathfinder) (MIT). Natural voices: [Piper](https://github.com/rhasspy/piper) (MIT) and its voice models.
- Data: CCP Games (ESI, SSO, static data export), [zKillboard](https://zkillboard.com), [EVE-Scout](https://www.eve-scout.com), [Fuzzwork](https://market.fuzzwork.co.uk), [EVE University wiki](https://wiki.eveuniversity.org) (CC BY-SA).

See [NOTICE.md](NOTICE.md) for third-party notices and [LICENSE](LICENSE) (MIT).

## Legal

EVE Online and the EVE logo are the registered trademarks of CCP hf. All rights are reserved worldwide. All other trademarks are the property of their respective owners. EVE Online, the EVE logo, EVE and all associated logos and designs are the intellectual property of CCP hf. All artwork, screenshots, characters, vehicles, storylines, world facts or other recognizable features of the intellectual property relating to these trademarks are likewise the intellectual property of CCP hf. CCP hf. has granted permission to EVE Board Computer to use EVE Online and all associated logos and designs for promotional and information purposes but does not endorse, and is not in any way affiliated with, EVE Board Computer. CCP is in no way responsible for the content on or functioning of this software, nor can it be liable for any damage arising from its use.
