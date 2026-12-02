# Changelog

## Unreleased

### Settings and assistants
- Abyss check is alpha and off by default (`Abyss:Enabled`).
- Settings → Alerts → Intel channels supports channel name matches, system aliases, report expiry, last matching lines, and a paste test.
- Away push lists deadlines first and previews the exact test message before sending.
- Settings → Alerts offers optional Windows speech for urgent alerts, with volume and a sample.
- `eve_computer` reads status, alerts, Route Watch, and reviews. `eve_computer_write` handles settings changes, speech, route changes, and accepting proposals.
- Mail, contact, fleet, and calendar tools require EVE permission and advertise destructive writes to the Assistant client for per-call approval. Fleet and calendar each have a separate read tool.

### Visual workflows
- The desktop rail opens Ship, Route, Scans, Fights, Trading, Timers, and Settings. Ship shows the pilot, ship, location, and live cue. Readiness moved to Settings → Diagnostics.
- Route → Mission tracks the mission and Ship shows the next trigger. Fights lists encounters with logged damage graphs and timelines.
- Timers holds deadlines, order exceptions, and contract matches across linked characters. Use History for past events.
- Opening a contract shows ESI errors inline and confirms when EVE acknowledges the request.
- Removed the web Trust and Tools pages and remote audio controls. Audio is optional on the PC.

### Threats ahead
- Camps on your route: set a destination with `eve_set_destination` and, while your jumps follow the route, the board computer checks the next three gates and warns before you jump into a camp ("Camp likely on the Kedama gate in Okkamon, two jumps ahead"), or of a recent kill on one of them. CCP's API does not show a route set in the game itself, so only routes set through EVE Board Computer are watched; it works out from your jumps whether the client flies the shorter or the safer route. `eve_computer action=route` shows what it is watching.
- Usually busy at this hour: zKillboard's kill heatmap per system (by weekday and hour) becomes a weekly-cached profile for the systems you frequent or route through. Camps in usually busy systems count as likelier, and `eve_route_danger` says which systems on the route are usually busy (or quiet) at this hour. At most one lookup per system a week and 40 a day; never a crawl. Kept in `hazard-prior.json` in the data folder.
- Intel reporters: the board computer learns how often each intel-channel reporter's reports were confirmed (a kill in that system soon after, or another reporter) and gives intel alerts that confidence; reports from someone seldom right interrupt less. `eve_computer action=intel` lists them. The names stay on this PC (`intel-reporters.json`).

### One engine, one settings path
- The tray (or `--computer`) is the only host of the board computer. Claude's MCP process no longer runs the engine: it asks the tray over a per-user named pipe (`EveBoardComputer-<your SID>`, current user only). `eve_session`, `eve_computer status/alerts`, `eve://pilot/now` and `eve://alerts/recent` now show the tray's live state.
- When no board computer answers, Claude's process starts `eve-board-computer.exe --computer --on-demand` in the background; it exits if another one is already active and hands over when the tray starts.
- Spoken lines keep the time they were raised; lines that waited too long (urgent 30 s, notable 2 min, `say` 1 min) are dropped instead of spoken late.
- Settings: one store with one validation path for the tray, the phone page and Claude. Changes are made on a copy and swapped in whole, so a failed change never leaves half-applied settings. Only the engine host writes `computer.json`; Claude's changes go through the tray, so the tray always wins. Settings shown to Claude hide the push URL and module approval hashes.

### Data files and caches
- The push URL and optional-module approvals are stored in `computer-private.json`.
- After "Update static data" every cache built from it reloads (NPC catalog, epic arcs, wormhole and signature tables, fitting data), in the tray and in Claude's process, without a restart. The danger baseline reloads when refreshed. Contract structure names are looked up again after a few hours.
- Faster start: the static-data cache is split into a core part (types, groups, categories, skills, map, gates, stations, regions, corporations, wormholes), read at start, and a tools part (missions, agents, reprocessing, manufacturing, masteries, certificates, implants), read the first time a tool needs it. The core loads in about half the time and holds about 16 MB instead of 28 MB. The cache files are now `sde-core.json.gz` and `sde-tools.json.gz`, built once on the first start after the update (the old `sde-lite.json.gz` is left for older versions and can be deleted).
- The fight assistant's NPC catalog loads in the background on the first combat line instead of at every start.

### Fight assistant (#37)
- The range-from-hit-quality estimate uses the fit's real turret numbers (optimal, falloff, tracking and signature resolution from the fitting engine). Tracking problems close in are now seen; before, the tracking part of the formula was about a thousand times too small.
- The "hits are grazing" call fires on weak hits as a share of your hits (60% of the last 30 shots' hits). The old trigger (35% of all shots) was almost unreachable under the hit roll. The "missing a lot" call no longer fires on misses that the weak hits already explain as range.
- Wave calls count the NPCs: the paper damage uses the mission plan's count of each name, else a confident count from their fire, else one each, and says which. The mission planner now keeps the wiki's range counts ("2-3", about one row in eight). Before, those rows were dropped from the wave's damage, clear time and kill order.
- Ammo advice for projectile and hybrid turrets and missile launchers, like the laser crystal advice: "EM hole. EMP." This is said only when another charge kills the NPCs on you at least 12% faster, once per damage type per fight.
- Mission sentries: the wiki's spellings "Tower Sentry Blood Raider II", "Tower Sentry Blood I" and "Tower Sentry III" (no faction) resolve to the static data's tower sentries.

## 1.0.0 — first release

EVE Board Computer grew out of [pfh59/eve-mcp-server](https://github.com/pfh59/eve-mcp-server) (public ESI tools) into a desktop companion for EVE Online.

### Board computer (tray app)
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
