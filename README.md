# EVE Board Computer

Route intel, tackle alerts, and pilot deadlines for EVE Online, on your PC and phone.

![EVE Board Computer showing desktop Home and phone Intel](docs/images/board-computer.png)

## Download

Windows x64 · [Releases](https://github.com/beepometer/eve-board-computer/releases) · [First release pending](https://github.com/beepometer/eve-board-computer/issues/33).

## Features by playstyle

### Travel
Watch your route and get a warning before jumping into a likely gate camp.
Check gate reports and recent kills along the way.

### Combat
Catch point, scram, and web cues from your combat log.
Review the last fight with the event timeline, logged damage, and available killmails.

### Intel
Paste Local, d-scan, and probe results for pilot intel, ship changes, and sig matches.
Check nearby threats, your route, and scans on your phone.

### Trading
Track undercuts, outbids, and order deadlines across trading alts.
Review realized P&L and research market opportunities.

### Alts
See skill queue, industry, and contract deadlines across characters in Inbox.
Switch the followed pilot when you swap alts.

### AI assistants (MCP)
Ask Claude, Codex, or another local MCP client for a sitrep, fit check, or market analysis.
Use **Settings → AI assistants** to add the server, get the Claude Desktop bundle, or copy the launch command.
For example prompts and tool names, see the [strategist prompt](docs/strategist-prompt.md).

**Settings** · Pair a phone under **Devices** or opt in to speech under **Notifications**.

## Is it allowed?

The app interacts with EVE through ESI and game logs only. No input automation, memory reading, or screen scraping.

## Privacy

- Game logs are read locally. App data lives in `%LOCALAPPDATA%\EVE Board Computer`.
- CCP SSO uses PKCE. Windows DPAPI encrypts refresh tokens for your Windows account.
- No telemetry. See the network connections and MCP data access in [SECURITY.md](SECURITY.md).

## Build

Requires Windows and the .NET 10 SDK. See [test data and app modes](CONTRIBUTING.md).

```powershell
dotnet build EveBoardComputer.sln -c Release
dotnet test EveBoardComputer.sln -c Release
dotnet publish src/EveBoardComputer -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```

## Credits

Built on [pfh59/eve-mcp-server](https://github.com/pfh59/eve-mcp-server). Wormhole statics from [Pathfinder](https://github.com/exodus4d/pathfinder).
Distributed under the [MIT license](LICENSE). Data sources and dependencies are listed in [NOTICE.md](NOTICE.md).

<sub>EVE Online and the EVE logo are the registered trademarks of CCP hf. All rights are reserved worldwide. All other trademarks are the property of their respective owners. EVE Online, the EVE logo, EVE and all associated logos and designs are the intellectual property of CCP hf. All artwork, screenshots, characters, vehicles, storylines, world facts or other recognizable features of the intellectual property relating to these trademarks are likewise the intellectual property of CCP hf. CCP hf. has granted permission to EVE Board Computer to use EVE Online and all associated logos and designs for promotional and information purposes but does not endorse, and is not in any way affiliated with, EVE Board Computer. CCP is in no way responsible for the content on or functioning of this software, nor can it be liable for any damage arising from its use.</sub>
