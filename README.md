<p align="center">
  <img src="src/EveBoardComputer/Assets/app-256.png" width="128" height="128" alt="EVE Board Computer logo">
</p>

<h1 align="center">EVE Board Computer</h1>

<p align="center">
  An EVE Online companion for Windows that watches your routes, reads your combat logs, and connects an AI assistant to your character data.
</p>

- **[Your autopilot steers around gate camps](#your-autopilot-steers-around-gate-camps).** Set a route and get a detour when a camp appears ahead.
- **[Ask an AI that knows EVE and your characters](#ask-an-ai-that-knows-eve-and-your-characters).** Check a fit, run a duel, or price a haul in the same conversation.

[Windows x64 releases](https://github.com/beepometer/eve-board-computer/releases) · [Quick start](#quick-start)

## Your autopilot steers around gate camps

Autopilot will take a loaded hauler through a camp that wasn’t there when you plotted the route. On your first haul, that’s an expensive way to find out what’s on the other side.

Choose **Set destination & watch** in EVE Board Computer. If a camp shows up on a gate ahead and the app finds a detour with less evidence of danger, it changes your in-game autopilot waypoints through ESI. It works while you’re docked or in space, and a reroute never adds low-sec to your route.

You’ll see a notice like **Rerouted · Avoided Auga / Amamake gate · +2 jumps · -1 low-sec** on your PC and paired phone. Tap **Stop** once to keep the current waypoints and stop further changes.

![Demo Pilot sets a route, gets a reroute notice on PC and phone, and stops further changes](docs/images/autopilot-camp-detour.gif)

## Ask an AI that knows EVE and your characters

A fit check starts in Pyfa. Sizing up the other pilot sends you to zKillboard. For a haul, it’s market tabs and a spreadsheet before you know what’s left after tax.

Connect Claude, Codex, or any stdio MCP client. Ask it to simulate a fit, run a duel, or price a haul after tax. With the relevant EVE scopes, it can read your skills, assets, and orders. It can also check your live route and pull up your last fight.

These replies came from a live Codex run with the app’s MCP tools. The fitting paste is shortened, and the haul uses the market quotes from that run.

![Codex + EVE Board Computer conversation showing a Vexor fit check, a Confessor versus Vexor Navy Issue duel, and a Jita to Amarr haul](docs/images/codex-eve-exchanges.png)

<details>
<summary><strong>Fit check · Vexor for L3 Guristas</strong></summary>

**Pilot prompt**

> Is this fit good for level 3 security missions against Guristas? Answer in 5 short lines with the numbers that matter (EHP, DPS, cap stability, weak resists) and one concrete improvement. Assume all skills at V.\
> [Vexor, L3 Guristas]

**Codex**

Fix before undocking for L3 Guristas. You have 5 highs for 4 slots. Drop one blaster.\
All V preview gives 11,494 Guristas EHP and 337.3 drone DPS. Blasters had no ammo specified.\
Cap is stable at 62.9%. The sim skipped the obsolete membrane name.\
Armor resists are 35% thermal, 70.8% kinetic, and 10% explosive. Guristas hit thermal and kinetic.\
Fit a Thermal Armor Hardener II in the membrane slot for 14,300 Guristas EHP and 70.8% thermal resist.

</details>

<details>
<summary><strong>Duel · Confessor vs. Vexor Navy Issue</strong></summary>

**Pilot prompt**

> A Confessor and a Vexor Navy Issue meet on a low-sec gate, both reasonably fitted. Who is likely to win and why? Use a duel simulation if you have one. 5 short lines with the numbers.

**Codex**

**Vexor Navy Issue favored** if both commit. The sim gives the 1MN Confessor a **13% win chance (2–39%)** across 3 fits.\
The two MWD brawlers dictate **7.5–10 km** at **1,953 m/s** versus the Confessor’s **691 m/s** in Defense mode.\
At those ranges, the VNI applies **181–226 DPS** versus **46–163 DPS** from the Confessor.\
The brawlers bring **30,197 EHP** versus **10,796–10,933 EHP**. Scram plus web or neuts seals the edge.\
The Confessor’s best play is to stay out of tackle. Gate guns can change the fight if one pilot aggresses illegally.

</details>

<details>
<summary><strong>Haul · Jita to Amarr after tax</strong></summary>

**Pilot prompt**

> I have 100M ISK and a hauler with 5,000 m3. What is the best single haul from Jita to Amarr right now, after sales tax? 5 short lines: item, units, buy cost, profit, and the worst gate on the way.

**Codex**

**Item** · Light Compact Entropic Disintegrator\
**Units** · 4 (20 m³)\
**Buy cost** · 31,000,000 ISK\
**Profit** · 4,338,700 ISK after 7.5% sales tax\
**Worst gate to watch** · Jita → Ikuchi. Jita had 1 stargate kill in 3 hours. Exact gate unconfirmed.

</details>

## Tackle on your phone

- See player contact, warp disruption attempts, and scram attempts in **Now** as your combat log records them.
- Check who the cue came from and the ship and system when available.
- Keep **Now** open on a paired phone over LAN or Tailscale while you fly.

<img src="docs/images/phone-tackle.png" width="400" alt="Demo Pilot’s phone Now tab showing a scram attempt from a Svipul">

## Fight review from your own logs

- Review incoming and outgoing damage from your combat log, even when there’s no killmail.
- Line up logged damage with player contact, tackle attempts, and your exit. The graph marks gaps in killfeed coverage.
- Copy a debrief with your choice of pilot, ship, and location fields.

![Demo Pilot’s fight review with logged damage, tackle attempt markers, and Copy summary](docs/images/fight-review.png)

## Trading

- Decide whether to **Reprice / Wait / Hold** with the estimated relist fee, units ahead, and recent fills in view.
- See realized P&L after fees, with gaps flagged when cost basis or wallet-journal data is missing.
- Compare hub quotes and send a haul to **Route** to check the gates before moving stock.

![Order decisions, units ahead, relist fee, and realized P&L for Demo Pilot in Trading](docs/images/trading-orders.png)

## Alts in one Inbox

- See skill queue, industry, PI, and contract deadlines for every signed-in character.
- Catch undercuts, outbids, and order expiries with the pilot and station attached.
- Open an order exception to review the matching character and order in Trading.

![Inbox deadlines and order exceptions for Demo Pilot and Demo Trader](docs/images/alt-deadlines.png)

## Quick start

1. **Download.** Get `eve-board-computer-win-x64.zip` from [Releases](https://github.com/beepometer/eve-board-computer/releases), extract it, and run `eve-board-computer.exe`. The tray icon opens the board. For a source checkout, see [Build](#build).
2. **Sign in with EVE.** Choose **Connect EVE** on first run and complete EVE SSO in your browser. Add more characters under **Settings → Characters**.
3. **Check a route.** On Home, choose **Check route**, enter an origin and destination, and compare the gate evidence. Use **Watch only** or **Set destination & watch** to follow the route.
4. **Pair your phone.** Go to **Settings → Devices → Pair phone**. Open the shown address or scan the QR code on your phone, then enter the 4-digit PIN.

<details>
<summary><strong>Full feature list</strong></summary>

- **Travel.** Compare shortest route and detour by jump count, worst observed gate, and coverage. Gate reports show side, source, age, and signs of camp dispersal. **Watch only** follows a route without setting waypoints. App-set routes can reroute around camps. Turn **Auto reroute** off under **Settings → Notifications**.
- **Combat.** Get player contact and tackle attempt cues. Review your logged damage graph and timeline, then copy a fight summary with the fields you choose.
- **Intel.** Paste Local to flag known pilots, compare d-scans for ship changes and combat probes, and match probe sigs across scans. Set intel channel name matches and aliases such as `TMA = Tama`, then test a pasted report.
- **Trading.** Review orders across characters, price a relist, and track realized P&L. Compare hubs, plan hauls, and check item-exchange contracts against the estimated value of their parts.
- **Alts.** Follow each character’s deadlines, contract watch matches, order exceptions, and recent events from Inbox.
- **Phone.** Pair with a 4-digit PIN over LAN or Tailscale. **Now** shows the followed pilot, current cue, and next watched gate. **Intel** shows route evidence, threats, and scans. **Inbox** shows deadlines, order exceptions, and recent events.
- **AI assistants.** Set up Claude, Codex, or another stdio MCP client under **Settings → AI assistants**. Clients can auto-approve read tools using their read-only hints. Mail, contact, fleet, and calendar writes require opt-in and EVE authorization.

</details>

<details>
<summary><strong>More screenshots</strong></summary>

**Desktop and phone**

![Desktop Home and phone Intel for Demo Pilot](docs/images/desktop-home-phone-intel.png)

**Route evidence**

![Route check comparing the shortest route and a detour, with gate age and coverage](docs/images/gate-evidence.png)

**Clipboard scans**

![Desktop d-scan, Local, and probe analysis](docs/images/intel-scans.png)

**Phone dashboard**

![Phone dashboard with Now, Intel, and Inbox side by side](docs/images/phone-dashboard.png)

**AI assistant setup**

![Claude Code, Claude Desktop, Codex CLI, and other MCP client setup](docs/images/ai-assistants.png)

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
