# Abyss encounter data

The tool reads combat dogma, weathers and hull eligibility from the installed
Tranquility JSONL export. The room pack is tied to build 3754864. A different
build returns an unknown assessment until the encounter pack is reviewed against
that export.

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
the manifest. Starting percentages are approximate guide values. The
Firestorm-specific percentages apply only to members with a documented
Firestorm value. Recorded structures in archived tables are evidence for the
hazard gap.

## Coverage audit, 2026-12-01

| Tier | Previous variants | Current variants | Previous pending | Current pending |
| --- | ---: | ---: | ---: | ---: |
| T0 | 25 | 26 | 3 | 2 |
| T1 | 25 | 47 | 15 | 13 |
| T2 | 17 | 19 | 6 | 5 |
| T3 | 10 | 15 | 12 | 10 |
| T4 | 2 | 10 | 11 | 10 |
| T5 | 9 | 11 | 5 | 4 |
| T6 | 2 | 2 | 4 | 4 |
| Total | 90 | 130 | 56 | 48 |

Eight source tables are now represented in full within their documented scope.
These are T0 Lucid Escort/Aegis, T1 Grip Tessera and solo Drekavacs, T2 Twilit
Overmind, T3 Bathyic Overmind and Scylla/Ephialtes, T4 Deepwatcher escorts and
T5 Deepwatchers. The 40 additions include 32 variants from archived tables. The licensed roster sources leave observed weather and
entry class unspecified. The model runs its existing conditional scenarios for
all five weathers, leaves coverage scopes unverified, and retains the existing
verdict policy.

### Tables still pending

- **T0** — Needle Tessella swarm, mixed Needle and Lance Tessellas.
- **T1** — Pacifier/Skybreaker group, Needle/Lance swarm, Photic Overmind, Lucifer frigate trio, Cynabal escort, Ixion escort, Lucid/Ephialtes mixed swarm, Lucid cruiser escort, Karybdis Foothold escort and starting HP, Damavik trio, Vila fleet, Leshak with optional drone escort, Devoted frigate trio.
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
