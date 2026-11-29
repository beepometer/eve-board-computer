# Security

## Reporting
Please report security issues privately through GitHub's "Report a vulnerability" (Security tab), not as public issues.

## How EVE Board Computer handles your data
- **EVE login**: CCP SSO, authorization code with PKCE. No client secret is used or stored. The local callback listener (`http://localhost:8642/callback`) accepts only the expected `state` and closes after the login or 5 minutes.
- **Tokens**: refresh tokens are stored in `%LOCALAPPDATA%\EVE Board Computer\tokens.bin`, encrypted with Windows DPAPI for the current user. Access tokens stay in memory. Tokens are never written to logs or returned by any tool.
- **Logs**: game logs are read locally with shared read access; file names passed to tools are confined to the EVE log folders.
- **Downloads**: CCP's static data comes from CCP over HTTPS. The optional Piper engine and voices are verified against pinned SHA-256 hashes before use.
- **Network**: only CCP, zKillboard, EVE-Scout, Fuzzwork, EVE University wiki and the voice downloads. No telemetry.
- **Revoking access**: Tray → Characters → Log out removes the local token; revoke the app entirely at https://community.eveonline.com/support/third-party-applications/.
