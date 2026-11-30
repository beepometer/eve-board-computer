# EVE Board Computer

Check the next gate, catch tackle cues on your phone, and debrief the fight.

![Desktop Home beside phone Intel, with sample data for Demo Pilot](docs/images/desktop-home-phone-intel.png)

## Download

Windows x64 · [Releases](https://github.com/beepometer/eve-board-computer/releases)

## Features by playstyle

### Travel
Check your route and read gate evidence by side, age, and feed coverage.
Track signs of camp dispersal, compare a detour, or use **Watch only** to follow a route without setting a destination.

<img src="docs/images/gate-evidence.png" alt="Watched route with gate reports, side, age, and coverage" width="600">

### Combat
Get point, scram, web, and player contact cues from your combat log.
Review logged damage on a graph even without a killmail, then copy a shareable fight summary.

<img src="docs/images/fight-review.png" alt="Fight review with incoming and outgoing damage from Demo Pilot’s combat log" width="600">

### Intel
Paste Local, d-scan, and probe results for pilot flags, ship changes, and sig matches.
Follow intel channels for reports along your route.

### Trading
Weigh **Reprice / Wait / Hold** against the estimated relist fee and track realized P&L after fees in the ledger.
Compare hubs, send a haul to Route, and catch contracts priced below their parts.

<img src="docs/images/trading-orders.png" alt="Trading Orders with reprice, hold, and wait verdicts and an estimated relist fee" width="600">

### Alts
See skill queue, industry, PI and contract deadlines for every signed-in character in Inbox.
Catch undercuts, outbids, and order expiries there too.

### Phone
Open **Now / Intel / Inbox** over LAN or Tailscale.
Pair with a 4-digit PIN.

### AI assistants (MCP)
Connect Claude, Codex, or any stdio MCP client under **Settings → AI assistants**.
Assistants see the live route, your last fight and every character's exceptions, not just public ESI. Read tools are marked read-only; mail, contact, fleet and calendar writes are opt-in.

## Is it allowed?

Game access uses ESI and EVE’s own logs only, with no input automation, memory reading, or screen scraping.

## Privacy

- Game logs are read locally, and app data is stored on your PC.
- Windows DPAPI encrypts refresh tokens for your Windows account.
- Connected assistants receive MCP tool results, which can include chat lines. The client and its provider handle any data sent onward. See [SECURITY.md](SECURITY.md#outgoing-connections) for outgoing connections.

## Build

Requires Windows and the .NET 10 SDK. See [CONTRIBUTING.md](CONTRIBUTING.md) for test data and app modes.
```powershell
dotnet build EveBoardComputer.sln -c Release
dotnet test EveBoardComputer.sln -c Release
dotnet publish src/EveBoardComputer -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```

## Credits

Built on [pfh59/eve-mcp-server](https://github.com/pfh59/eve-mcp-server). Wormhole statics from [Pathfinder](https://github.com/exodus4d/pathfinder).
Data: CCP (ESI, SDE), [zKillboard](https://zkillboard.com), [Fuzzwork](https://market.fuzzwork.co.uk), [EVE-Scout](https://www.eve-scout.com), [EVE University wiki](https://wiki.eveuniversity.org) (CC BY-SA). See [NOTICE.md](NOTICE.md).

<sub>© 2014 CCP hf. All rights reserved. “EVE”, “EVE Online”, “CCP”, and all related logos and images are trademarks or registered trademarks of CCP hf.</sub>
