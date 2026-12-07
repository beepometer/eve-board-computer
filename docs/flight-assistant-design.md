# Flight assistant design

See the evidence before the next gate, catch tackle on your phone, and review what happened after the fight.

One engine follows the selected flight pilot and collects deadlines and order exceptions for linked characters. The desktop board has **Ship**, **Route**, **Trading** and **Settings**. Pair under **Settings → Phone**. The phone needs a connection to the running Board Computer. LAN mode uses plain HTTP, so prefer Tailscale when connecting from outside your own network. Pairing needs no Board Computer account.

## Before the gate

- Check a route between two systems with public data before signing in. **Watch only** follows the planned route. **Set destination & watch** writes EVE waypoints through ESI. The engine checks the pilot's jumps against the watched route.
- App-set routes automatically reroute around likely camps when both paths have comparable coverage and the detour stays within the route's low-sec and null-sec counts. A detour that exceeds either count appears in the warning with its cost and security. The next hop stays in place. **Stop** keeps the current waypoints and continues watching. The global **Auto reroute** switch is on **Route**.
- Lead with the gate and side, the source (zKillboard, intel channel or the pilot's log), when the event happened, when it was observed, and coverage. Repeated kills with the same attackers can support a camp warning. Kill activity elsewhere by those attackers or a quiet interval after a streak can suggest dispersal. Show that evidence alongside the last kill. A feed gap means recent coverage is incomplete even when earlier evidence is available.
- Compare the shortest route and detour by extra jumps and the worst observed gate. A haul quote carries the origin, destination, load, ISK at risk and executable depth into **Check route**, where the pilot can compare route evidence with estimated trip profit and arm the watch.
- **Intel** shows nearby threats and scans. Use the Local roster, d-scan or probe results the pilot copies. Match intel channels and aliases under **Settings → Intel channels**, which shows the last matching line, expiry and what a pasted test line would trigger.

## Phone board

- The route shows the destination, jumps left and a progress strip. Green marks checked crossings without reported kills. Grey outlines mark unchecked crossings. Amber marks camp or kill evidence. Tap a striped segment for kill details.
- **Camp ahead** gives the crossing, distance and what to do. **Detour set** shows what the board avoided, the change in jump count or **same length**, and when to re-engage autopilot. The cue stays after camp evidence expires and clears when the pilot rejoins the original route, reaches the last detour waypoint if the rejoin is unknown, or ends the trip. **Stop reroutes** keeps the current waypoints and turns off further reroutes for that route. Route decisions and recovery details appear on the desktop **Route** page and in the event.
- **No charges** names the empty module. **Not watching** gives the reason the board cannot watch. Fresh combat alerts can still appear when the pilot’s position is uncertain. Alerts from alts carry the character’s name. An ordinary autopilot stop appears under the route header.

## During the fight

- **Tackled** shows the scram or point attempt from the combat log. **Under fire** names the attacker when known. The event detail carries the evidence for the alert. A scram or point log line confirms that the effect landed. An inferred attempt cannot confirm that tackle landed or remains active.
- Use short labels and visible states. Add text only when layout, color, icons and controls cannot convey the information. Put the newest urgent evidence first and surface stale or missing evidence where it affects the decision.
- **Speak urgent alerts** is optional Windows speech, with volume and **Play sample** in **Settings → Notifications**. On Windows and macOS, away alerts use the configured ntfy topic and paired phones that enabled notifications on the HTTPS board. **Deadlines** is selected by default. **Send test** checks delivery.

## After the fight

- Hull and capacitor countdowns appear inside **Tackled** or **Under fire**. The hull estimate uses recent incoming damage and appears below 30 seconds. The capacitor warning appears within 45 seconds of empty. Each countdown is announced once per fight.
- The capacitor estimate starts full. Own shots indicate cycling weapons, incoming hits indicate fitted repairers are running, and propulsion is assumed active in combat. Logged neuts and nosferatu change the balance. Compatible booster charges in the fitted modules and cargo extend it. An insufficient-charge log entry triggers **Capacitor empty** if the countdown has yet to fire.
- Open **Fights** on the desktop to review the encounter. A phone notification opens its event detail. The evidence graph plots logged damage in and out over time with markers for contact, tackle attempts, exit and feed or log gaps. The pilot's combat log can record an escape even when there is no killmail.
- Put fit-based estimates in a labeled area of Review, with the inputs and coverage that support them. Leave exact live HP unknown. Loose timing, incomplete logs and unknown fits can prevent an estimate.
- **Copy summary** prepares plain text with UTC times for a fight or a Local, d-scan or probe scan. The pilot can redact their name, ship or location before sharing. Summaries omit raw chat. **Copy prompt** hands the evidence to the pilot's chosen assistant.

## Between flights

- **Inbox** brings order exceptions and deadlines across alts into view with the owner, action and freshness. Keep the owner attached when opening that exact order in desktop **Trading → Orders**.
- **Reprice**, **Wait** and **Hold** use observed order-book position, the pilot's recent fills and the cost of relisting the remaining units against estimated remaining profit. Mark unresolved ranged buys **Unchecked**.
- **Performance** uses FIFO cost basis and posted wallet fees, including broker fees and sales tax. Leave incomplete totals blank. Identify the cause where known, such as an older purchase, a transfer, manufactured stock, a missing journal or an unallocated fee. The pilot can enter a known lot cost.

## Access and data

- Check routes with public data. Board sign-in grants character-data access and permission to set waypoints and open EVE windows. Prompt for either action permission when a linked pilot is missing it. In-game writes use CCP's official ESI. The app uses CCP-written logs and pilot-copied scans alongside public data and ESI. Keep game-window overlays out of the design. [Project scope](../CONTRIBUTING.md#game-client)
- A connected Assistant reads live state through `eve_computer`. `eve_computer_write` handles local changes. In-game actions use ESI and require the relevant EVE permission. The Assistant client handles per-call approval.
- Log files stay on this PC. Log-driven features require an English EVE client. A connected AI assistant receives what its tools return, including chat lines. Configured push destinations receive the enabled alert payloads. [Security](../SECURITY.md)

## Evaluation and experimental ideas

The opt-in warning lead-time record stores event time, receipt time, pilot position and cue time on this PC. **Diagnostics** shows how many warnings preceded the jump among arrival-side warnings matched to a logged crossing with unambiguous timing.

These experiments need validation on real encounters before they can support pilot decisions.

- **Preflight rehearsal.** Simulate mission waves against the current fit, including neut pressure, capacitor, ammo and tactical modes. Check mission wave and trigger coverage against observed logs.
- **Hunter arrival estimates.** Test whether recent kills and ship types can support a useful arrival range. Compare against a simple earliest-arrival model and track feed gaps and false positives. Avoid presenting inferred movement as an observed location.
- **Tank and capacitor ranges.** Compare simple repair-on and repair-off bounds with a model that accounts for uncertain starting HP and cycle timing. Verify which repair and neut events the game logs and how timestamp resolution affects the reconstruction. Test NPC cadence and hit quality as clues for ship count and range.
- **Duel and exit estimates.** Evaluate candidate fits from public losses against the pilot's fit. Verify hit-quality assumptions and measure calibration across encounters before using odds or a time-to-hull estimate. Record the inputs and gaps with every forecast. Keep any usable estimates in Review.
- **Debrief calibration.** Compare estimated outcomes with logged exits, losses and gaps in coverage. Test whether reaction time, applied damage by faction and site times improve the next estimate. Change thresholds only with the pilot's consent.
