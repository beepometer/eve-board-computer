<p align="center">
  <img src="src/EveBoardComputer/Assets/app-256.png" width="110" height="110" alt="EVE Board Computer logo">
</p>

<h1 align="center">EVE Board Computer</h1>

<p align="center"><b>A board computer for your ship in EVE Online.</b><br>
It watches the gates ahead of you, warns you about camps and tackle, reviews your fights,<br>
and keeps your orders and timers in one place.</p>

<p align="center">
  <a href="https://github.com/beepometer/eve-board-computer/releases/latest"><img src="https://img.shields.io/github/v/release/beepometer/eve-board-computer?label=download&color=d9a441" alt="Download the latest release"></a>
  <img src="https://img.shields.io/badge/Windows%20%C2%B7%20macOS%20%C2%B7%20Linux-2b3440" alt="Windows, macOS and Linux">
  <img src="https://img.shields.io/badge/price-free-2b3440" alt="Free">
  <img src="https://img.shields.io/badge/telemetry-none-2b3440" alt="No telemetry">
  <a href="https://mcprush.com/to/eve-board-computer-mcp?ref=badge"><img src="https://mcprush.com/badge/eve-board-computer-mcp/score.svg" alt="EVE Board Computer MCP on mcprush: security grade A"></a>
</p>

![The board: a camp warning on the route ahead, the watched route, the next deadlines, orders that need a look and the last fight](docs/images/board.png)

## What you get

