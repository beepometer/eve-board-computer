# EVE Board Computer on macOS

macOS runs the engine without the desktop board. Use the phone board or an Assistant for live status.

## Build and start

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
