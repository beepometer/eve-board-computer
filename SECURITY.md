# Security

## Reporting

Use GitHub's **Security → Report a vulnerability** for private reports.

## Data on this PC

- **EVE login** uses CCP SSO with authorization code and PKCE. The local callback (`http://localhost:8642/callback` by default) checks the login's state and closes after completion or five minutes. The app uses no client secret.
- **Refresh tokens** are encrypted by Windows DPAPI for the current Windows user and stored in `%LOCALAPPDATA%\EVE Board Computer\tokens.bin` by default. Access tokens stay in memory. Credentials stay out of logs and tool results.
- **Logs** stay on this PC. The app reads them with shared read access, and log tools confine file access to the EVE log folders.
- **Phone** pairing uses a short-lived PIN and a revocable device session. The phone connects to the running PC over the local network or Tailscale. Revoke a device under **Settings → Devices**.
- **Revoking EVE access** under **Settings → Characters → Remove** deletes the local token. To revoke the authorization at CCP, use the [EVE third-party applications page](https://community.eveonline.com/support/third-party-applications/).

## Connected assistants and push

- An AI assistant you connect receives what its tools return, including chat lines. MCP uses local stdio between the app and the client. The client and its provider handle any data the client sends onward.
- `eve_computer` reads board computer state. `eve_computer_write` changes local state. In-game writes use ESI. Mail, contact, fleet and calendar writes are off by default and require opt-in under **Settings → AI assistants** and EVE SSO authorization for the character making the change. Waypoints, opening windows and saving fittings use their own permissions.
- Away push sends the enabled alert payloads to the configured HTTPS ntfy topic. **Preview test** under **Settings → Notifications** shows the title, message and priority before sending.

## Outgoing connections

- **CCP Games** over HTTPS for SSO, ESI, static data and its updates, the Monthly Economic Report, and EVE news.
- **zKillboard** for the killfeed, killmails and pilot statistics. **EVE-KILL** for pilot profiles.
- **EVE-Scout** for Thera and Turnur connections. **GitHub** for Pathfinder statics and WormholeSystems data.
- **Fuzzwork**, **Mokaam** and **EVE Tycoon** for market data. **EVE University wiki** for reference data.
- Browser links open external pages such as CCP SSO, GitHub releases or zKillboard when selected.

No telemetry.
