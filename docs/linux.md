# Linux preview

Download `eve-board-computer-linux-x64.tar.gz` from [GitHub Releases](https://github.com/beepometer/eve-board-computer/releases/latest). The archive contains the .NET runtime for x86-64 Linux with glibc.

```sh
tar -xzf eve-board-computer-linux-x64.tar.gz
cd eve-board-computer-linux-x64
./install.sh
```

Open **EVE Board Computer** from the desktop menu. The installed executable is at `~/.local/bin/eve-board-computer`. Use `--mcp` for an assistant or `--computer` for the headless engine.

To run directly from the extracted folder, create the user data directory before starting the board.

```sh
mkdir -p "${XDG_DATA_HOME:-$HOME/.local/share}"
./eve-board-computer --desktop
```

`./install.sh uninstall` removes the app, desktop entry, and icon. Board data stays in `${XDG_DATA_HOME:-$HOME/.local/share}/EVE Board Computer`.

## Runtime libraries

The board uses X11 or XWayland, a desktop session with D-Bus, and Fontconfig. On Ubuntu 24.04, install the native dependencies with your OS package manager.

```sh
sudo apt install libfontconfig1 libx11-6 libice6 libsm6 libicu74 libssl3t64 \
  libgssapi-krb5-2 libgcc-s1 libstdc++6 zlib1g ca-certificates tzdata
```

Other glibc distributions use their corresponding packages. The status icon needs a desktop shell that supports tray icons. [Avalonia Linux deployment](https://docs.avaloniaui.net/docs/deployment/linux)
