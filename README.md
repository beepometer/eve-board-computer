<p align="center">
  <img src="src/EveBoardComputer/Assets/app-256.png" width="110" height="110" alt="EVE Board Computer logo">
</p>

<h1 align="center">EVE Board Computer</h1>

<p align="center">An EVE Online companion that watches the gates ahead and steers autopilot around camps, flags tackle on your phone, reviews your fights from the combat log, tracks orders and deadlines across your alts, and gives Claude, Codex, or another stdio MCP client your live game state.</p>

Windows has a desktop board in the system tray. On macOS, run the engine from the terminal and use the phone board or an Assistant for live status.

## Download & quick start

On macOS, follow the [Mac quick start](#mac-quick-start).

1. **Download.** Get `eve-board-computer-win-x64.zip` from [Releases](https://github.com/beepometer/eve-board-computer/releases) and extract it, or [build from source](#build). Run `eve-board-computer.exe` and open the board from the tray icon.
2. **Sign in.** Open **Settings → Characters**, choose **Connect EVE**, and sign in through EVE SSO.
3. **Set a route.** In **Route**, enter a destination and click **Check**. Choose **Set destination & watch** and confirm the waypoints.
4. **Connect your Assistant.** Open **Settings → Assistant**. Set up Claude Code or Codex, download the Claude Desktop bundle, or copy the command for another stdio client. For manual setup, use the full path to `eve-board-computer-mcp.exe` with no arguments. Keep it next to `eve-board-computer.exe`.

## Mac quick start

Install the .NET 10 SDK. From the checkout, build and start the headless engine. These examples use the SDK under `~/.dotnet`.

```bash
~/.dotnet/dotnet build EveBoardComputer.sln -c Release
APP="$PWD/src/EveBoardComputer/bin/Release/net10.0/eve-board-computer.dll"
~/.dotnet/dotnet "$APP" --computer
```

**Claude Code.** Run these commands from a second terminal in the checkout. Claude starts the MCP process, which can start the engine on demand. [Claude Code MCP documentation](https://code.claude.com/docs/en/mcp)

```bash
APP="$PWD/src/EveBoardComputer/bin/Release/net10.0/eve-board-computer.dll"
claude mcp add --transport stdio --scope user eve-board-computer \
  -- "$HOME/.dotnet/dotnet" "$APP" --mcp
claude mcp get eve-board-computer
```

**Claude Desktop.** Merge the entry below into `~/Library/Application Support/Claude/claude_desktop_config.json`. Use your absolute `dotnet` and DLL paths, then quit and reopen Claude Desktop. [Desktop configuration](https://py.sdk.modelcontextprotocol.io/get-started/real-host/)

```json
{
  "mcpServers": {
    "eve-board-computer": {
      "command": "/Users/you/.dotnet/dotnet",
      "args": [
        "/Users/you/Code/eve-board-computer/src/EveBoardComputer/bin/Release/net10.0/eve-board-computer.dll",
        "--mcp"
      ]
    }
  }
}
```

**EVE login.** Ask Claude to run `eve_auth_login` and sign in through EVE SSO in your Mac browser. The first login requests the read scope set used by character-data tools. Approve action scopes separately as needed. The default callback is `http://localhost:8642/callback`. If the browser stays closed, open the authorization URL from the tool on the same Mac while MCP is running. In the default catalogue, call `eve_auth_login` with `{"arguments":{}}`. Verify the login with `eve_catalog_read` using `{"name":"eve_auth_status","arguments":{}}` and check the engine with `eve_computer` using `{"action":"status"}`.

**Phone.** With the engine running, issue a PIN from the second terminal.

```bash
~/.dotnet/dotnet "$APP" --pair-phone
```

Open a printed LAN URL on a phone on the same trusted network and enter the PIN. LAN mode uses plain HTTP. Prefer Tailscale when connecting from outside your own network. On the Mac, the default local URL is `http://127.0.0.1:8790/`. A PIN lasts 15 minutes and pairs one device. Run the command again for another device. Set `"WebUi": false` in `computer.json` to stop sharing.

For userspace Tailscale, set `"WebUiTailscale": true` in `computer.json` and forward the web UI port to loopback in Tailscale. If `tailscaled` uses a custom socket, set `TS_SOCKET` to its path in the environment that starts `--computer`. Run `--pair-phone` and open the printed Tailscale URL from a phone on the same tailnet. Set `"WebUiTailscale": false` to switch back to LAN sharing.

**Speech.** Set `"Voice": true` in `computer.json`. Use `"SpeechVoice": "George"` (default), `"Nicole"`, or `"System"`. George and Nicole download the Kokoro model on first use and use system speech while it installs. Try `eve_computer_write` with `{"arguments":{"action":"say","text":"Board computer ready."}}`. Set `"Voice": false` to mute.

**Data.** The default folder is `~/Library/Application Support/EVE Board Computer/`. It contains `computer.json`, `computer-private.json`, `tokens.json`, `webui-sessions.json`, `history/`, `sde/sde.zip` and its caches, and `wormholes/`. The engine downloads missing static data in the background. EVE logs default to `~/Documents/EVE/logs`. If Claude Desktop cannot read those logs, check its macOS Documents access.

`DataPath` or `EVEBC_DATA` changes the data root, `Computer__DataPath` the settings folder, `Sde__Path` the archive folder, `EveSso__TokenFile` the token file, and `EveLogs__Path` the folder containing `Gamelogs` and `Chatlogs`. Use matching overrides in the terminal and in Claude's MCP environment. Use `0700` permissions for custom data and settings folders.

## How auto reroute works

```mermaid
flowchart TD
    A["Set destination & watch with Auto reroute on"] --> B["Fresh camp report on a gate ahead"]
    B --> C{"Usable detour with comparable coverage<br/>and no extra low-sec or null-sec jumps?<br/>Reroute still allowed for this incident?"}
    C -->|Yes| D["Set detour waypoints when the routes are about to split"]
    C -->|No| E["Warn and keep the current route. Brake at the next gate if eligible."]
    D --> F["Show the avoided gate, jump change and Stop on PC and phone"]
```

**Stop** turns off further reroutes for that route and keeps the current waypoints.

EVE disengages autopilot when the board writes waypoints. On a watched route, the board tells you when autopilot stops and reminds you to re-engage. If EVE keeps stopping at pinned waypoints, turn off **Disable Autopilot at each Waypoint** in the game.

**Camp brake** is on by default. If the board cannot reroute around a camp on the next gate, it can resend its current waypoint queue to disengage autopilot. This requires a route the board set, waypoint permission, and engaged autopilot. The board tells you to hold. It cues you to re-engage once the camp warning clears and the killfeed has coverage on both sides of the gate since the brake. Control it separately from Auto reroute on the **Route** page, with `CampBrake` in `computer.json`, or with `campBrake` in `eve_computer_write` using `action="configure"`.

## Your assistant, with your game state

These examples use Demo Pilot and sample prices. The tool calls show what your Assistant can check with your own character and current market data.

### Cut the cost of my Confessor

> My Confessor costs too much to lose. Make it cheaper but nearly as good.

- `eve_fit_stats(fit="current", skills="mine")` · Demo Pilot’s fitted Confessor and stats in all three modes.
- `eve_fit_stats(fit=<budget fit>, skills="mine")` · Simulated the four T2 swaps with the same skills.
- `eve_price_check(view="quote", hub="amarr", items=<current fit>)` · 402M ISK to replace.
- `eve_fit_check(eft=<budget fit>, hub="amarr")` · 96.1M ISK to replace. Demo Pilot can fly it now.

**Keep the Confessor.** Spend 3.56M ISK on Heat Sink II, 200mm Steel Plates II, Small Armor Repairer II and 1MN Afterburner II. Keep 50 of your 492 nanite paste aboard. Sharpshooter DPS goes from 449 to 439, Defense EHP from 11.1k to 10.9k, and cap is stable at 39%. Rep drops from 94 to 76 EHP/s and Propulsion speed from 943 to 835 m/s. Amarr buy orders quote 149.8M ISK before tax for the four takeoffs.

For other owned ships, `eve_me_ships(view="eligibility")` checks hull and module requirements. Use `view="inventory"` with `itemId` and `detail="eft"` to export a fit.

### Compare VNI fits

> How does my Confessor compare with recent Vexor Navy Issue fits?

- `eve_computer(action="status")` · Demo Pilot in Amarr.
- `eve_fit_stats(fit="current", skills="mine")` · 11k EHP in Defense and 337 paper DPS with Conflag.
- `eve_duel(ship="Vexor Navy Issue")` · Three recent VNI loss fits, each with a scram.
- For a recorded encounter, use `eve_computer(action="debrief")` to find its ID, then `eve_computer(action="fight", id=<encounter ID>)`. Use `eve_logs_gamelog(view="summary")` for session totals.

The three sampled fits have 26–30k EHP against the Confessor’s damage mix. One has a neutralizer. The tank-time estimates use constant repair rates. In Amarr, aggressing without a legal PvP flag brings CONCORD.

### Haul from Amarr to Jita

> I've got 100M and 5,000 m³ of cargo. What's worth hauling from Amarr to Jita right now? If it's worth the trip, set my destination.

- `eve_me_market_fees(location_id=60003760)` · 7.5% sales tax at Jita 4-4.
- `eve_haul_planner(from="amarr", to="jita", budget=100000000, cargo=5000)` · Four SARO Enforcement Boosters, 4 m³ (30 Nov 2026).
- `eve_get_market_orders(regionId=10000002, typeId=98137, locationId=60003760, orderType="buy")` · Jita bid at 13.89M ISK for up to 14.
- `eve_route_danger(view="risk", character="Demo Pilot", origin="Amarr", destination="60003760", flag="shortest")` · 11 jumps via Ahbazon (0.4), with zero reported PvP kills there in three hours.
- After you approve that path and its low-sec jumps, `eve_set_destination(character="Demo Pilot", destination="60003760", checkedRoute=<summary.checked_route>, allowInsecureRoute=true)` sets the checked path. For a long path, pass `summary.checked_route_ref` as `checkedRouteRef`.

**Take the four boosters in your Council Diplomatic Shuttle.** They fit in its 10 m³ hold. Spend 36.136M ISK in Amarr VIII and instant-sell at Jita 4-4 for 15.257M ISK profit after sales tax.

## Route & gates

- Compare **Shortest** and **Safer** by jump count, security and gate reports.
- Check which side of the gate the report covers, its source and age, and how many kills it counts over what span.
- The phone's green **NO KILLS** cue means every listed gate has killfeed coverage and no kills were reported in the checked window.
- Choose **Watch only** to get warnings on the route you picked and keep your in-game waypoints.
- Gate reports from watched intel channels feed route warnings. System intel from those channels goes to the **Inbox**.
- On Windows, use **Settings → Alerts → Intel channels** to match channel names, add system aliases, or paste a sample line to see how the board reads it.
- Set `"SystemReports": true` in `computer.json` for a report when you enter a system. It shows reported player kills and adds the ESI hourly totals when available.
- Ask `eve_wormhole_shortcut` for a route through Thera or Turnur. It gives the entry signature and the signature to scan inside the hub for your exit, when available.

![Shortest and Safer routes from Amamake to Dammalin, with evidence for a likely camp on the Gulmorogod side of the Amamake gate](docs/images/gate-evidence.png)

## Combat on your phone

- See **Scrambled**, **Pointed**, or **Under fire** from your combat log alongside upcoming gates. **Hull** appears when the estimate drops under 30 seconds. **Cap** appears when modules inferred active from the fit and combat log are projected to run the capacitor dry within 45 seconds.
- Check route progress, camp evidence and reroute decisions.
- Choose **LAN** or **Tailscale** under **Settings → Phone**, then select **Pair phone**. Scan the QR code or open the address and enter the four-digit PIN. LAN mode uses plain HTTP on your local network. Prefer Tailscale when connecting from outside your own network.
- Automatic away push is Windows-only.

<img src="docs/images/phone-tackle.png" width="400" alt="Paired phone showing a logged scram attempt, the hostile ship and the watched route">

## Fights

- Graph damage dealt and taken from your combat log, including fights you escape.
- Follow contact, tackle and your exit in the fight timeline. Review tank, hit quality, range, capacitor and NPC estimates after the fight. Tank estimates account for logged remote repairs on the layer they restored.
- Ask `eve_mission_plan` to compare incoming damage and tank time wave by wave for your fit. The planner keeps spawn ranges like “2–3” from the mission guide.

![Logged damage and a fight timeline showing contact with a Svipul, a scram attempt, and a jump out](docs/images/fight-review.png)

## Trading

- Compare **Reprice**, **Wait** and **Hold** with units ahead, recent fills and the estimated relist fee.
- Track realized P&L after fees across your trading alts.
- Compare hub quotes and check the gates for a haul from **Trading → Opportunities**. A haul quote goes stale as soon as a supporting order expires. Use **Quote** again before relying on its prices.

### Public contracts

Open **Trading → Opportunities → Contracts** on Windows to search for items, compare the price with the value of the contents, and open a listing in EVE. An Assistant can use `eve_contract_deals` to look near you and within three jumps of each selected hub.

Searches and contract watches default to **EVE Ref**. Its public contract snapshots include the contents and are published about every 30 minutes. The board filters the snapshot locally, and `eve_contract_deals` shows its age. Check the listing in EVE before accepting, since availability can change between snapshots.

To switch sources, use **Settings → Characters → Contract source** on Windows, set `"ContractSource": "Esi"` in `computer.json`, or call `eve_computer_write` with `action="configure"` and `contractSource="Esi"`. Use `EveRef` to switch back.

In ESI mode, the board prefetches contracts around Jita and Amarr in the background. Searches in busy areas or across many systems can return partial results for hours, so check the reported coverage. If results say **Board paused**, resume the board to continue fetching.

## Alts & timers

- Add characters and mark your trading alts in **Settings → Characters**.
- See skill queue, industry, PI and contract deadlines across signed-in characters.
- Important war, attack, kill and structure notifications for watched alts appear in **Inbox** and **History** with the alt's name. They require notification access for the alt.
- Open an undercut or outbid in **Timers** to jump to that order in **Trading**.

## Assistant on the board

- Use **Copy question** on a fight, scan, order or haul, then paste it into your Assistant.
- The default MCP profile lists flight tools and actions. Use `eve_lookup` for sourced answers, with `detail="wiki_results"` to find EVE University articles or `detail="wiki_text"` to read the top article's extract. Use `eve_tool_index` to find other tools and get their call syntax.
- Use `eve_build_cost` to estimate a blueprint's materials and job cost, or `eve_get_sovereignty` to check who holds a system.
- Read saved debriefs in **Fights** and haul plans in **Trading**. Receipts show who set a destination or changed a watch and what happened.
- Arm an assistant’s camp watch in **Route**. The board sends matches to the PC, phone, or both while your assistant is closed.

Set `EVEBC_MCP_CATALOGUE=native` in the MCP server environment at startup to list every enabled tool directly. Both profiles accept comma-separated canonical names in `EVEBC_MCP_ALLOW` and `EVEBC_MCP_DENY` to restrict discovery and calls. Use native if your client applies per-read-tool rules by name. The Abyss fit check and run reports are alpha and off by default (`Abyss:Enabled` in `appsettings.json`).

## Is it allowed?

Log-driven features such as tackle cues, fight reviews and autopilot detection require the EVE client language to be set to English. The app reads EVE’s own log files and uses CCP’s official ESI for waypoints. [Project scope](CONTRIBUTING.md#game-client) · [CCP’s ESI waypoint example](https://developers.eveonline.com/blog/explore-eves-data-using-the-esi-ui) · [CCP third-party policies](https://support.eveonline.com/hc/en-us/articles/8564030965660-Third-Party-Policies)

## Privacy

- The app stores its data and reads game logs locally. On Windows, revoke paired phones in **Settings → Phone**.
- Windows DPAPI encrypts refresh tokens for your Windows user. On macOS, `tokens.json` contains readable refresh tokens and has `0600` permissions. Access tokens stay in memory.
- EVE-CYNO camp cross-checks send only region names. Matching to your watched gates happens on your computer.
- Your MCP client receives the tool results it requests, including chat lines from log tools. The client controls what goes to its provider. [Data access and outgoing connections](SECURITY.md)

## Build

For macOS, see [Mac quick start](#mac-quick-start). Windows builds require the .NET 10 SDK. [Development and test data](CONTRIBUTING.md)

```powershell
dotnet build EveBoardComputer.sln -c Release
dotnet test EveBoardComputer.sln -c Release
dotnet publish src/EveBoardComputer -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
```

## Credits

- Original ESI tool layer from [pfh59/eve-mcp-server](https://github.com/pfh59/eve-mcp-server).
- Abyss room observations from [Abyssal.Space](https://abyssal.space/) by ShiVAs, with a T0 cross-check from [QSNA](https://www.qsna.eu/eve/abyss).
- Game data from CCP’s ESI, Static Data Export and Monthly Economic Report. Kill and pilot intel from zKillboard, EVE-KILL and killmail.stream, with camp cross-checks from EVE-CYNO. Public contract snapshots from EVE Ref. Market data from Fuzzwork, Mokaam and EVE Tycoon. Wormhole data from EVE-Scout, Pathfinder and WormholeSystems. [Data sources and licenses](NOTICE.md)
- Reference text from the [EVE University wiki](https://wiki.eveuniversity.org) under [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/).
- Voices: [Kokoro](https://huggingface.co/hexgrad/Kokoro-82M) via [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx). Source is MIT; the built app includes eSpeak NG, so the app as a whole is GPL-3.0. [Details](NOTICE.md)

<sub>© 2014 CCP hf. All rights reserved. “EVE”, “EVE Online”, “CCP”, and all related logos and images are trademarks or registered trademarks of CCP hf.</sub>
