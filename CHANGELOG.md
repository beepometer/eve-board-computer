# Changelog

## 1.0.0 — first release

EVE Board Computer grew out of [pfh59/eve-mcp-server](https://github.com/pfh59/eve-mcp-server) (public ESI tools) into a desktop companion for EVE Online.

### Board computer (tray app)
- Spoken alerts with chimes (Windows voices, optional Piper natural voices with verified downloads), burst merging, volume and priority settings.
- Live kills nearby (zKillboard R2Z2), intel channel watching with system-name detection, tackle warnings from the combat log, jump reports with real player-kill activity.
- Watchers: skill queue, industry jobs, important notifications, undercut market orders, planetary extractors.
- Hourly history snapshots (wallet, assets, SP, location) and a persistent wallet journal.
- Board computer window (dark theme, high-DPI): live status and recent alerts, and pages for alerts, voice, characters, Claude setup and data. Opens on first run; launching the app again brings it up.
- Dark tray menu with quick switches; start with Windows; one active instance shared with Claude.
- First-run download of CCP's static data and the wormhole statics table.

### MCP server (108 tools, 7 prompts)
- EVE SSO login (PKCE, DPAPI-encrypted tokens) and character tools: overview, skills, assets, ships and fits, wallet, orders, industry, PI, killmails, notifications, activities, trading P&L.
- Fitting simulator on CCP's dogma data (stacking penalties, tactical modes), verified against the game client.
- Skill plans with Alpha caps and the 5M SP Alpha limit, ship masteries, remap optimizer.
- Intel: pilot threat score, d-scan analysis, route danger, hottest systems, faction warfare status, red list.
- Economy: price checks, hub comparison, hauling planner, LP store, ore/reprocessing values, build cost, wormhole shortcuts.
- In-game actions: autopilot, market/info windows, save fittings, mail, contacts, fleet, calendar.
- Knowledge: CCP news, SDE change lists, EVE University wiki.

### Fixes to the original ESI layer
- Route moved to `POST /route` (the GET form returns 404 under current compatibility dates).
- Sovereignty moved to `/sovereignty/systems` (map and structures endpoints are gone).
- Bloodlines no longer crash on a null `ship_type_id`.
- Large galaxy-wide responses (prices, industry indices, insurance, facilities) are filtered server-side.
