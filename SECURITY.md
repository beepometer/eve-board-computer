# Security

## Reporting

Use GitHub's **Security → Report a vulnerability** for private reports.

## Data on this PC

- **EVE login** uses CCP SSO with authorization code and PKCE. The local callback (`http://localhost:8642/callback` by default) checks the login's state and closes after completion or five minutes. The app uses no client secret.
- **Refresh tokens** are encrypted by Windows DPAPI for the current Windows user and stored in `%LOCALAPPDATA%\EVE Board Computer\tokens.bin` by default. Access tokens stay in memory. Credentials stay out of logs and tool results.
- **Logs** stay on this PC. The app reads them with shared read access, and log tools confine file access to the EVE log folders. The app log records ESI route templates and status codes. Detailed alerts remain in the local alert history.
- **Phone** pairing uses a one-time QR link or a four-digit PIN with a per-address attempt limit. Sharing listens on the selected LAN or Tailscale addresses and on this PC. Sessions expire after 30 idle days or 180 days total. **Settings → Phone** can revoke one device or stop sharing and revoke all devices.
- **Revoking EVE access** under **Settings → Characters → Remove** deletes the local token. To revoke the authorization at CCP, use the [EVE third-party applications page](https://community.eveonline.com/support/third-party-applications/).

## Connected assistants and push

- A connected Assistant receives tool results. Routine alert reads give structured chat intel. The explicit log tools can return untrusted chat and game-log quotations. MCP uses local stdio between the app and the client. The client and its provider handle any data the client sends onward.
- `eve_computer` reads board computer state. `eve_computer_write` changes local state. In-game writes use ESI and require EVE SSO authorization for the character making the change. The Assistant client handles per-call approval. MCP marks mail, contacts, fleet, calendar responses, and removal of a saved login as destructive.
- Away push sends the enabled alert payloads to the configured HTTPS ntfy topic. **Send test** under **Settings → Alerts** tests delivery.

## Outgoing connections

- **CCP Games** over HTTPS for SSO, ESI, static data and its updates, the Monthly Economic Report, and EVE news.
- **zKillboard** for the killfeed, killmails and pilot statistics. Route checks request shuffled constellations and sample systems in those areas for activity profiles. Opponent loss requests send the character ID and filter hulls locally. **EVE-KILL** for pilot profiles.
- **EVE-Scout** for Thera and Turnur connections. **GitHub** for Pathfinder statics and WormholeSystems data.
- **Fuzzwork**, **Mokaam** and **EVE Tycoon** for market data. **EVE University wiki** for reference data.
- Browser links open external pages such as CCP SSO, GitHub releases or zKillboard when selected.

No telemetry.
