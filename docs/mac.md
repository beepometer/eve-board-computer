# macOS

Start the Avalonia board with the .NET 10 host and the app DLL, or pass `--desktop` to the published executable.

```sh
dotnet /absolute/path/to/eve-board-computer.dll --desktop
```

Open **Settings → Characters → Connect EVE** to sign in with CCP in your browser. EVE refresh tokens are stored in the current user's default Keychain as a generic password under `com.eve-board-computer.eve-logins`. The account identifies the configured token path so independent data roots keep separate logins. The app verifies an existing `tokens.json` in the Keychain before removing the file. Windows uses DPAPI and Linux keeps a private `0600` file.

If Characters reports that logins are unavailable, unlock the Keychain and choose **Retry Keychain**. If macOS asks, allow the executable that starts the board and MCP to access the item. The Keychain grants access to that executable. Use the same executable for both entry points. Background refresh and logout report errors while the Keychain is unavailable and can be retried once it is accessible.

## MCP

Use **Settings → Assistant** to set up Claude Code or Codex. For another MCP client, choose **Copy command**. When the app runs through .NET, the command uses that .NET host and the app DLL.

```sh
dotnet /absolute/path/to/eve-board-computer.dll --mcp
```

A published apphost is used directly.

```sh
/absolute/path/to/eve-board-computer --mcp
```