- **Gate camp warnings on your route.** Kill reports and intel channels are matched to the gates ahead of you. [Route & gates](#route--gates)
- **Autopilot that stops before a camp.** When a camp is reported on the next gate, the board stops your autopilot and tells you to hold. If a safe detour exists, it sets it for you. [Camps on autopilot](#camps-on-autopilot)
- **Tackle and danger on your phone.** Scrambled, pointed, under fire, hull and cap running out, next to the gates ahead. [Phone board](#phone-board)
- **Local and D-scan read for you.** Copy Local, D-scan or probe results in EVE and see who is dangerous and what they fly. [Scans](#scans)
- **A review of every fight.** Damage in and out, tackle, tank and your exit, from your own combat log. [Fights](#fights)
- **Orders, hauls and contracts.** What to reprice, what is worth hauling, which contracts are under value. [Trading](#trading)
- **One list of deadlines for all your alts.** Skill queues, industry, PI, contracts, wars. [Timers](#timers--alts)
- **Your game state for an AI assistant, if you use one.** Claude, Codex or any MCP client can read the board and answer with your real fit, skills and market. [Assistant](#assistant-optional)

It is free and open source. It uses CCP's official ESI and the log files your EVE client writes. It does not read the game's memory, send keys or clicks to it, or change its files. [Is it allowed?](#is-it-allowed)

## Install

**You need** an EVE client set to English, and nothing else to install. Downloads are on the [Releases](https://github.com/beepometer/eve-board-computer/releases/latest) page.

**Windows 10 or 11 (64-bit)**

1. Download `eve-board-computer-win-x64.zip` and extract it anywhere.
2. Run `eve-board-computer.exe`. The app is not code-signed, so Windows SmartScreen may stop it the first time: choose **More info → Run anyway**.

**macOS**

1. Download `eve-board-computer-osx-arm64.zip` (Apple Silicon) or `eve-board-computer-osx-x64.zip` (Intel), extract it and move **EVE Board Computer.app** to **Applications**.
2. Double-click it. The app is not notarized, so macOS will refuse the first time: click **Done**, open **System Settings → Privacy & Security**, scroll to **Security** and click **Open Anyway**, then **Open**. macOS remembers this for that copy of the app. [More on macOS](docs/mac.md)

**Linux (preview)**

Download `eve-board-computer-linux-x64.tar.gz`, extract it and run `./install.sh`. [More on Linux](docs/linux.md)

**Then, on any of them**

1. **Connect EVE.** Choose **Connect EVE** and sign in through CCP's EVE login in your browser. The first start also downloads EVE's static data in the background.
2. **Watch a route.** In **Route**, enter a destination and choose **Check**, then **Set destination & watch**.

The board lives in the system tray (the menu bar on a Mac) and keeps running when you close the window.

To check a download, compare its SHA-256 with the `.sha256` file next to it on the release page.

**Update:** download the new version and replace the old one. Your settings and logins live elsewhere and stay.<br>
**Remove:** quit from the tray icon and delete the app and its data folder ([where it is](docs/configuration.md#where-the-files-are)). To withdraw the app's access at CCP, use the [third-party applications page](https://community.eveonline.com/support/third-party-applications/).

## Route & gates

![Shortest and Safer routes side by side, with the evidence for a likely camp on one gate](docs/images/route.png)

- Compare **Shortest** and **Safer** by jumps, security and what was reported on each gate.
- Every warning shows its evidence: which side of the gate, the source, how old it is, how many kills over what span.
- **Watch only** warns you on the route you picked and leaves your in-game waypoints alone. **Set destination & watch** also sets the waypoints.
- Reports from your intel channels count too. Set the channels and system aliases in **Settings → Alerts → Intel channels**.
- Warnings appear on the board, as a desktop notification, on your phone, and spoken if you turn on **Speak urgent alerts**.

### Camps on autopilot

On a route the board set, a fresh camp report ahead of you does one of two things:

- **Camp brake:** if the camp is on your next gate and there is no way around, the board stops autopilot before you jump and tells you to hold. It cues you to go again once the warning clears and kill reports cover both sides of the gate.
- **Auto reroute:** if there is a detour that is covered by kill reports as well as your route and adds no low-sec or null-sec jumps, the board sets it as your waypoints.

Either way autopilot stops, because EVE disengages it whenever waypoints change. The board tells you when that happens and reminds you to re-engage. You decide when to go; the board never undocks, jumps or warps for you. Both switches are on the **Route** page.

<details>
<summary>How auto reroute decides</summary>

```mermaid
flowchart TD
    A["Set destination & watch with Auto reroute on"] --> B["Fresh camp report on a gate ahead"]
    B --> C{"Usable detour with comparable coverage<br/>and no extra low-sec or null-sec jumps?<br/>Reroute still allowed for this incident?"}
    C -->|Yes| D["Set detour waypoints when the routes are about to split"]
    C -->|No| E["Warn and keep the current route. Brake at the next gate if eligible."]
    D --> F["Show the avoided gate, jump change and Stop on PC and phone"]
```

- **Stop** turns off further reroutes for that route and keeps the current waypoints.
- If EVE keeps stopping at waypoints, turn off **Disable Autopilot at each Waypoint** in the game.
- Camp brake needs engaged autopilot and your permission for the board to set waypoints.

</details>

## Phone board

<table>
  <tr>
    <td valign="top" width="25%"><img src="docs/images/phone/flight.png" width="200" alt="On route: jumps left and the next gates"><br><sub>On route: jumps left and the next gates</sub></td>
    <td valign="top" width="25%"><img src="docs/images/phone/camp.png" width="200" alt="A camp on the next gate, with its evidence"><br><sub>A camp on the next gate, with its evidence</sub></td>
    <td valign="top" width="25%"><img src="docs/images/phone/reported.png" width="200" alt="A kill camp and an intel report ahead"><br><sub>A kill camp and an intel report ahead</sub></td>
    <td valign="top" width="25%"><img src="docs/images/phone/reroute.png" width="200" alt="Rerouted around a camp, with Stop"><br><sub>Rerouted around a camp, with Stop</sub></td>
  </tr>
  <tr>
    <td valign="top" width="25%"><img src="docs/images/phone/tackle.png" width="200" alt="Scrambled"><br><sub>Scrambled</sub></td>
    <td valign="top" width="25%"><img src="docs/images/phone/pointed.png" width="200" alt="Pointed"><br><sub>Pointed</sub></td>
    <td valign="top" width="25%"><img src="docs/images/phone/under-fire.png" width="200" alt="Under fire"><br><sub>Under fire</sub></td>
    <td valign="top" width="25%"><img src="docs/images/phone/scrambled-hull.png" width="200" alt="Scrambled, with hull and cap running out"><br><sub>Scrambled, with hull and cap running out</sub></td>
  </tr>
  <tr>
    <td valign="top" width="25%"><img src="docs/images/phone/hull.png" width="200" alt="Hull about to go"><br><sub>Hull about to go</sub></td>
    <td valign="top" width="25%"><img src="docs/images/phone/cap.png" width="200" alt="Capacitor about to run dry"><br><sub>Capacitor about to run dry</sub></td>
    <td valign="top" width="25%"><img src="docs/images/phone/alt-watch.png" width="200" alt="A camp near an alt"><br><sub>A camp near an alt</sub></td>
    <td valign="top" width="25%"><img src="docs/images/phone/alt-tackle.png" width="200" alt="An alt is scrambled"><br><sub>An alt is scrambled</sub></td>
  </tr>
</table>

Keep your phone next to the keyboard as a second screen.

- **Scrambled**, **Pointed** and **Under fire** as your combat log records them. **Hull** appears when you have under 30 seconds left, **Cap** when your capacitor is about to run dry.
- The route, jumps left and the next gates. Green **NO KILLS** means the gate was checked and nothing was reported, not that nobody looked.
- Camp evidence and reroute decisions, with **Stop**.

Pair under **Settings → Phone**: scan the QR code and enter the PIN. The phone needs to be on the same network as the computer, or on your [Tailscale](https://tailscale.com) network if you want it to work from anywhere.

**Notifications on the phone.** Over Tailscale with HTTPS turned on (**Settings → Phone → Enable HTTPS**), tap the bell on the phone board and the phone gets alerts while you are away from the keyboard, with no extra app. On an iPhone, add the board to the Home Screen first. Pick which alerts in **Settings → Alerts**.

<details>
<summary>More phone screens</summary>

<table>
  <tr>
    <td valign="top" width="25%"><img src="docs/images/phone/reroute-stopped.png" width="200" alt="Auto reroute stopped for this route"><br><sub>Auto reroute stopped for this route</sub></td>
    <td valign="top" width="25%"><img src="docs/images/phone/reroute-restored.png" width="200" alt="A waypoint change failed and the route was restored"><br><sub>A waypoint change failed and the route was restored</sub></td>
    <td valign="top" width="25%"><img src="docs/images/phone/event.png" width="200" alt="The detail behind a warning"><br><sub>The detail behind a warning</sub></td>
    <td valign="top" width="25%"><img src="docs/images/phone/undock-no-charges.png" width="200" alt="Undocked without charges"><br><sub>Undocked without charges</sub></td>
  </tr>
  <tr>
    <td valign="top" width="25%"><img src="docs/images/phone/docked.png" width="200" alt="Docked"><br><sub>Docked</sub></td>
    <td valign="top" width="25%"><img src="docs/images/phone/push-on.png" width="200" alt="Notifications on"><br><sub>Notifications on</sub></td>
    <td valign="top" width="25%"><img src="docs/images/phone/muted.png" width="200" alt="Alerts muted"><br><sub>Alerts muted</sub></td>
    <td valign="top" width="25%"><img src="docs/images/phone/pair.png" width="200" alt="Pairing a phone"><br><sub>Pairing a phone</sub></td>
  </tr>
</table>

</details>

## Scans

![Local, D-scan and probe results read from the clipboard](docs/images/scans.png)

Copy Local, D-scan or probe results in EVE, then choose **Analyze clipboard**. On Windows you can turn on **Watch EVE clipboard** and the board picks up each copy from your pilot's client by itself.

- **Local:** who arrived and left since your last copy, and which pilots have a dangerous record or are on your red list, with the ships they were last seen in.
- **D-scan:** ships by type, what appeared since the last scan, and combat probes.
- **Probe:** signatures and sites by kind.

## Fights

![A fight from the combat log: damage dealt and taken, tackle, and the exit](docs/images/fights.png)

- Every fight from your combat log, including the ones you got out of.
- Damage dealt and taken over time, with contact, tackle and your exit on the timeline.
- Estimates after the fight: how close your tank came, how well your guns were hitting and at what range, capacitor, and what your opponent's hull usually fits.

## Trading

![Orders that need a decision, with units ahead, recent fills and the relist fee](docs/images/trading.png)

- **Orders:** which orders were undercut or outbid, and whether to **Reprice**, **Wait** or **Hold**, with units ahead of you, your recent fills and the relist fee.
- **Performance:** realized profit after fees across your trading alts.
- **Opportunities → Hubs / Haul:** compare hub prices, quote a haul for your budget and cargo, and check the gates on the way.
- **Opportunities → Contracts:** search public contracts, compare the price with the value of the contents and open the listing in EVE. Contract data comes from EVE Ref and is refreshed about every 30 minutes, so check the listing before accepting.

## Timers & alts

![Deadlines, order exceptions and contract matches across characters](docs/images/timers.png)

- Add characters in **Settings → Characters** and mark your trading alts.
- Skill queue, industry, PI and contract deadlines for all of them in one list.
- War, attack, kill and structure notifications for your alts, with the alt's name.
- Undercut and outbid orders, and matches for your contract watches. Open one to jump to it in **Trading**.
- Optional push to your phone while you are away from the keyboard: from the phone board itself, or through an [ntfy](https://ntfy.sh) topic. Set it up in **Settings → Alerts**.

## Assistant (optional)

The board works without any AI. If you use Claude, Codex or another MCP client, connect it under **Settings → Assistant** and it can read your live game state and, with your approval, set destinations, save fits and more.

> **You:** My Confessor costs too much to lose. Make it cheaper but nearly as good.
>
> **Assistant:** Keep the Confessor. Swap four modules to Tech II for 3.56M ISK: DPS goes from 449 to 439, EHP from 11.1k to 10.9k, cap stays stable. The fit costs 96M ISK to replace instead of 402M, and you can fly it now.

> **You:** I've got 100M and 5,000 m³ of cargo. What's worth hauling from Amarr to Jita right now?
>
> **Assistant:** Four SARO Enforcement Boosters: 36.1M ISK in Amarr, 15.3M ISK profit in Jita after tax. 11 jumps through Ahbazon (0.4), no kills reported there in three hours. Set your destination?

- **Copy question** on a fight, scan, order or haul puts the facts on the clipboard, ready to paste into your assistant.
- An assistant can arm a camp watch in **Route**. The board keeps watching and alerts you after the assistant is closed.
- Receipts show what an assistant did: who set a destination or changed a watch, and what happened.

[Worked examples with the tool calls](docs/assistant.md) · [Tool list options](docs/configuration.md#assistant-tool-list)

## Is it allowed?

- **In-game actions go through ESI**, CCP's official API. Setting waypoints is [CCP's own ESI example](https://developers.eveonline.com/blog/explore-eves-data-using-the-esi-ui). The game decides what ESI may do, and you approve each permission at CCP's login.
- **What happens around you comes from files your client writes** (combat and chat logs), from what you copy to the clipboard, and from public kill reports.
- **Nothing touches the client.** No memory reading, no key or mouse input, no changed game files, no overlay. Autopilot stays EVE's own autopilot: the board only changes the waypoints, the same as setting a destination from a website.

[CCP's third-party policies](https://support.eveonline.com/hc/en-us/articles/8564030965660-Third-Party-Policies) · [Project scope](CONTRIBUTING.md#game-client)

## Privacy

- Your data stays on your computer. No account, no telemetry.
- Logins are EVE SSO refresh tokens, encrypted for your Windows user or kept in the macOS Keychain. On Linux they are a file only you can read. Remove a character in **Settings → Characters**.
- The app talks to CCP, to public kill and market services, and to nothing else. [Every outgoing connection](SECURITY.md#outgoing-connections)
- An assistant receives what it asks the board for, including chat lines from your logs. Where that goes next is up to the assistant you chose.
- Paired phones can be revoked in **Settings → Phone**. On the LAN the phone board uses plain HTTP, so use it on a network you trust.

## Questions

**Do I need an AI subscription?** No. Everything on this page except the Assistant section works on its own.

**Why does it ask for so many permissions at login?** Signing in asks once, per character, for read access to your character and corporation data (location, skills, wallet, assets, orders, industry, contracts, notifications, mail and more), plus two permissions to act: setting your destination and opening an order or contract in your client. That one approval covers everything the board does. An assistant asks separately, at the moment it needs it, before it can save fittings, send mail, or change contacts, fleets or calendar replies.

**Does it work with several clients at once?** Yes. Add each character, pick the one the board follows on **Ship**, and the others are watched as alts.

**My client is not in English.** Tackle cues, fight reviews and autopilot detection read the logs and need an English client. Routes, trading and timers work in any language.

**The warning said camp and there was nobody there.** Reports come from kills and chat, so they describe the recent past. Every warning shows its age and evidence so you can judge it.

**Where do I ask or report a bug?** [Open an issue](https://github.com/beepometer/eve-board-computer/issues).

## More

[Configuration](docs/configuration.md) · [macOS](docs/mac.md) · [Linux](docs/linux.md) · [Changelog](CHANGELOG.md) · [Security](SECURITY.md) · [Contributing and building](CONTRIBUTING.md)

```powershell
dotnet build EveBoardComputer.sln -c Release
dotnet test EveBoardComputer.sln -c Release
```

## Credits

- Original ESI tool layer from [pfh59/eve-mcp-server](https://github.com/pfh59/eve-mcp-server).
- Game data from CCP’s ESI, Static Data Export and Monthly Economic Report. Kill and pilot intel from zKillboard, EVE-KILL and killmail.stream, with camp cross-checks from EVE-CYNO. Public contract snapshots from EVE Ref. Market data from Fuzzwork, Mokaam and EVE Tycoon. Wormhole data from EVE-Scout, Pathfinder and WormholeSystems. [Data sources and licenses](NOTICE.md)
- Reference text from the [EVE University wiki](https://wiki.eveuniversity.org) under [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/).
- Voices: [Kokoro](https://huggingface.co/hexgrad/Kokoro-82M) via [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx). Source is MIT; the built app includes eSpeak NG, so the app as a whole is GPL-3.0. [Details](NOTICE.md)

<sub>© 2014 CCP hf. All rights reserved. “EVE”, “EVE Online”, “CCP”, and all related logos and images are trademarks or registered trademarks of CCP hf.</sub>
