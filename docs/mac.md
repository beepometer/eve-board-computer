# macOS

EVE Board Computer requires macOS 14 or later. Download `eve-board-computer-osx-arm64.zip` for Apple Silicon or `eve-board-computer-osx-x64.zip` for Intel from [GitHub Releases](https://github.com/beepometer/eve-board-computer/releases/latest). Extract the ZIP and move **EVE Board Computer.app** to **Applications**.

## First launch

Double-click **EVE Board Computer** in Finder. If macOS says it can’t check the app for malicious software, click **Done**. Within an hour, go to **Apple menu → System Settings → Privacy & Security** and scroll to **Security**. Click **Open Anyway** for EVE Board Computer, then click **Open** in the confirmation prompt. Authenticate if asked. macOS remembers the exception for that copy of the app. [Apple Support](https://support.apple.com/en-us/102445)

The board opens from Finder. Close its window to keep it running in the menu bar. Use **Open** or **Quit** from the status icon menu.

## Data and EVE sign-in

App settings, caches, and board data are in `~/Library/Application Support/EVE Board Computer`. The app reads EVE logs from `~/Documents/EVE/logs` by default. `EVEBC_DATA` overrides the app data location for command-line launches.

Use **Settings → Characters → Connect EVE** to sign in with CCP in your browser. Refresh tokens are stored in your default Keychain under `com.eve-board-computer.eve-logins`. If the Keychain is locked, unlock it and choose **Retry Keychain** in Characters. Use the same installed executable for the board and MCP so both can access the Keychain item.

## Assistant and terminal modes

Use **Settings → Assistant** to set up Claude Code or Codex. For another MCP client, use **Copy command**, or configure the client to run this executable with `--mcp`.

```sh
"/Applications/EVE Board Computer.app/Contents/MacOS/eve-board-computer" --mcp
```

Use the same path with `--computer` to run the headless engine or `--pair-phone` to get a one-time PIN from the running engine.

## Build from source

With the .NET 10 SDK installed, run these commands from the repository root.

```sh
dotnet build EveBoardComputer.sln
dotnet src/EveBoardComputer/bin/Debug/net10.0/eve-board-computer.dll --desktop
```
