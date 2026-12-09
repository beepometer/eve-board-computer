# Changelog

## Unreleased

## 1.1.1 — 2026-12-09

Fixes from three days of live autopilot flights through low-sec and null-sec.

### Camps and the brake
- **One camp verdict.** The banner, the gate strip, voice, the detour planner and the camp brake now agree on what counts as a camp.
- A camp stays a camp while kills keep landing on its gate, and ends 35 minutes after the last one.
- The camp warning survives undocking, and says why when no detour is possible. The reason no longer flickers.
- On the phone, a camp called from a single kill says what it was: **Smartbombed pod** or **Smartbomb kill**.

### Auto reroute
- Auto reroute plans against the whole route and takes a covered high-sec detour around a camp far ahead.
- A detour adds at most 10 jumps by default. Adjust **Max detour** on the Route page.
- **Detour set** clears when the detour is behind the pilot or the trip ends. A detour of equal length says **same length**.
- A reroute attempt for a camp counts only for its own trip, so the next trip past the same gate is rerouted again.

### Route watch
- Gates are checked within seconds of setting a route, and every gate left on the route is checked, not only the next few.
- Checked gates stay checked while a kill feed is slow or down. The board says **Not watching** only when no feed covers the route.
- **Autopilot waiting · Confirm in EVE** when autopilot stops on an EVE confirmation window.
- **Arrived** when the trip ends in space.
- The kill feed no longer restarts in a loop after a dropped connection.

### Phone
- Six banners in plain sentences.

