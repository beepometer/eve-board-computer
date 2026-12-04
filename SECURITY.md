# Security

## Reporting

Use GitHub's **Security → Report a vulnerability** for private reports.

## Local data

- **EVE login** uses CCP SSO with authorization code and PKCE. The local callback (`http://localhost:8642/callback` by default) checks the login's state and closes after completion or five minutes. The app uses no client secret.
- **Board sign-in** requests the full character-data scope set plus `esi-ui.write_waypoint.v1` for **Set destination & watch** and `esi-ui.open_window.v1` to open orders and contracts in EVE. A character missing either permission can grant it when using the feature. Fitting writes, mail sends and organization, contact writes, fleet writes, and calendar responses require separate consent.
- **Refresh tokens** use Windows DPAPI at `%LOCALAPPDATA%\EVE Board Computer\tokens.bin`, the current user's default Keychain on macOS, and a `0600` `tokens.json` in a `0700` data directory on Linux. macOS stores an app-specific generic password item for each configured token path. The board and MCP share the same store and lock. The app verifies an existing file's contents in the Keychain before removing the file. If the Keychain is locked or access is denied, unlock it and use **Settings → Characters → Retry Keychain**. Access tokens stay in memory. Credentials stay out of logs and tool results.
- **Logs** stay on this computer. The app reads them with shared read access, and log tools confine file access to the EVE log folders. Log-driven features require an English EVE client. The app log records ESI route templates and status codes. Detailed alerts are stored in the local `events.jsonl` journal.
- **Phone** pairing uses a single-use four-digit PIN with a per-address attempt limit. The desktop board can issue a single-use QR link. The `--pair-phone` command requests a PIN over the current user’s engine channel. LAN sharing listens on loopback and private IPv4 addresses. Pairing, sessions and live status use plain HTTP in LAN mode. Use LAN mode on your own trusted network and prefer Tailscale when connecting from elsewhere. With `"WebUiTailscale": true`, the loopback listener accepts Host headers in `100.64.0.0/10` or under `*.ts.net` for userspace forwarding. Tailscale Serve can terminate HTTPS for the board and proxy to loopback. The board sets Secure session cookies on that origin. Sessions expire after 30 idle days or 180 days total. Use **Settings → Phone** to stop sharing and revoke devices on all three systems.
- **Revoking EVE access** removes the local token through `eve_auth_logout` or **Settings → Characters → Remove**. To revoke the authorization at CCP, use the [EVE third-party applications page](https://community.eveonline.com/support/third-party-applications/).

## Connected assistants and push

- A connected Assistant receives tool results. Routine alert reads give structured chat intel. The explicit log tools can return untrusted chat and game-log quotations. MCP uses local stdio between the app and the client. The client and its provider handle any data the client sends onward.
- `eve_auth_login` requests the character-data scope set by default. `EveSso__Scopes` overrides that default for an assistant-initiated login. An explicit scope request for a linked character keeps its existing grants and adds the requested permission and its dependencies. The tool reports the requested scopes and identifies action scopes in `write_scopes`.
- `eve_computer` reads board computer state. `eve_computer_write` changes local state. In-game writes use ESI and require EVE SSO authorization for the character making the change. The Assistant client handles per-call approval. MCP marks mail, contacts, fleet, calendar responses, and removal of a saved login as destructive.
- Windows and macOS send selected away alerts after five minutes without input. A phone can opt in from the paired HTTPS board. Revoking its session also removes its subscription. The signing key is stored in `computer-private.json` and subscription credentials in `webui-sessions.json`. Keep both files private. **Send test** under **Settings → Alerts** tests delivery.

## Outgoing connections

- **CCP Games** over HTTPS for SSO, ESI, static data and its updates, the Monthly Economic Report, and EVE news.
- **zKillboard** for the killfeed, killmails and pilot statistics. Route checks request shuffled constellations and sample systems in those areas for activity profiles. Opponent loss requests send the character ID and filter hulls locally. **EVE-KILL** for pilot profiles.
- **EVE-CYNO** gate camp checks are on by default. When the primary killfeeds are down or there is a likely camp on a watched gate, the app sends one route region name per request with the `likely_camp` and `gank` filters, then matches reports to watched gates locally. [Gate camp API](https://data.eve-cyno.dev/docs/tools/get_gate_camps)
- **EVE-Scout** for Thera and Turnur connections. **GitHub** for Pathfinder statics and WormholeSystems data.
- **EVE Ref** (data.everef.net) for the public contracts snapshot when selected (default). The app filters the archive locally.
- **Fuzzwork**, **Mokaam** and **EVE Tycoon** for market data. **EVE University wiki** for reference data.
- **Browser push services** receive end-to-end encrypted alert payloads only for phones that enabled notifications. The board contacts the subscription’s service (Google FCM, Mozilla, Apple or Microsoft for Edge). The provider can see delivery timing, urgency and the alert category.
- **ntfy** receives the selected alert text over HTTPS when a topic is configured.
- Browser links open external pages such as CCP SSO, GitHub releases or zKillboard when selected.

No telemetry.
