<p align="center"><img src="src/EveBoardComputer/Assets/app-256.png" width="96" alt="EVE Board Computer"></p>

<h1 align="center">EVE Board Computer</h1>

<p align="center"><b>A ship's computer for EVE Online.</b> Spoken intel, live kill and tackle alerts, a fitting simulator, skill and money planning — and an MCP server so Claude can be your strategist.</p>

<p align="center"><i>Fan-made, unofficial. Not affiliated with or endorsed by CCP Games.</i></p>

<p align="center"><img src="docs/images/window-status.png" width="720" alt="The board computer window: status and recent alerts"></p>

---

## What it does

**The board computer** runs in your notification area and talks to you while you play:

- 🔊 **Spoken alerts** with soft chimes — Windows voices, or optional natural offline voices (Piper)
- ☠️ **Kills near you, live** (zKillboard stream): gate camps, your own losses, kills within N jumps
- 📡 **Intel channels**: reads your intel chat as it is written, spots system names, tells you how many jumps away (*"Intel. Tama, two jumps out."*)
- ⚠️ **Tackle warnings** from your combat log (*"Warning. Warp scramble attempt from …"*)
- 🌌 **Jump reports**: security and real player-kill activity of every system you enter
- 🧭 **Knows what you're doing** from the game log: undock, jumps (instant system reports), autopilot arrival, combat
- 📊 **Session reports**: bounty ISK/hour against your usual, damage taken by faction, and one coaching line ("38% of your hits were glancing")
- 🎙️ **Undock briefing**: training, wallet since yesterday, and the best-paying solo work right now
- 🔥 **"Hotter than usual"**: live kills compared with each system's normal level for the hour (CCP's monthly kill data)
- ⏰ **Watchers**: skill queue running out, industry jobs done, wars and attacks, undercut market orders, planetary extractors expiring
- 📋 **Clipboard intel** (opt-in): copy Local or a d-scan in EVE and hear who's dangerous
- 🗣️ **Voice commands** (opt-in): press a hotkey, say "status", "danger", "session", "what should I do"
- 💡 **Beyond the speakers**: EVE's sound dips while the computer speaks; urgent alerts to your phone when you're away; Hue lights flash
- 📈 **History**: hourly snapshots of wallet, assets and skill points, kept beyond the 30 days EVE's API remembers

- ⚔️ **Fight assistant**: live from your combat log: who is shooting you and with what, tackle and neuts, your tank as a band per layer, kill order, and one verdict (*holding*, *losing: plan exit*, *warp out now*), spoken and on your phone
- 🚨 **Threats near you**: gate camps and roaming gangs within 10 jumps from the live killfeed, with how sure it is and when a gang could reach you
- 🤺 **Duels**: when a player engages you, "can I win?" from their own recent losses run through the fitting engine against your ship
- 🗺️ **Mission planner**: every wave of a mission (EVE University wiki) against your fit before you undock, with trigger calls during the fight
- 📦 **Contract deals**: fitted ships and items under their parts' value near you, with the usual catches flagged, and a spoken watch list

**On your phone** (or any screen at home): a web control center served by the tray app on your own network: the bridge with live alerts and your briefing, the fight screen, mission plans, intel with threats near you, contract deals, your character, every setting and every tool. Switch it on in the board computer window (Phone page) and scan the QR code; only paired devices get in, and with Tailscale it works away from home too.

<p align="center">
  <img src="docs/images/web-bridge.png" width="200" alt="Phone: the bridge with status and briefing">
  <img src="docs/images/web-fight.png" width="200" alt="Phone: the fight screen with verdict, tank and attackers">
  <img src="docs/images/web-mission.png" width="200" alt="Phone: a mission plan, wave by wave against your fit">
  <img src="docs/images/web-intel.png" width="200" alt="Phone: intel with gate camps and a gang closing in">
  <img src="docs/images/web-contracts.png" width="200" alt="Phone: contract deals under their parts' value">
</p>
<p align="center"><i>Phone pages with sample data (<code>--render-web</code>).</i></p>

**With Claude** (Claude Code or Claude Desktop, via MCP) you get 119 tools, 9 ready-made prompts and live resources, including:

