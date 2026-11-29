# Security

## Reporting
Please report security issues privately through GitHub's "Report a vulnerability" (Security tab), not as public issues.

## How EVE Board Computer handles your data
- **EVE login**: CCP SSO, authorization code with PKCE. No client secret is used or stored. The local callback listener (`http://localhost:8642/callback`) accepts only the expected `state` and closes after the login or 5 minutes.
- **Tokens**: refresh tokens are stored in `%LOCALAPPDATA%\EVE Board Computer\tokens.bin`, encrypted with Windows DPAPI for the current user. Access tokens stay in memory. Tokens are never written to logs or returned by any tool.
- **Logs**: game logs are read locally with shared read access; file names passed to tools are confined to the EVE log folders.
- **Downloads**: CCP's static data comes from CCP over HTTPS. When a manually installed Piper voice needs repair, replacement models are verified against pinned SHA-256 hashes before installation.
- **Network**: live intel and combat workflows use CCP, zKillboard and the data sources in [NOTICE.md](NOTICE.md). Configured phone push and Hue use the destinations you provide. No telemetry.
- **Revoking access**: Tray → Characters → Log out removes the local token; revoke the app entirely at https://community.eveonline.com/support/third-party-applications/.
