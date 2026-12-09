# macOS

EVE Board Computer requires macOS 14 or later. Download `eve-board-computer-osx-arm64.zip` for Apple Silicon or `eve-board-computer-osx-x64.zip` for Intel from [GitHub Releases](https://github.com/beepometer/eve-board-computer/releases/latest). Extract the ZIP and move **EVE Board Computer.app** to **Applications**.

## First launch

Double-click **EVE Board Computer** in Finder. If macOS says it can’t check the app for malicious software, click **Done**. Within an hour, go to **Apple menu → System Settings → Privacy & Security** and scroll to **Security**. Click **Open Anyway** for EVE Board Computer, then click **Open** in the confirmation prompt. Authenticate if asked. macOS remembers the exception for that copy of the app. [Apple Support](https://support.apple.com/en-us/102445)

Finder opens the Ship page. On first launch, its Setup card links to character sign-in, phone pairing and assistant setup. Closing the window keeps the board running in the menu bar. Open the app again or choose **Open** from the status icon to show the same window. The menu also offers **Analyze clipboard**, **Fights**, **Mute 30 min**, **Pair phone** and **Quit**. The icon changes while muted. Choose **Resume alerts** to unmute or **Quit** to stop the board and its engine.

If the display is asleep at launch, the engine starts and waits for a display before opening the window and menu-bar icon. If the display becomes unavailable during window setup, the engine keeps running in the background and records the failure in `app.log`.

## Notifications, login and speech

- Enable desktop alerts in **Settings → Alerts** and allow **EVE Board Computer** under **System Settings → Notifications**. Expand a reroute notification and choose **Stop** to turn off further reroutes for that route. Alerts leave the current app focused. Unbundled builds and denied notification permission use a banner with **Stop** inside the board window.
- Turn on **Start at login** in **Settings → Diagnostics**. The installed app registers itself as a login item. If prompted, search System Settings for **Login Items** and allow EVE Board Computer. An unbundled build writes a LaunchAgent in `~/Library/LaunchAgents` that starts it at the next login.
- Turn on **Speak urgent alerts** in **Settings → Alerts**. **George** and **Nicole** use Kokoro with `afplay`. **System** uses the macOS voice through `say`. Use **Play sample** to check your audio device. Away alerts use macOS keyboard and mouse idle time.
- Copy an EVE scan, then choose **Analyze clipboard**. The board reads the clipboard when you choose that action.

## Data and EVE sign-in

App settings, caches, and board data are in `~/Library/Application Support/EVE Board Computer`. The app reads EVE logs from `~/Documents/EVE/logs` by default. Check **Settings → Diagnostics** if logs are missing. `EVEBC_DATA` and `EveLogs__Path` override the app data and log locations for command-line launches. [Configuration](configuration.md)

Use **Settings → Characters → Connect EVE** to sign in with CCP in your browser. On macOS the board and MCP share `~/Library/Application Support/EVE Board Computer/tokens.json`. macOS and Linux use an unencrypted `tokens.json` with owner-only `0600` permissions in a `0700` data folder. The default Linux folder is `~/.local/share/EVE Board Computer`. Windows uses `tokens.bin` in `%LOCALAPPDATA%\EVE Board Computer`, encrypted for your Windows user with DPAPI.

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

To build the signed release ZIP, install the Xcode Command Line Tools and use the same packaging script as release CI. Use `osx-x64` for an Intel build.

```sh
bash .github/scripts/Package-Unix.sh osx-arm64 1.1.1 /tmp/eve-board-packages
python3 .github/scripts/Smoke-Package.py --archive /tmp/eve-board-packages/eve-board-computer-osx-arm64.zip
```