- **Fitting simulator** built on CCP's own dogma data: DPS, volley, ranges, EHP and resists, capacitor stability, speed, align time, tactical modes, overheating, boosters, wormhole effects, Reactive Armor Hardener adaptation — checked against the game client, Pyfa and refine
- **Skill planning**: skill plans and training time, Alpha clone caps, ship masteries, best attribute remap for your queue
- **Your character**: overview, ships and fits (EFT), assets with values, wallet and trading P&L, orders (undercut check), industry, PI, killmails, notifications
- **Intel**: threat score for a pasted Local list (zKillboard history, alts, red list), d-scan analysis, route danger, hottest systems, faction warfare status
- **Money**: price checks and appraisals by name, price trends (is now a good time to buy or sell?), hub comparison, hauling planner, contract deals (fitted ships and items under their parts' value, with the usual catches flagged, plus a spoken wish list), LP store ISK/LP, ore and reprocessing values, build cost and profit, blueprint library, order fill rates
- **Travel**: multi-stop routes, danger now vs normal and quiet hours per system, Thera/Turnur shortcuts (EVE-Scout), wormhole classes, effects and statics, cosmic signature lookup
- **Where the money is**: CCP's Military Campaign objectives and the Freelance Jobs board, ranked for what your ship can do (your own empire first)
- **Fight review and duels**: who hit you, which damage types that means, how your shots landed, and what to change; and "can I win against this pilot?" from their own lost fits run through the fitting engine against your ship
- **Missions**: usable agents nearby by standing, mission intel, epic arcs, and a plan per mission: every wave from the EVE University wiki run against your fit (incoming damage, how long your tank lasts vs how long the wave takes, ewar, kill order, triggers)
- **In-game actions** through CCP's API: set autopilot destination, open market/info windows, save fits, send mail, set contacts, fleet invites
- **Knowledge**: EVE news and patch notes, static-data changes per patch, EVE University wiki

It never plays the game for you: no input automation, no reading the game's memory or screen. (The `optional/` folder of the source holds extras that are not part of releases; see its README.)

## Quick start

1. Download `eve-board-computer-win-x64.zip` from [Releases](https://github.com/beepometer/eve-board-computer/releases) and unzip it anywhere.
2. Run `eve-board-computer.exe`. A radar icon appears in the notification area.
   *Windows SmartScreen may warn about an unsigned app: "More info" → "Run anyway".*
3. On first start it downloads EVE's static data (about 100 MB).
4. The window opens on **Characters**: click **Log in a character…** and approve in your browser.
5. Optional: **Data → Start with Windows**, and **Voice → Which voice** for a natural voice.

### Use it with Claude

The window's **Claude** page has both of these ready to copy. For Claude Code:

```
claude mcp add eve-board-computer -s user -- "C:\path\to\eve-board-computer.exe"
```

For **Claude Desktop**, the easiest way is to download `eve-board-computer.mcpb` from Releases and double-click it. Or add to `claude_desktop_config.json`:

```json
{
  "mcpServers": {
    "eve-board-computer": { "command": "C:\\path\\to\\eve-board-computer.exe" }
  }
}
```

Then ask things like *"give me a sitrep"*, *"is this fit good for Abyssal T2?"*, *"plan my skills to fly a Paladin"*, *"who's in Local?"* (paste the list), or pick a prompt (`sitrep`, `undock_check`, `where_to_earn`, `post_fight`, `plan_for_ship`, `check_fit`, `pilot_check`, `money_plan`, `weekly_review`). See [docs/strategist-prompt.md](docs/strategist-prompt.md) for a system prompt that makes Claude use the tools well.

The tray app runs the board computer; Claude talks to it over a private local channel (a named pipe only your Windows account can open), so Claude sees the tray's live alerts, session and fight, `say` speaks through the tray, and settings changed by Claude are applied by the tray. If the tray is not running, Claude starts a headless board computer (`--computer`) in the background; it steps aside when you start the tray.

## The window and the tray menu

Click the tray icon to open the board computer window; right-click it for quick switches.

| Page | What it does |
|---|---|
| Status | Who is followed and where, what is being watched, recent alerts (double-click a kill to open it on zKillboard) |
| Alerts | Killfeed, intel channels (and which), tackle warnings, jump reports, watchers, Windows notifications, clipboard intel, range in jumps, your red list |
| Delivery | Per alert type: normal, urgent (interrupts), notable, briefing only, silent, off; EVE sound ducking; phone push; Hue lights |
| Voice | Speak alerts, chimes, what to speak (urgent / notable / everything), volume, speed, voice commands and hotkey, Windows or natural voice |
| Characters | Log in / out, which character to follow |
| Claude | The setup command for Claude Code and the config for Claude Desktop, ready to copy |
| Data | Update EVE static data, open the data folder, start with Windows |

<p align="center">
  <img src="docs/images/window-alerts.png" width="400" alt="Alert settings">
  <img src="docs/images/window-voice.png" width="400" alt="Voice settings">
</p>

## Privacy and data

- Everything runs **on your PC**. Data lives in `%LOCALAPPDATA%\EVE Board Computer`.
- EVE logins use CCP's SSO with PKCE; refresh tokens are encrypted with **Windows DPAPI** (only your Windows account can read them).
- Read permissions are requested for your character; the action permissions are used only when you (or Claude, at your request) take an action.
- Outgoing connections: CCP (ESI, SSO, static data, monthly economic report), zKillboard, EVE-KILL, EVE-Scout, Fuzzwork, Mokaam, EVE Tycoon, WormholeSystems data on GitHub, EVE University wiki, and the optional voice downloads; your own ntfy/Discord/Hue only if you set them up. No telemetry.
- Clipboard intel and voice commands are off until you turn them on; neither ever sends anything to the game.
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
