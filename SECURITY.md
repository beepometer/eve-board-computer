# Security

## Reporting
Please report security issues privately through GitHub's "Report a vulnerability" (Security tab), not as public issues.

## How EVE Board Computer handles your data
- **EVE login**: CCP SSO, authorization code with PKCE. No client secret is used or stored. The local callback listener (`http://localhost:8642/callback`) accepts only the expected `state` and closes after the login or 5 minutes.
- **Tokens**: refresh tokens are stored in `%LOCALAPPDATA%\EVE Board Computer\tokens.bin`, encrypted with Windows DPAPI for the current user. Access tokens stay in memory. Tokens are never written to logs or returned by any tool.
- **Logs**: game logs are read locally with shared read access; file names passed to tools are confined to the EVE log folders.
- **Downloads**: CCP's static data comes from CCP over HTTPS. When a manually installed Piper voice needs repair, replacement models are verified against pinned SHA-256 hashes before installation.
- **MCP**: connected assistants can receive tool results, including character data and local logs. The app uses local stdio to talk to the MCP client. The client and its provider handle any data sent from there.
- **Revoking access**: Settings → Characters → Remove deletes the local token. You can revoke the app entirely under [CCP's third-party applications](https://community.eveonline.com/support/third-party-applications/).

## Outgoing connections

- **CCP Games** for ESI, SSO, static data and updates, the Monthly Economic Report, and EVE news.
- **zKillboard** for the killfeed and killmail and pilot data. **EVE-KILL** for pilot profiles.
- **EVE-Scout** for Thera and Turnur connections. **GitHub** for Pathfinder statics and WormholeSystems data.
- **Fuzzwork**, **Mokaam**, and **EVE Tycoon** for market data. **EVE University wiki** for reference data.
- **Hugging Face** for optional Piper voice downloads. Configured **ntfy**, **Discord**, and **Philips Hue** use the destinations you supply.
- **Browser links** open CCP SSO, GitHub release downloads, or zKillboard when selected.

No telemetry.
