# Linux

Download `eve-board-computer-linux-x64.tar.gz` from [GitHub Releases](https://github.com/beepometer/eve-board-computer/releases/latest). The archive contains the .NET runtime for x86-64 Linux with glibc.

```sh
tar -xzf eve-board-computer-linux-x64.tar.gz
cd eve-board-computer-linux-x64
./install.sh
```

Open **EVE Board Computer** from the desktop menu. The first-run Setup card opens character sign-in, phone pairing and assistant setup. The installed executable is at `~/.local/bin/eve-board-computer`. Use `--mcp` for an assistant or `--computer` for the headless engine.

To run directly from the extracted folder, create the user data directory before starting the board.

```sh
mkdir -p "${XDG_DATA_HOME:-$HOME/.local/share}"
./eve-board-computer --desktop
```

`./install.sh uninstall` removes the app, desktop entry, icon and any **Start at login** entry for that install. Board data stays in `${XDG_DATA_HOME:-$HOME/.local/share}/EVE Board Computer`.

## Desktop features

- Where the desktop has a status area, use its board icon to **Open**, **Analyze clipboard**, open **Fights**, **Mute 30 min**, **Pair phone** or **Quit**. The icon changes while muted. Closing the window keeps the engine running. Launch the app again or choose **Open** to show the same window. **Quit** stops the engine.
- Enable desktop alerts in **Settings → Alerts**. A notification service with action support shows **Stop** on reroutes. If the service is missing, rejects delivery or lacks actions, the board shows the alert inside its window. Alerts leave the current app focused.
- Turn on **Start at login** in **Settings → Diagnostics**. This creates an entry under `${XDG_CONFIG_HOME:-$HOME/.config}/autostart`.
- Copy an EVE scan, then choose **Analyze clipboard**. The board reads the clipboard when you choose that action.
- To hear **George** or **Nicole**, install a player that works with your sound setup, such as `pw-play`, `paplay` or `aplay`. **System** uses `espeak-ng` or `espeak`. **Settings → Alerts** shows the voices available on your system.
- Away alerts use the X11 screensaver extension or the session’s systemd-logind idle hint. Without either signal, away-alert controls are hidden.

## EVE logs

The board checks Proton prefixes for EVE Online in Steam libraries, including common Flatpak and Snap Steam locations. It also checks `WINEPREFIX`, `STEAM_COMPAT_DATA_PATH`, and common Wine, Lutris, Heroic and Bottles locations. Use **Settings → Diagnostics** to see whether the board found the logs. Set `EveLogs__Path` for a custom prefix or launcher. [Configuration](configuration.md)

## Runtime libraries

The board uses X11 or XWayland, a desktop session with D-Bus, and Fontconfig. On Ubuntu 24.04, install the native dependencies with your OS package manager.

```sh
sudo apt install libfontconfig1 libx11-6 libice6 libsm6 libicu74 libssl3t64 \
  libgssapi-krb5-2 libgcc-s1 libstdc++6 zlib1g ca-certificates tzdata
```

Other glibc distributions use their corresponding packages. The status icon needs a desktop shell that supports tray icons. [Avalonia Linux deployment](https://docs.avaloniaui.net/docs/deployment/linux)