### macOS and Linux
- Saved EVE logins use `tokens.json` in the data folder on macOS and Linux, with owner-only `0600` file and `0700` folder permissions. Windows uses `tokens.bin`, encrypted for the current user with DPAPI. [Data folders](docs/configuration.md#where-the-files-are)
- When macOS starts the board with the display asleep, the engine starts immediately and waits for a display before opening the window and menu-bar icon. If the display becomes unavailable during window setup, the engine keeps running in the background.

## 1.1.0 — 2026-12-05

### One board on Windows, macOS and Linux
- The desktop board is rebuilt and now runs on Windows, macOS (Apple Silicon and Intel) and Linux (preview). macOS ships as `EVE Board Computer.app`, Linux as a tarball with an installer. [macOS](docs/mac.md) · [Linux](docs/linux.md)
- **Ship is a status board.** Under the live warning and your pilot, it shows the watched route, the next deadlines, orders that need a look and your last fight. Each card opens its page.
- **First run has a Setup card:** EVE character, game data download, phone and assistant, each with its action.
- Navigation shows how many orders and timers need review. Lists and pickers follow the dark theme, and tables show whole rows.
- The board lives in the system tray, or the menu bar on a Mac. Linux also has a Quit button in the window.
- The Windows download is about 13 MB smaller.

### Phone
- **Notifications from the phone board, with no extra app.** Over Tailscale with HTTPS on (**Settings → Phone → Enable HTTPS**), tap the bell on the phone. On an iPhone, add the board to the Home Screen first. ntfy still works.
- The board ends its Tailscale HTTPS sharing when you stop sharing or quit, and refuses requests that arrive through Tailscale Funnel.
- Deadlines for different pilots no longer replace each other in notifications, and ntfy links open the address your phone is paired with.

### Signing in
- Signing in from the board asks once per character, including permission to set your destination and to open orders and contracts in EVE. An assistant still asks separately before it can send mail or change fittings, contacts, fleets or calendar replies.
- Cancelling a sign-in cancels it, so the next one is not blocked.

### Route, Trading and Fights
- **Stop watch** only clears the watch it shows. A waypoint confirmation is tied to the login it was made with.
- If EVE accepts only part of a waypoint change, Route shows which waypoints were set and whether the previous route was restored. Quitting waits for that to finish.
- Opening an order or contract in EVE is cancelled if you switch pilot or contract before it is sent.
- Trading keeps your pilot, tab and period when you click **Trading** again, and an expired price recommendation clears straight away.
- The net-worth sparkline stays inside its card.

### Alerts
- Desktop notifications on all three systems, with **Stop** on a reroute. The notification does not take focus from the game.
- **Watch EVE clipboard** and voice commands are Windows only. Elsewhere, use **Analyze clipboard**.
- Linux finds EVE logs under Steam and Wine prefixes; **Settings → Diagnostics** shows when logs are missing.

### Removed
- The unfinished Abyss feature and its experimental HUD recorder. Neither is part of this or any later public release.
- The `--tray` and `--render-ui` options. Use `--desktop` for the board and `--render-desktop` for sample screens.

## 1.0.1 — 2026-12-03

### Assistant
- Every tool has a title for Assistant clients and directories. (#415)
- The tool list is about a quarter smaller: optional parameters no longer repeat null defaults, and shared paging and pilot guidance lives once in the server instructions. (#421)
- Clients on MCP 2026-07-28 get spec error codes for malformed tool calls and list cursors. (#417)
- Listed in the official MCP registry as `io.github.beepometer/eve-board-computer`. Releases attach `server.json`. (#418)

## 1.0.0 — 2026-12-03

EVE Board Computer grew out of [pfh59/eve-mcp-server](https://github.com/pfh59/eve-mcp-server) (public ESI tools) into a desktop companion for EVE Online.

### Settings and assistants
- On macOS, start the engine and connect an Assistant from the command line. Pair the phone board over LAN or Tailscale.
- Settings → Alerts → Intel channels supports channel name matches, system aliases, report expiry, last matching lines, and a paste test.
- On Windows, away push lists deadlines first and previews the exact test message before sending.
- Settings → Alerts offers optional speech with volume and a sample. Kokoro's George voice is the default, with Nicole and System as alternatives; the system voice speaks while the model downloads.
- `eve_computer` reads status, alerts, Route Watch, and reviews. `eve_computer_write` handles settings changes, speech, route changes, and accepting proposals.
- The default Assistant catalogue lists flight tools and actions. Use `eve_lookup` for answers with sources, including CCP patch notes, and `eve_tool_index` to find other tools. The native profile lists every enabled tool directly.
- Mail, contact, fleet, and calendar tools require EVE permission and advertise destructive writes to the Assistant client for per-call approval. Read fleet details with `eve_fleet` and calendar events with `eve_me_esi`.
- Assistant-only first runs start the static data download when needed. (#411)
- Adding or updating a contact requires an explicit standing. Mail, contact and calendar writes report when the outcome could not be confirmed. Interrupted waypoint writes report which waypoints EVE acknowledged and whether the previous queue was restored. (#411)
- `eve_lookup` searches EVE University by title or keywords and can page through the top article's extract. Removed saved market export summaries from the Assistant. (#412)

### Visual workflows
- The desktop rail opens Ship, Route, Scans, Fights, Trading, Timers, and Settings. Ship shows the pilot, ship, location, and live cue. Readiness moved to Settings → Diagnostics.
- Route → Mission tracks the mission and Ship shows the next trigger. Fights lists encounters with logged damage graphs and timelines.
- Timers holds deadlines, order exceptions, and contract matches across linked characters. Use History for past events.
- Important war, attack, kill and structure notifications appear in Inbox and History and name the watched alt they belong to. (#412)
- Phone pairing prioritizes regular LAN adapters over virtual adapters such as WSL and Docker. (#410)
- The phone board reconnects when a slot for live updates becomes available again.
- Opening a contract shows ESI errors inline and confirms when EVE acknowledges the request.
- Trading hides a haul's executable prices when a supporting order expires. Executable quotes skip expired orders and can suggest a smaller load when a bid's minimum is too high.
- Removed the web Trust and Tools pages and remote audio controls. Audio is optional on the PC.

### Threats ahead
- Choose Watch only or Set destination & watch in Route to get warnings about camps and recent kills on the next three gates. `eve_computer action=route` shows what the board is watching.
- Faster reports from killmail.stream and EVE-KILL can warn you sooner, and a single kill with a strong camp pattern can raise a warning. EVE-CYNO cross-checks ask for a region and match watched gates on your computer.
- The phone shows a green NO KILLS cue only when every listed gate has coverage and no kills reported. Route checks show the time through which kills were checked.
- Recent gate kills and lone pod kills stay visible in route and phone gate reports. Intel keeps questions such as “Anyone in Tama?” out of hostile reports. (#410)
- A waypoint change can stop EVE's autopilot. The board reports stops on watched routes and reminds you to re-engage.
- Camp brake is on by default and can stop autopilot before the next camped gate on a route the board set. The re-engage cue waits for killfeed coverage of both sides since the brake and for the camp warning to clear. (#410)
- D-scan uses type IDs when present, reports unrecognised rows when it cannot identify any ships, and marks all scan results as untrusted pasted data. (#412)
- System-entry reports still show available player-kill data during an ESI outage and leave NPC-only kills out of the player count.
- Wormhole shortcuts show the signature you need to leave Thera or Turnur, as well as the signature on the arrival side.
- Usually busy at this hour: zKillboard's kill heatmap per system (by weekday and hour) becomes a weekly-cached profile for the systems you frequent or route through. Camps in usually busy systems count as likelier, and `eve_route_danger` says which systems on the route are usually busy (or quiet) at this hour. At most one lookup per system a week and 40 a day; never a crawl. Kept in `hazard-prior.json` in the data folder.
- `eve_computer action=intel` shows repeated intel reports and matches to nearby player kills. Reports with missing feed coverage are counted separately, and reporter names are stored locally (`intel-reporters.json`).

### One engine, one settings path
- The Assistant and the board share one engine, hosted by the Windows tray or `--computer`. `eve_session`, `eve_computer status/alerts`, `eve://pilot/now` and `eve://alerts/recent` show the live state from that engine.
- When no board computer answers, the Assistant's MCP process starts the engine in the background. On Windows, the tray takes over when it starts.
- Spoken lines keep the time they were raised. Urgent alerts normally expire after 30 seconds, and explicit `say` lines have one minute to reach the speech queue.
- The board and Assistant share settings. A failed update leaves the previous settings intact, and settings shown to the Assistant omit the push URL and module approval hashes.
- Settings with malformed JSON are protected from being overwritten by a later update. (#411)

### Data files and caches
- Alert history uses the local `events.jsonl` journal. The Alerts button in Diagnostics opens that journal. (#412)
- The setup docs now explain the English-client requirement for log-driven features, plain HTTP in LAN phone mode, and Windows-only away push. (#412)
- Public contract searches and watches use EVE Ref snapshots by default. Results from `eve_contract_deals` show the snapshot age. Choose ESI with `ContractSource` to use a cache that fills in the background and reports its coverage.
- Build-cost lookups return faster; repeated sovereignty lookups reuse cached names.
- The push URL and optional-module approvals are stored in `computer-private.json`.
- After "Update static data" every cache built from it reloads (NPC catalog, epic arcs, wormhole and signature tables, fitting data), in the tray and in Claude's process, without a restart. The danger baseline reloads when refreshed. Contract structure names are looked up again after a few hours.
- Faster start: the static-data cache is split into a core part (types, groups, categories, skills, map, gates, stations, regions, corporations, wormholes), read at start, and a tools part (missions, agents, reprocessing, manufacturing, masteries, certificates, implants), read the first time a tool needs it. The core loads in about half the time and holds about 16 MB instead of 28 MB. The cache files are now `sde-core.json.gz` and `sde-tools.json.gz`, built once on the first start after the update (the old `sde-lite.json.gz` is left for older versions and can be deleted).
- The fight assistant's NPC catalog loads in the background on the first combat line instead of at every start.

### Fight assistant (#37)
- Live combat calls report player tackle or player fire, estimated time to hull, and low capacitor. Hit quality and other estimates are available in Fights after combat.
- The range-from-hit-quality estimate uses the fit's real turret numbers (optimal, falloff, tracking and signature resolution from the fitting engine). Tracking problems close in are now seen; before, the tracking part of the formula was about a thousand times too small.
- Tank estimates apply logged remote repairs to the shield, armor, or hull layer they restored.
- The mission planner keeps spawn ranges like "2-3" and uses each wave's own damage mix to estimate how long your tank will hold.
- Mission sentries: the wiki's spellings "Tower Sentry Blood Raider II", "Tower Sentry Blood I" and "Tower Sentry III" (no faction) resolve to the static data's tower sentries.

### Board computer
- Live kills nearby (zKillboard R2Z2), intel channel watching with system-name detection, tackle warnings from the combat log, jump reports with real player-kill activity.
- Watchers: skill queue, industry jobs, important notifications, undercut market orders, planetary extractors, contract wish list.
- Hourly history snapshots (wallet, assets, SP, location) and a persistent wallet journal.
- Board computer window (dark theme, high-DPI): live status and recent alerts, and pages for alerts, voice, characters, Claude setup and data. Opens on first run; launching the app again brings it up.
- Dark tray menu with quick switches; start with Windows; one active instance shared with Claude.
- First-run download of CCP's static data and the wormhole statics table.

### Flight assistant (phase A)
- Live fight state from the combat log: damage in and out, attackers, players, tackle and neuts, and an HP band per layer from your current fit (local repairs are not logged, so the band shows what they might have restored). Pin it by voice ("armor sixty", "rep on") or on the phone.
- Spoken calls report tackle attempts, player contact, tank pressure, and estimated time to hull. Voice questions include status, why, tank status, and who's on me.
- Phone Fight screen: state colour for peripheral vision, tank bands, damage rates, attackers, armor pad, the reasoning behind the current call.
- Optional modules (not in releases) can report measured shield/armor/hull, which then replaces the estimate.

### Flight assistant (phase C: knowing the fight)
- Every NPC from CCP's static data (damage per type, range, orbit, speed, hit points and resists, scram/web/neut/jam), cached once per static-data version.
- Mission planner (eve_mission_plan, and on the phone's Fight screen): waves and NPCs from the EVE University wiki (one-of-several spawns expanded), real NPC stats, your fit: per wave incoming damage, tank time vs clear time, ewar, kill order, trigger, and the most likely trouble. An armed plan announces "Trigger down. Next wave: …" when the trigger dies.
- Contact and new-wave calls with what the NPCs do; kill counting; kill order (most damage to you per second of killing it, tackle and ewar first), called when you shoot something else; grazing and missing calls; capacitor replayed from your fit and the neuts in the log, with warnings at 45 and 20 seconds. All on the phone's Fight screen.

### Flight assistant (phase B: threats before contact)
- Probable gate camps from the live killfeed (same gate, same attackers, pods, smartbombs), spoken when in or next to your system.
- Roaming gangs tracked across kills with an earliest arrival time: "Three man gang, two jumps out, heading your way. Earliest arrival about two minutes."
- Local repeat paste names only who arrived; d-scan pastes warn about combat probes and ships closing in warp, and list new contacts.
- Phone "Threats near you" (also while you are logged off, around where you logged off) and voice "threats".

### Duel verdict (flight assistant phase D)
- eve_duel: a pilot's likely fits from their own lost ships of that hull (else recent losses of the hull), rebuilt from killmails and run against your current ship both ways: time to kill, tackle, neuts, speed.
- When a player engages, the verdict is spoken a few seconds after the contact call ("Federation Navy Comet: you likely win. He can hold you.").

### Web control center
- Phone-first dashboard on the local network (opt-in): live alerts over Server-Sent Events, briefing, intel paste, route danger, contract search and watch list, character pages, all settings and alert types, and a console for every tool. In-game actions ask for a second tap; tools that send mail, contacts or fleet invites are not offered.
- Pairing by QR code or code from the tray window (Phone page): the code is valid 15 minutes and for one device, which gets its own session (HTTP-only cookie, only its hash stored); paired devices are listed and signed out one by one. Never runs in Claude's MCP instance.
- Hardened: listens only on localhost, the home-network and Tailscale addresses; requests must name this server (no DNS rebinding), changes must be JSON from its own page (no cross-site requests), the page may change only everyday settings (never optional modules, the push URL or the web server itself), request size, connection, live-stream and tool-call limits.

### MCP server (119 tools, 9 prompts)
- EVE SSO login (PKCE, DPAPI-encrypted tokens) and character tools: overview, skills, assets, ships and fits, wallet, orders, industry, PI, killmails, notifications, activities, trading P&L.
- Fitting simulator on CCP's dogma data (stacking penalties, tactical modes, overheating, boosters, wormhole and other system effects, Reactive Armor Hardener adaptation, warp-tick align), verified against the game client, Pyfa and refine.
- Skill plans with Alpha caps and the 5M SP Alpha limit, ship masteries, remap optimizer.
- Intel: pilot threat score, d-scan analysis, route danger, hottest systems, faction warfare status, red list.
- Economy: price checks, hub comparison, hauling planner, LP store, ore/reprocessing values, build cost, wormhole shortcuts.
- Contract deals: public contracts near you and at the hubs valued against their parts, with warnings for items asked back, blueprint copies sold as ships, misleading titles, auctions and low-sec pickup.
- In-game actions: autopilot, market/info windows, save fittings, mail, contacts, fleet, calendar.
- Knowledge: CCP news, SDE change lists, EVE University wiki.

### Watch officer (added before 1.0)
- Speech arbiter: urgent lines interrupt, notable ones wait for quiet and never during combat, info goes to briefings, stale lines expire; per-alert-type modes.
- Live pilot state from the game log (undock, jumps, autopilot, combat), session reports with ISK/hour against your usual and a coaching line, undock briefing.
- Military Campaigns and Freelance Jobs board (eve_opportunities), fight review (eve_fight_review), danger vs normal (eve_danger, monthly CCP kill baseline), price trends (eve_price_trend), signature lookup, blueprint library and order history.
- Opt-in clipboard intel, voice commands, and phone push when away.
- Wormhole data from WormholeSystems (class, effect strength, statics, signature strength); EVE-KILL behaviour flags in pilot checks.
- MCP resources (eve://pilot/now, eve://alerts/recent), prompts where_to_earn and post_fight, Claude Desktop .mcpb bundle.
- Follows ESI's 2026 changes: renamed fields, static /universe routes served from the local static data, compatibility date 2026-11-19, PLEX in the global market, rate-limit budgets, route health, changelog watch.

### Fixes to the original ESI layer
- Route moved to `POST /route` (the GET form returns 404 under current compatibility dates).
- Sovereignty moved to `/sovereignty/systems` (map and structures endpoints are gone).
- Bloodlines no longer crash on a null `ship_type_id`.
- Large galaxy-wide responses (prices, industry indices, insurance, facilities) are filtered server-side.
