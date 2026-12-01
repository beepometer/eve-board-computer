# Abyss encounter data

The tool reads combat dogma, weathers and hull eligibility from the installed
Tranquility JSONL export. The room pack was built against build 3754864 and
runs on any later build: a room is simulated when every NPC type it names still
reads as an Abyssal NPC with combat dogma. Rooms that fail that read are listed
in `coverage.unreadable_rooms` and left out. The result reports both builds.

## Rebuilding the pack

Download the [numbered CCP export](https://developers.eveonline.com/static-data/tranquility/eve-online-static-data-3754864-jsonl.zip)
as `sde.zip`. The [source manifest](../tools/abyss-room-sources.json) lists each
MediaWiki API URL, revision date, wikitext SHA-256 and licence. Download the
responses and rebuild offline.

```sh
mkdir -p wiki-snapshots
python3 - <<'PY'
import json
import pathlib
import urllib.request

sources = json.loads(pathlib.Path("tools/abyss-room-sources.json").read_text())["sources"]
for source in sources:
    request = urllib.request.Request(source["api"], headers={
        "User-Agent": "EVE Board Computer room audit (github.com/beepometer/eve-board-computer)"
    })
    with urllib.request.urlopen(request, timeout=30) as response:
        pathlib.Path(f"wiki-snapshots/{source['revision']}.json").write_bytes(response.read())
PY
python3 tools/import-abyss.py sde.zip wiki-snapshots/232812.json \
  src/EveBoardComputer/Services/Abyss/rooms.json --source-dir wiki-snapshots --audit abyss-sde-audit.json
```

The optional audit holds local CCP dogma for NPCs, missile charges, weather
beacons, filaments and eligibility lists. To update the pack, review changes to
NPC types and effects, beacon operations, rosters, counts and starting HP
before updating the source locks.

Each recovered roster records its revision and the ordinal of its source table
within the tier. Member starting states link to the corresponding profile in
the manifest. The manifest also supplies local observations for the rebuilt
pack. Starting percentages are approximate guide values. The
Firestorm-specific percentages apply only to members with a documented
Firestorm value. An explicit room fraction applies to weather-adjusted maximum
HP and takes precedence over dogma. Otherwise the NPC starts with its SDE shield
charge (264), or full weather-adjusted shields if the attribute is absent.
Absolute armor damage (266) and hull damage (3) are subtracted once from the
weather-adjusted maxima. Each starting value is clamped to its layer's maximum
and zero. Shield recharge and repairs use the weather-adjusted maxima.
Recorded structures in archived tables are evidence for the hazard gap.

## Coverage audit, 2026-12-01

| Tier | Previous variants | Current variants | Previous pending | Current pending |
| --- | ---: | ---: | ---: | ---: |
| T0 | 25 | 26 | 3 | 2 |
| T1 | 25 | 50 | 15 | 13 |
| T2 | 17 | 19 | 6 | 5 |
| T3 | 10 | 15 | 12 | 10 |
| T4 | 2 | 10 | 11 | 10 |
| T5 | 9 | 11 | 5 | 4 |
| T6 | 2 | 2 | 4 | 4 |
| Total | 90 | 133 | 56 | 48 |

Eight source tables are now represented in full within their documented scope.
These are T0 Lucid Escort/Aegis, T1 Grip Tessera and solo Drekavacs, T2 Twilit
Overmind, T3 Bathyic Overmind and Scylla/Ephialtes, T4 Deepwatcher escorts and
T5 Deepwatchers. The 43 additions include 35 variants from archived tables. The licensed roster sources leave observed weather and
entry class unspecified. The model runs its existing conditional scenarios for
all five weathers, leaves coverage scopes unverified, and retains the existing
verdict policy.

### Tables still pending

- **T0** — Needle Tessella swarm, mixed Needle and Lance Tessellas.
- **T1** — Pacifier/Skybreaker group, Needle/Lance swarm, Photic Overmind, Lucifer frigate trio, Cynabal escort, Ixion escort, Lucid/Ephialtes mixed swarm, Lucid cruiser escort, Karybdis Foothold escort limits and weather-specific starting HP, Damavik trio, Vila fleet, Leshak with optional drone escort, Devoted frigate trio.
- **T2** — EDENCOM battleship/cruiser/frigate mix, Embergrip/Blastgrip escorts, Lucifer cruiser/frigate mix, Striking/Tangling Leshak starting HP, Sansha.
- **T3** — EDENCOM mix, Lance/Rodiva roster, Grip Tessera escorts, Elite Cynabal escorts, Deepwatcher escorts, Lucid Firewatcher/cruiser mix, Karybdis Frontline escort and starting HP, Kikimora/Rodiva/Drekavac combinations, Leshak/Gazedimmer and Renewing Leshak starting HP, Sansha.
- **T4** — EDENCOM mix, five Grip Tessera escorts, Elite Cynabal/Ixion escorts, Karybdis Vanguard escort, Lucid/Drifter cruiser and frigate alternatives, Vedmak/Damavik mix, Leshak mix, Vila mix, Kikimora/Rodiva/Drekavac combinations, Sansha.
- **T5** — Lance Tessella swarm, Angels, the empty Sleeper table header, Sansha.
- **T6** — EDENCOM, Angels, Sleepers, Sansha. The old room table lists four Deepwatchers. The newer mechanics page describes trios. The records leave this conflict and possible escorts open.

### Other evidence checked

- The room page history ends at revision 232812 in the inspected API response.
  Its talk page is absent. The older general Abyss talk page covers mechanics
  and rewards. EveCraft revision 25505 is a translation of the same room list
  with the same empty high-tier tabs. [UniWiki history](https://wiki.eveuniversity.org/index.php?title=Possible_rooms_in_Abyssal_Deadspace&action=history) · [General talk page](https://wiki.eveuniversity.org/index.php?title=Talk:Abyssal_Deadspace&oldid=165888) · [EveCraft revision](https://wiki.evecraft.ru/index.php?title=Possible_rooms_in_Abyssal_Deadspace&oldid=25505)
- Abyssal.Space exposes room-level observations. QSNA groups observations
  into per-NPC minimums and maxima. Those marginals do not establish which
  NPCs appeared together. No dataset redistribution grant was located. Abyss
  Tracker's public run details supply timing and loot. Its ingestion schema
  accepts rosters. [Abyssal.Space](https://abyssal.space/) · [QSNA](https://www.qsna.eu/eve/abyss) · [Abyss Tracker API](https://api.eveworkbench.com/swagger/v1/swagger.json)
- The linked NPC spreadsheet supplies combat stats. Lurker resources, public
  forum and Reddit discussions, and video or fleet guides help identify room
  families. The available evidence did not establish complete licensed
  compositions for the blank tabs. [NPC spreadsheet](https://docs.google.com/spreadsheets/d/1SsYX2utsKnMxGBUA8cDuLsoE7XHy20lqIJJ6AFAocQU/edit) · [Lurker public topics](https://discord.com/topics/529383934350458891) · [Room overview](https://www.youtube.com/watch?v=LJBCZ4fwxKA) · [T6 Dark guide](https://my.minmatar.org/learning/guides/abyss-duo-jackdaws-t6-dark/)
- CCP's dungeon metadata provides entry restrictions and archetypes.
  The SDE-based NPC reference, fitting datasets and Hoboleaks complements
  contain NPC stats and attributes. The inspected tables contain no server
  composition or selection rules. [CCP static-data guide](https://developers.eveonline.com/docs/guides/staticdata/) · [SDE-derived NPC catalogue](https://pkg.go.dev/eve-cyno.dev/go/data/abyss) · [Hoboleaks complements](https://sde.hoboleaks.space/) · [Pyfa v2.70.1](https://github.com/pyfa-org/Pyfa/tree/v2.70.1)

## Runtime evidence

`eve_abyss_check` checks one tier and weather. It reports known rooms where
the modeled fit loses a ship or reaches the 1,200-second timer on fresh entry.
Each warning identifies the full NPC roster, source, weather strength and
entry policy. Its breakdown comes from that same pocket. It includes the
entry and end state, layer damage, damage by NPC type, capacitor and repair
events, and timestamps relative to the pocket or run as labeled. An empty
warning list means the tested fresh entries did not trigger either failure.
Solo viability remains unknown.

`rooms` has one row for every checked room, hardest first: cleared and tested
cases, worst incoming damage per second after resists, slowest clear, and the
lowest hit points and capacitor reached. `hardest_rooms` previews the first six.
Compare incoming damage with `weather_fit.tank_repair_hp_s`.

Set `stress: true` to see hypothetical repeated and mixed three-pocket
sequences. `run_timing` shows the 1,200-second budget, slowest successful exit,
and how many cases timed out. `/run_timing/timeout_sequences` lists the ordered
room IDs, the pocket where time expired, and the case ID for room detail.
Larger lists are available via `detail_fields`. The clock includes combat,
travel, drone recalls, recovery pauses and gate transit. Optional loot trips
are outside the tool estimate. Each stress warning shows elapsed run time.
Entry and end snapshots show carried HP, capacitor, booster charges and
remaining drones from the modeled flight. Abandoned drones stay behind.

The tool also reports hull eligibility, the filament requirement, fit and
skill assumptions, and fit stats for both weather rolls. The entry rules
describe the hull and trace. Activation location and inventory require
separate evidence.

Coverage counts distinct EVE University family/table keys and known variants.
Pending entries can include partially filled tables that also contribute to
the known count. Runtime roster observations are counted separately.
Unmodeled hazards and simulation limitations appear in coverage, even when
there are no warnings. Fit stats show sustained tank with
the Assault Damage Control burst inactive. In the encounter model each
hardener has its own paid cycle, and Assault Damage Control uses its dogma
duration and reactivation delay.

The engine keeps a local ledger for the followed pilot. It uses confirmed
entry, exit and transfer messages from the gamelog, plus the SDE-mapped
in-pocket ESI position as a fallback for a late or missed entry. NPC combat
in the same batch as the first pocket fix can bound the entry too. An ESI
location or the first NPC event establishes that the run had started by then.
A filament label can come from a matching activation message or an unambiguous
cargo delta on a ship loss. The two-minute activation window allows for
entry and log delivery latency. Activation identifies the filament but only an
entry message marks the start of the run timer. A cargo delta requires a
captured stack and an exact decrease of the number of filaments the trace uses.
When the snapshot has no filament stack and the log has no activation,
tier and weather remain unknown. Fleet activation and
occupancy are separate. A one-seat cruiser trace establishes one entrant.
Lower-class entries stay unknown without occupancy evidence. This also
applies to old lower-class records labeled from activation wording. Each
entry records its ESI asset snapshot when authorized. Loaded charge rows are
matched to each module by slot, with cargo kept separate. A comparable attempt
requires a complete, timestamped ship and asset snapshot newer than the entry
marker. Older snapshots can supply inventory context. The matching signature
includes skills, implants, tactical mode, loaded ammunition, cargo and SDE build.
A tactical destroyer also needs observed mode.

The undock warning uses the same slot and cargo read. It requires coherent
ESI pages and a ship and asset generation newer than the logged undock, which
bounds the preceding station refit. Missing or stale generation timestamps
leave the warning silent. Optional scripts are kept in the fit. An unscripted
module can still operate. [CCP ESI caching guidance](https://developers.eveonline.com/docs/services/esi/best-practices/)

Hits, misses and effects establish at least one NPC with that name. ESI
location supplies a solar system, which can stay the same across all three
rooms. When a transfer message is missing, the recorder looks for a new NPC
name within the first 15 seconds of resumed NPC combat after at least one minute
of NPC silence. The minute allows for missed or interrupted volleys, and the
short resumption window allows a shared NPC to appear before a new one. The
inferred room starts at the first NPC event in that burst. Its predecessor ends
at the last logged activity, including cache hits and automatic cargo approach.
Those timestamps bound the unobserved transfer. The recorder keeps at most
three rooms, with the damage assigned to each and evidence sources for their
boundaries. Optional HP anchors supply per-layer sampled minima. A confirmed
ship loss establishes zero hull.

### Automatic post-run reports

The engine builds one local report in the pilot ledger when the run closes.
A conduit or loss log, killmail, or position outside the pocket can close a
run. At the 1,200-second observation deadline, a run with no confirmed ending
gets an `end_unobserved` report. Late log or killmail evidence can replace
that result in place. A position exit bounds the end and does not establish
a clear. The clock gives elapsed seconds when the entry and end are marked.
When either boundary is uncertain, it gives the observed lower bound where
evidence supports one. A loss links to its killmail when available. A final
blow from Unstable Abyssal Depths (CCP type 47465) identifies `timer_expired`.
A known combat final blow takes precedence over the clock. [CCP Abyssal Deadspace support](https://support.eveonline.com/hc/en-us/articles/360000852629-Abyssal-Deadspace)

`eve_abyss_last_run` reads the latest run by default. Pass `runIndex: 1`
for the next older run, or pass its `run_start` as `start` to keep selecting
the same run as newer ones arrive. The `rooms` table includes observed
boundaries, minimum NPC counts, rates and model status. Follow the JSON
Pointers in `detail_fields` for combat rows, neutralizer events, model cases,
cargo and samples. For example, `/rooms/0/Combat/Incoming` shows first-room
damage by source. Pass the same detail path and run start with `next_cursor`
when continuing a page. The live observation is available before the
post-run report exists.

Combat seconds span first to last logged NPC contact in each observed room.
Misses and named effects are contact. First and last shots include hits and
misses. DPS divides logged NPC damage by the same room span or the sum of room
spans for the run. A single-timestamp span has no rate. Environmental
damage and shots at cache structures appear in the shot breakdown with
their own names. Incoming peak damage uses a rolling ten-second window
that excludes hits exactly ten seconds apart. Counts are lower bounds of
one per observed name in a room. Grouped weapon lines count as one logged
hit or miss. Neutralizer events retain measured GJ where logged. Named
scram and web attempts are evidence of activity. The log does not establish
their duration.

Quiet time is the observed room interval outside the combat span. Inferred
transfers can leave unassigned time between rooms. A loot window spans
cache shots and container notices. It can include travel and pauses. The
actual time spent looting is unknown. Clear time is a first-to-last-contact
proxy when a subsequent room or an explicit completion supports it. A kill
estimate is the final outgoing hit before that NPC name stops appearing,
with further hostile activity or room progression. Target swaps, range,
identical names and missing lines leave exact kill times and counts unknown.

Cargo uses complete, dated ESI asset generations for the same actual ship
and fitted module types. The entry generation must be within 45 seconds of
the recorded entry. The post-run generation must follow the observed end
within two minutes. The engine attempts the snapshot at closing. If either
generation is stale, undated, or incomplete, the report gives the reason.
It also reports unavailable cargo for a ship loss. The delta combines cargo
and loaded charges, and labels filament, ammunition, paste and booster
decreases. An entry generation after activation can already exclude the
filament or other supplies. Net cargo gains can include transfers. Valuation
uses the existing CCP average-or-adjusted price service. Unpriced totals
remain unknown.

Model comparisons run asynchronously with the recorded fit and skill levels,
implants, and the known tier and weather. Each room is matched against pack
rosters by the set of observed NPC names and their minimum counts. Multiple
matching variants are possible. Each runs the same fresh-room policies
and weather rolls as `eve_abyss_check`, using defense mode for tactical
destroyers when the initial mode was unobserved. Active booster effects and
in-run module state changes can be absent from the fit evidence. Compare
observed combat with modeled hostile-clear seconds, incoming HP/s and applied DPS. Modeled
pocket time also includes the approach to the gate and activation. Rooms
with no matching pack entry are labeled `missing_from_pack`. The report
resolves the shared Karybdis Tyrannos and Scylla Tyrannos combat-log names
against the CCP Drifter types in each candidate roster. Tier, weather and
trace evidence still constrain the candidates.

The report has an empty `samples` collection for timestamped HUD values.
A future sampler can append samples for a pilot and run start via
`AbyssHistory.AppendReportSamples`. The engine can restore the current entry
and current room start through `ActiveRun` after a restart. Its room index
is zero when the room number is unknown. Percent fields use the 0–100 scale.
Individual missing sample fields stay unknown.

Personal history reports recorded outcomes in the requested tier and
weather, with a separate count of confirmed solo runs matching the loadout.
Public telemetry and killmail evidence are separate sources.

The existing CCP/zKillboard and EVE-KILL feeds supply in-pocket ship losses
with Abyss NPC attackers. The cache stores the victim hull, attacker type IDs
and date. Pods and out-of-pocket losses are excluded. NPC participation
indicates lethal evidence for a hull class. The killmail remains an incomplete
view of the room, and provides neither a tier nor a weather by itself.

### Local Devoted Knight observation

A T1 Firestorm destroyer log in AD025 on 2026-11-30 records at least one
Devoted Knight from 22:32:49 through 22:35:38 UTC. Incoming damage was 7,665,
with 39.2 DPS before the first capacitor warning and 63.5 DPS from that
warning through the final hit. The largest hit was 827 at 22:34:59 UTC
(Wrecks). SDE type 56148 has a 312 EM and 208 thermal base volley every 3.5 s,
a 160 GJ neutralizer every 10 s at 10 km with 3 km falloff, and a 50% web.

Killmail 140272151 records two Navy Cap Booster 200 charges in the Small
Capacitor Booster II slot and none in cargo. The entry asset capture omitted
that loaded stack. The killmail establishes the load at loss. The initial
charge count, injector use and observed tactical mode remain unknown.

The read-only T1 Firestorm model with those two charges loaded and no spares
still fails all eight fresh-entry cases against the Knight. In the earliest
ship loss, the model uses both charges, first misses a repair due to
capacitor at 67 s and loses the ship at 103 s. Those are modeled times. The logged
capacitor warning came 126 s after first contact.

### T1 Karybdis observations

The pinned T0 Sleeper tables list a solo Ephialtes Lancer and no Karybdis.
For T1, revision 213993 table 16 lists Foothold alone or with one Lancer,
table 17 pairs Foothold with the scrambling Scylla (Nullwarp), and table 18
pairs that Scylla with a Lancer. Revision 165921 tables 13 and 14 also list
solo Foothold and Foothold with the scrambler. The older table 3 allows up to
two Lancers, while revision 232812 T1 Sleeper table 3 caps the group at two
NPCs. The modeled Lancer pair follows the overlap. The second Lancer
remains unresolved. T2 Sleeper table 5 already supplies Rearguard with
two Ephialtes Obfuscators. Frontline is listed under T3 in the pinned source.
[UniWiki revision 232812](https://wiki.eveuniversity.org/index.php?title=Possible_rooms_in_Abyssal_Deadspace&oldid=232812) · [Revision 213993](https://wiki.eveuniversity.org/index.php?title=Possible_rooms_in_Abyssal_Deadspace&oldid=213993) · [Revision 165921](https://wiki.eveuniversity.org/index.php?title=Possible_rooms_in_Abyssal_Deadspace&oldid=165921)

The Confessor log records both Karybdis and an Ephialtes Illuminator. The pinned
T0–T2 tables provide no joint roster for them. The checker includes the
observed minimum of one of each for T1 Exotic destroyer entries and counts
it as an observation. Both weather strengths are simulated because the
log leaves the roll unknown. The Arbitrator room matches the archived
one-Lancer roster by observed names and minimum counts.

The CCP build 3754864 dogma below uses shield, armor and hull order for HP
and base resistances. Turret damage is per cycle. Both Ephialtes launch
Praedormitan Missiles (type 30428) every 10 s. Karybdis has no dogma orbit
radius. The model uses its existing 15 km fallback. UniWiki describes
Karybdis retreating at about 300 m/s and following an accompanying Lancer
in orbit. [CCP build 3754864](https://developers.eveonline.com/static-data/tranquility/eve-online-static-data-3754864-jsonl.zip) · [UniWiki mechanics revision 233224](https://wiki.eveuniversity.org/index.php?title=Abyssal_Deadspace&oldid=233224#Drifters_and_Seekers)

| CCP type | Max HP | Starting HP in Exotic | Resists in each damage type | Turret and missile damage | EWAR | Max / cruise speed, dogma orbit |
| --- | --- | --- | --- | --- | --- | --- |
| Foothold (47953) | 40,000 / 10,000 / 20,000 | 3,356 / 431 / 10,710 | 50% / 50% / 0% | 125 each damage type every 5 s, 60 km optimal + 20 km falloff | None | 300 / 300 m/s, absent |
| Rearguard (47954) | 40,000 / 10,000 / 20,000 | 9,112 / 1,617 / 9,982 | 50% / 50% / 0% | 250 each damage type every 5 s, same range | None | 300 / 300 m/s, absent |
| Lancer (48234) | 2,500 / 1,500 / 1,000 | Full | 10% / 10% / 0% | 60 EM + 60 thermal every 4 s, 12 km optimal + 10 km falloff. Missile 33.2 kinetic + 33.2 explosive | None | 1,400 / 1,000 m/s, 10 km |
| Illuminator (48237) | 2,500 / 1,500 / 1,000 | Full | 10% / 10% / 0% | 40 EM + 40 thermal every 4 s, same range. Missile 24.9 kinetic + 24.9 explosive | 25% target paint, 5 s cycle, 20 km + 40 km falloff | 1,400 / 1,000 m/s, 10 km |

Foothold has no shield recharge or repair in the SDE. The older wiki
estimate starts it at half hull with empty shields and armor. The newer
prose describes low shield and armor and roughly 40% hull, while its table
describes half damage on all layers. The model uses the SDE shield charge
and armor and hull damage attributes. Their sum in Exotic is 14,497 HP.
The two logs record 14,495 HP (133 Hammerhead hits) and 14,502 HP (33
grouped laser hits) dealt to Karybdis. Both are consistent with the dogma
total using a tolerance of one HP per rounded damage line. The logs cannot
establish the individual layer starts. [Revision 213993](https://wiki.eveuniversity.org/index.php?title=Possible_rooms_in_Abyssal_Deadspace&oldid=213993) · [Revision 232812](https://wiki.eveuniversity.org/index.php?title=Possible_rooms_in_Abyssal_Deadspace&oldid=232812)

The fit diagnostics in `AbyssCalibrationTests.KarybdisRun` use fresh entries,
all-V skills, no implants or combat drugs, and the supplied fits. The Confessor
starts in sharpshooter mode. Modeled times run from pocket entry to hostile
clear. Logged times span first to last hostile contact. Incoming comparisons
use applied NPC damage and exclude 890 boundary damage from the Arbitrator.

| Fit | Logged combat | Modeled clear | Logged NPC incoming | Modeled NPC incoming |
| --- | ---: | ---: | ---: | ---: |
| Arbitrator | 252 s | 108–117 s | 2,635 HP (10.46 HP/s) | 229–394 HP (1.96–3.65 HP/s) |
| Confessor | 197 s | 99–123.5 s | 891 HP (4.52 HP/s) | 291–297 HP (2.39–2.96 HP/s) |

Both sets of scenarios model effectively zero damage from Karybdis. The
logs record 2,577 from ten hits on the Arbitrator and 439 from two hits on
the Confessor. The poor-tracking turret is sensitive to range, heading
and angular velocity. The model uses its generic orbit and policy-driven
flight paths. The logs lack geometry and show that the Arbitrator hit
Karybdis first at 110 s and returned fire to the Lancer after Karybdis's
last logged hit. The model clears the Lancer at 29–35 s and then finishes
Karybdis. The first damaging Confessor volley on Karybdis came 117 s in,
and 20 laser volleys missed Karybdis. These timing and incoming gaps remain
uncalibrated. The test asserts the room coverage, simulated clears and
starting-HP agreement and reports the combat deltas.

### Abyssal.Space and QSNA

Checked on 2026-12-01. Abyssal.Space's robots file has an empty `Disallow`
directive for `User-agent: *`. The about, terms and privacy URLs returned
the same app shell. The published footer reserves CCP's rights and describes
the site's use as limited permission from CCP. I found no explicit prohibition
on the public API reads reviewed. The MIT licence on the recorder covers its
code. The app uses only public roster observations and credits [Abyssal.Space
by ShiVAs](https://abyssal.space/). [Crawler rules](https://abyssal.space/robots.txt) · [Published footer](https://abyssal.space/telemetry/67f171c23ec1ff86f9065ab7) · [Recorder](https://github.com/shivas/abyss-blackbox)

On lookup, the app requests one public results page and up to three run
details for the selected tier, weather and entry class. Requests are spaced
by one second per host. The normal cache lasts 24 hours with a one-hour
retry delay after a partial or failed request. Results discard test-server
entries, zero-duration records and ambiguous NPC counts. The cache retains
normalized NPC types, counts, room position and timing, capture date and
scope. Raw recordings, combat logs and API snapshots are excluded from the
repository and the cache.

On 2026-12-01 the QSNA response with SHA-256
`602d57ed05a411fb0302c3074468c2d71e27d86292ba1b987735acde62437eab`
listed 47 T0 Angel rooms with one enemy apiece. Elite Lucifer Dramiel
(type 56347) appeared in two, and the per-NPC occurrence counts summed to
47. The T0 lookup checks that single-enemy condition before adding the
roster. Its observed weather and entry class remain unspecified.
[QSNA statistics](https://www.qsna.eu/api/eve/custom/abyss/stats)

## Abyss HUD samples

The Windows tray checks the followed pilot's open recorder run every 2.5 seconds. **Record Abyss HUD** in Settings → Characters controls sampling. The Windows default is on. Capture starts with the local run recorder, including after a Board restart, and stops on exit, loss, the 20-minute deadline, a change of pilot, window loss or shutdown. The tray matches the EVE window's pilot title and process and copies only the calibrated region in physical client pixels. It leaves window focus and game input to the pilot. Minimized, covered, unfocused, off-screen and uncalibrated ticks produce gaps.

The sampler writes `abyss-hud/<pilotId>/<runStartUtcTicks>.jsonl` under the Board data folder. Each file has metadata, timestamped ticks and stop or resume records. Ticks carry UTC, monotonic elapsed time, capture and parse timings, quality, calibration revision, and any visible readings. The tray flushes every four ticks, on a room change and at stop. It resumes after an incomplete trailing line and retains up to 32 sidecars per pilot with a 512 KiB limit per file. Late exit or killmail evidence clips ticks to the corrected run interval. The files contain no stored frames, window titles or raw OCR text.

The run report includes observed shield, armor, hull, capacitor and speed, attributed to `abyss_hud`. Percentages use 0–100 and speed uses m/s. Missing readings are omitted and observed zero is preserved. A review with matching prediction, pilot, gamelog, listener and time window can use the armor and hull samples. It reports per-room HUD counts and sampled minima when gates are supplied. Sampled minima can miss lower values between ticks. Existing pilot anchor readings use 0–1 at ingestion. HUD values have heuristic visual confidence scores.

### Calibrate from saved client frames

Extract physical client-area frames with the title bar and desktop cropped out. Use a clear frame from the classic HUD, mark the center and outer radius of the medallion in pixels, and pass the frame's basename as the seed. The entire folder is evaluated offline. Frames at a different size yield gaps. Recalibrate after changing the HUD layout or client size. Preview HUD layouts require a separate reader profile.

```powershell
dotnet .\eve-board-computer.dll --calibrate-abyss-hud <pilotId> "C:\Tools\eve-wtbyss-frames\<utc>" <HHmmss_fff.jpg> <x> <y> <radius>
```

The standalone Windows executable accepts the same arguments. The command writes a versioned `abyss-hud/<pilotId>/profile.json` in the configured Board data folder after the seed passes validation. Add `--samples` to print one JSON line per frame for comparison with visible gauge values.

For capacitor, add `--capacitor <spokes> <fitRunStartUtcTicks>` and use a seed with a visibly full gauge. The supplied run must have a recorded fit. Live capacitor values require that fit key and a readable cell pattern. An all-dark capacitor yields a gap. Add `--speed-ocr` to enable English Windows OCR on the speed readout. Missing recognition yields a gap. Microsoft documents package identity as a requirement for supported desktop OCR use. [Windows OCR documentation](https://learn.microsoft.com/en-us/uwp/api/windows.media.ocr)

## Tactical simulation and public-run calibration

The trace rules use CCP SDE type lists 92, 233, and 57, including their type and
ship-group exclusions. A solo frigate or destroyer still creates a fleet and
opens its trace with three or two identical filaments respectively. One ship
can enter. Cruisers use one filament and have one seat. A Gnosis is a
battlecruiser and has no eligible trace. The filament type comes from SDE
weather and tier attributes 2760 and 2761. [CCP support](https://support.eveonline.com/hc/en-us/articles/360000852629-Abyssal-Deadspace) · [CCP frigate patch notes](https://www.eveonline.com/news/view/patch-notes-for-eve-online-onslaught) · [CCP destroyer patch notes](https://www.eveonline.com/news/view/patch-notes-for-version-18-09)

The simulation steers the fit and the NPCs independently, applies relative
angular velocity, and uses NPC dogma for approach speed, orbit speed, weapon
range and EWAR range. An NPC with no orbit attribute holds 15 km, the radius of
EDENCOM battleships that carry one, and reports `npc_orbit_dogma`. The initial NPC positions and short aggro delays are
scenario assumptions. Roster data does not establish per-NPC activation or
respawn schedules.

The pilot scores a kill by the incoming pressure it would remove divided by
the time needed to kill the target. Direct damage uses projected application
against the fit’s tank layer. For painters, webbers and scramblers, the pilot
also recomputes the surviving NPCs’ damage with that effect source gone. A
neutralizer gains priority when the fit’s stored capacitor and peak recharge
would fail to cover module use during the engagement. Remote repairers gain
priority in proportion to how much of the pilot’s applied damage they could
undo on allies in range. Kill time uses remaining shield, armor and hull,
their resistances, weapon and drone application, available charges, and the
earliest projected damage after lock, approach, reload and flight delays.
`DamageFirst` ranks targets by their own applied damage removed per second
spent killing them. The pilot refreshes scores every two seconds or on a kill.
A new locked target needs a 20% advantage over the current one to justify
interrupting weapon cycles and spool.

The pilot checks its firing course against the room’s hostile weapon and
EWAR envelopes. It can hold separation from a longer-range launcher while
faster paint or tackle ships close on their own. Its longest usable charge
sets the outer gun envelope, with drone control available while closing.
The course is constrained by reach and lock range to the damage target.
The forecast uses five seconds, about one short EWAR cycle, so the ship
starts turning before crossing an envelope. It allows a kilometre to turn
at the edge of an envelope. For webs and neuts it uses optimal plus half a
falloff, the existing preferred-range convention. For other EWAR it uses
the application cutoff at three falloffs. The pilot can still spiral against suitable
slow-tracking guns. It can switch to compatible ammo from the supplied
cargo, pulse the prop module and reserve heat for pressure. T3D mode bonuses
come from dogma with a 10-second switch cooldown.
New module attributes apply on the next cycle. Remaining heat, consumables,
HP and capacitor carry over. The model allows a bounded recovery pause before
an intermediate gate. [Tactical Destroyers](https://wiki.eveuniversity.org/Tactical_Destroyers) · [Pocket geometry](https://wiki.eveuniversity.org/Abyssal_Deadspace)

Mobile drones launch from the pilot's current position and can continue an
attack after the target leaves command range. They approach at fitted maximum
velocity and switch to cruise near the dogma orbit radius. They resume
propulsion if separation grows beyond weapon optimal or the orbit radius.
Cruise uses one speed budget for radial motion and circling. Drone velocity
changes use the same mass-and-agility response as ships. Each volley uses the
resulting relative angular velocity, target signature and turret range. The
model schedules shots inside optimal plus one falloff or the orbit radius,
whichever is farther. Dark modifies maximum velocity (attribute 37) and
turret range. Drone cruise uses its separate dogma attribute (508). The
model picks the legal flight with the highest paper DPS from the bay and
does not replace its drones automatically. Enemy fire on drones and drone
losses in combat remain unmodeled. [CCP accuracy mechanics](https://www.eveonline.com/news/view/upcoming-balance-changes) · [CCP Abyss weather](https://support.eveonline.com/hc/en-us/articles/360000852629-Abyssal-Deadspace)

Nosferatu supplies zero capacitor in the model. NPC drainable capacitor is
unverified and reported as `nosferatu_npc_capacitor`. The Arbitrator log had
278 drain events at +0 GJ. Standard Nosferatu eligibility uses remaining GJ
since Odyssey 1.1. [CCP Nosferatu balance notes](https://www.eveonline.com/news/view/28-ships-later)

### T1 Arbitrator observation

The 2026-12-01 room had three Devoted Hunters. Five Hammerhead I maximize the
fit's paper DPS. The log also records a Hobgoblin I firing alongside up to
four Hammerheads. The 147 Hammerhead shots hit 112 times and delivered
12,016 HP. The 41 Hobgoblin shots hit 34 times and delivered 2,239 HP. The
two types together dealt about 85 HP/s from first to last fire, with the
opening minute spent before the first drone hit.

`AbyssCalibrationTests.ArbitratorDevotedHunterRun` checks the documented
roster at both T1 strengths in Exotic and Dark. The fit's paper DPS and
capacitor are reconstructed from the tool snapshot and drone control from
the 40 km log warning. With the first volley anchored at 64 s, the test
requires two kills by the observed expiry at 233 s after contact. For the
four-medium/one-light flight it uses a lower bound of 133 s. Two full NPC
starting HP pools of damage first appear in the log at 157 s, with six
4-second cycles of allowance for the modeled flight's steadier cadence and
unknown target switches. The record does not identify individual Hunters or
confirm the weather.

The [calibration fixture](../tests/EveBoardComputer.Tests/Services/Fixtures/abyss-calibration.json)
contains 19 fit, tier and weather cohorts from the first two public Abyss
Tracker pages for each sampled cell. It includes deduplicated submissions with
a public fit ID and a reported ship count of one. The fixture retains
normalized fitting selections and derived counts and medians with source page
hashes, submission dates and reported loot categories. Fit labels, character names, raw run records and
Abyssal.Space rosters are excluded. A fitting's equipment and ammunition are
reported facts. The public API does not publish a data licence. [Abyss Tracker](https://developers.eveonline.com/docs/community/abyss-tracker/) · [EVE Workbench API](https://api.eveworkbench.com/swagger/v1/swagger.json)

The harness evaluates 24 documented three-room sequences with equal family weight
across both permitted weather strengths and initial distances from 35 to 70
km. It models all-V skills and the
published EFT's fitted implants. Timing uses the median of simulated clears
and compares it with the reported median for survives with durations in
1–1,200 seconds. The benchmark adds `CacheAndLootSecondsPerRoom` (26 seconds)
per cleared pocket to the elapsed time and counts it against the 1,200-second
deadline. This is the median destruction-to-loot interval for 100 matched cache
events sampled from public T4–T6 Abyssal.Space telemetry. Combat can overlap
that interval. [Example telemetry timeline](https://abyssal.space/telemetry/62a10c9146cf5233d0f35536)

The acceptance band is the greater of 90 seconds and 25% of the source median.
A cohort also requires agreement on majority survival. The scored `BENCH`
line uses all documented room families. `BENCH NO EDENCOM` repeats the sampling
with EDENCOM excluded to show sensitivity to its inclusion. QSNA reports
CONCORD/EDENCOM in 4.65–4.76% of classified T4–T6 pockets. [QSNA statistics](https://www.qsna.eu/api/eve/custom/abyss/stats)

The samples cannot establish population loss rates. The source records do
not pair skills, piloting, loot travel, room sequence or weather strength
with the fit and outcome. The two high-tier Retribution exports carry remote
armor repairers and lack local repairs. Their one-ship labels do not establish
that those runs received no fleet repairs, so the harness reports a fit with a
remote repairer and no local repair as a fleet fit and leaves it unscored. The public Abyssal.Space sample
returned no paired solo Firestorm Confessor fit and outcome. The T1
public listing independently showed frigate hulls in results with cruiser and
destroyer trace labels, so those labels alone cannot establish solo evidence.

On a Windows test host with the pinned SDE, run the report with
`dotnet test --filter FullyQualifiedName~AbyssCalibrationTests --logger "console;verbosity=detailed"`.
Set `ABYSS_REQUIRE_CALIBRATION=1` to require every cohort to meet the acceptance
band. Run `python3 tools/import-abyss-calibration.py
 tests/EveBoardComputer.Tests/Services/Fixtures/abyss-calibration.json` to
refresh the same cohort IDs from the current public pages. Pass
`--snapshots` and `--captured` to regenerate from retained source responses.

## Solo verdict release gate

The held-out check requires at least 80% correct on verified clears and at
least 80% correct on verified losses, separately for frigates, destroyers and
cruisers. Each hull class needs at least five verified examples of each
outcome, from distinct pilots per outcome. An abstention counts as incorrect
for a verified case. Insufficient sample size blocks verdicts. The benchmark
uses the same simulation model as the tool. A loss requires a modeled loss
or timeout under the recorded encounter conditions. Disagreement among the
applicable modeled scenarios counts as an abstention.

Use attempts outside the earlier 19-cohort benchmark's pilots and fits.
Score only attempts with verified actual solo occupancy, tier, weather,
a starting fit and supplies, and enough ordered room evidence to reconstruct
the relevant fight. A one-seat trace can establish occupancy. A lower-class
filament activation or one upload cannot establish occupancy. A killmail
gives fitted items at destruction and NPC damage contributors. Unverified
weather, missing prior pockets, skills, implants or starting ammunition are
evidence gaps. Source rows with those gaps count toward the audit, outside
the score. Fresh-entry simulations and fixed-roster checks remain diagnostics.

The [source audit](../tests/EveBoardComputer.Tests/Services/Fixtures/abyss-holdout-audit.json)
covers 24–27 November 2026 EVE Ref archives of CCP ESI killmails sourced
through zKillboard, six Abyss Tracker public run pages, and selected public
Abyssal.Space run detail responses. The audit records source URLs and SHA-256
hashes. It retains fitted item IDs and NPC damage contributors from selected
killmails, normalized public fits, and the timing coverage of selected
telemetry. It publishes no pilot names or raw telemetry. A listed tier
candidate comes from the intersection of documented NPC appearances.
Incomplete room tables mean even a single candidate needs corroboration.
Filaments carried in the loss inventory are recorded separately.

The loss archive supplies NPC participants and the items at destruction.
It lacks earlier pockets, starting consumables and exact weather. The app's
local killfeed added one frigate record with the same limitations. Abyss
Tracker supplies outcomes and linked EFTs but lacks ordered rooms and
in-space state. The sampled Abyssal.Space records supply room clocks and timed events.
Some include a fitting hash alongside the hull, with no paired EFT and skill
sheet. None of those sources established a replay with all required inputs.
The T5 Dark Sacrilege published fit remains a diagnostic comparison against
documented room sequences. The Firestorm Marshal and Kikimora rosters remain
SDE checks. This evidence leaves the discrimination gate blocked.
[EVE Ref killmail archive](https://docs.everef.net/datasets/killmails.html) · [Abyss Tracker API](https://api.eveworkbench.com/swagger/v1/swagger.json) · [Abyssal.Space](https://abyssal.space/)

Rebuild the audit with `tools/audit-abyss-holdout.py`, the captured public
responses, the pinned SDE and the original benchmark pages supplied through
`--prior-pages`. Run `dotnet test --filter FullyQualifiedName~AbyssHoldoutTests --logger "console;verbosity=detailed"`
to report the sample. Set `ABYSS_REQUIRE_HOLDOUT=1` to enforce the release gate.
