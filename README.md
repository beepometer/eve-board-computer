<p align="center">
  <img src="src/EveBoardComputer/Assets/app-256.png" width="120" height="120" alt="EVE Board Computer logo">
</p>

<h1 align="center">EVE Board Computer</h1>

<p align="center">
  A Windows companion for EVE Online that warns you about gate camps, sends tackle cues to your phone, and helps you review fights and manage trades across your alts.
</p>

<p align="center">
  <a href="https://github.com/beepometer/eve-board-computer/releases"><strong>Windows x64 releases</strong></a> ·
  <a href="#quick-start">Quick start</a> ·
  <a href="#features">Features</a>
</p>

- **Make the gate call.** See what was reported, which side of the gate it was on, and how fresh the evidence is.
- **See how the fight unfolded.** Follow incoming and outgoing damage from your combat log, even when nobody dies.
- **Decide which undercuts to chase.** See estimated relist fees and units ahead before changing an order.
- **Triage every alt.** See deadlines and order exceptions together in one Inbox.

![EVE Board Computer Home on Windows beside the Intel tab on a paired phone](docs/images/desktop-home-phone-intel.png)

## Quick start

1. **Download.** Get `eve-board-computer-win-x64.zip` from [Releases](https://github.com/beepometer/eve-board-computer/releases), extract it, and run `eve-board-computer.exe`. The tray icon opens the board. For a source checkout, see [Build](#build).
2. **Sign in with EVE.** Choose **Connect EVE** on first run and complete EVE SSO in your browser. Add more characters under **Settings → Characters**.
3. **Check a route.** On Home, choose **Check route**, enter an origin and destination, and compare the gate evidence. Use **Watch only** or **Set destination & watch** to follow the route.
4. **Pair your phone.** Go to **Settings → Devices → Pair phone**. Open the shown address or scan the QR code on your phone, then enter the 4-digit PIN.

## Features

### Travel

- **Compare the shortest route and a detour.** See the extra jumps, worst observed gate, and coverage side by side before you undock.
- **Read the gate evidence.** See arrival or departure side, age, and source. Reports can come from zKillboard, a configured intel channel, or your own logs.
- **Spot signs of dispersal.** See when the same attackers are active elsewhere or how long it has been since the last report in a camp streak.
- **Watch what you plan to fly.** Use **Watch only** to get alerts without setting waypoints, or set your destination through ESI and watch the route.
- **Get rerouted around camps automatically.** On a route set by the app, a camp on a gate ahead updates your EVE waypoints to a detour with less evidence of danger, docked or in space, and tells you what changed: *Rerouted · Avoided Alkabsi / Sarum Prime gate · +5 jumps*. One tap on **Stop** keeps the current route and stops further changes; a switch in Settings turns it off everywhere.

![Route check from Amamake to Rens comparing the shortest route and a detour, with gate evidence and Watch only](docs/images/gate-evidence.png)

### Combat

- **Catch tackle and contact cues on your phone.** The **Now** tab shows logged player contact, warp disruption attempts, and scram attempts as they come in.
- **Review the fight from your own logs.** Graph incoming and outgoing damage and line it up with contact, tackle attempts, and your exit. The graph works even without a killmail.
- **Share the debrief.** Copy a fight summary and choose whether it includes your pilot, ship, and location.

![Logged damage graph and Copy summary on desktop alongside a scram attempt cue on phone Now](docs/images/fight-review.png)

### Intel

- **Paste Local from the clipboard.** Flag known pilots and see what the available intel says about them.
- **Compare d-scans.** See ships added or removed between scans and pick out combat probes.
- **Work probe results.** Match sigs across scans and see site groups, including wormholes and combat sites.
- **Bring your intel channels.** Configure channel name matches and system aliases such as `TMA = Tama`. Test a pasted line to see how it will appear in route intel.

![Desktop Scans with d-scan ship changes, a Local pilot flag, and Probe site groups](docs/images/intel-scans.png)

### Trading

- **Triage orders across characters.** Use **Reprice / Wait / Hold** with the estimated relist fee, units ahead, and recent fills to decide whether an undercut is worth chasing.
- **Read the realized P&L ledger.** See trade results after fees and spot missing cost basis or wallet-journal gaps.
- **Compare hubs and plan the haul.** Check quotes across hubs and send a haul opportunity to **Route** to inspect the gates on the way.
- **Check contracts against their contents.** Find item-exchange contracts priced below the estimated value of their parts and open the contract in EVE to review it.

![Trading Orders for Demo Pilot with Reprice, Hold and Wait, units ahead and estimated relist fee](docs/images/trading-orders.png)

### Alts

- **See what comes due first.** Inbox groups skill queue, industry, PI, and contract deadlines by signed-in character.
- **Catch order exceptions on every character.** See undercuts, outbids, and expiries with the pilot and station attached.
- **Jump to the right order.** Open an exception from Inbox to review that character’s order in Trading.

![Desktop Inbox showing deadlines and order exceptions for Demo Pilot and Demo Trader](docs/images/alt-deadlines.png)

### Phone

- **Now** shows the active pilot, current cue, and the next watched gate.
- **Intel** brings watched-route evidence, nearby threats, and clipboard scans from your PC to your phone.
- **Inbox** keeps your alts’ deadlines, order exceptions, and recent events in reach.
- **Pair over LAN or Tailscale** with a 4-digit PIN from the running Windows app. Manage paired devices under **Settings → Devices**.

![Phone browser dashboard showing Now, Intel, and Inbox side by side](docs/images/phone-dashboard.png)

### AI assistants

- **Connect Claude, Codex, or any stdio MCP client.** Use **Settings → AI assistants** to set up a supported client or copy the launch command.
- **Ask about your live board.** An assistant can read your watched route and its gate evidence, recent fight reviews, and character deadlines and order exceptions.
- **Reads just work.** Read tools are marked read-only, so clients like Codex run them without asking each time.
- **Opt in to writes** for mail, contacts, fleet, and calendar, then grant the relevant EVE permissions for the character.

![AI assistants settings with Claude Code, Claude Desktop, Codex CLI, and write permissions](docs/images/ai-assistants.png)

<details>
<summary><strong>More screenshots</strong></summary>

**Inbox history** — Recent combat, route, and character events.

![Desktop Inbox history with sample events](docs/images/inbox-history.png)

**Settings** — Configure intel channels, aliases, and expiry, and test a report.

![Intel channel settings with the TMA alias and a sample report](docs/images/settings-intel-channels.png)

**Contract detail** — Compare the asking price with the estimated Jita value of the included items.

![Item-exchange contract with the assembled ship, parts estimate, and included items](docs/images/contract-detail.png)

**Scans on your phone** — Review the last clipboard scans and choose what to include in a shared summary.

<img src="docs/images/phone-scan-summary.png" width="380" alt="Phone Intel showing d-scan, Local and probe results with sharing controls">

**Pairing** — Scan the QR code or open the address and enter the PIN.

![Desktop pairing QR and demo PIN beside the phone pairing form](docs/images/phone-pairing.png)

</details>

## Is it allowed?

The app uses ESI and EVE’s own log files for game access, with no input automation, memory reading, or screen scraping.

## Privacy

- The Windows app stores its data and reads game logs locally. A paired phone connects to your running PC over LAN or Tailscale.
- Windows DPAPI encrypts EVE refresh tokens for the current Windows user. Access tokens stay in memory.
- A connected AI assistant receives the results of the MCP tools it calls, which can include chat lines. The MCP client and its provider handle any data sent onward.

See the outgoing connection list in [SECURITY.md](SECURITY.md#outgoing-connections).

## Build

Requires Windows and the .NET 10 SDK. Test data and app modes are documented in [CONTRIBUTING.md](CONTRIBUTING.md).

```powershell
dotnet build EveBoardComputer.sln -c Release
dotnet test EveBoardComputer.sln -c Release
dotnet publish src/EveBoardComputer -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```

## Credits

- The original ESI tool layer came from [pfh59/eve-mcp-server](https://github.com/pfh59/eve-mcp-server).
- Game data comes from CCP’s ESI, Static Data Export, and Monthly Economic Report. Kill and pilot intel, market data, and wormhole data draw on [zKillboard](https://zkillboard.com), [EVE-KILL](https://eve-kill.com), [Fuzzwork](https://market.fuzzwork.co.uk), [Mokaam](https://www.mokaam.dk), [EVE Tycoon](https://evetycoon.com), [EVE-Scout](https://www.eve-scout.com), [Pathfinder](https://github.com/exodus4d/pathfinder), and [WormholeSystems](https://github.com/wormholesystems/wormholesystems).
- Reference text comes from the [EVE University wiki](https://wiki.eveuniversity.org), licensed [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/).

See [NOTICE.md](NOTICE.md) for the full list of sources and dependencies.

<sub>© 2014 CCP hf. All rights reserved. “EVE”, “EVE Online”, “CCP”, and all related logos and images are trademarks or registered trademarks of CCP hf.</sub>
