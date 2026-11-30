# Abyss encounter data

The tool reads combat dogma, weathers and hull eligibility from the installed
Tranquility JSONL export. The room pack is tied to build 3754864. A different
build returns an unknown assessment until the encounter pack is reviewed against
that export.

Download the [numbered CCP export](https://developers.eveonline.com/static-data/tranquility/eve-online-static-data-3754864-jsonl.zip)
and save the [pinned MediaWiki API response](https://wiki.eveuniversity.org/api.php?action=parse&oldid=232812&prop=wikitext&format=json&formatversion=2)
as `rooms-wiki.json`. The importer verifies both source hashes.

```sh
python3 tools/import-abyss.py sde.zip rooms-wiki.json src/EveBoardComputer/Services/Abyss/rooms.json --audit abyss-sde-audit.json
```

The optional audit holds local CCP dogma for the NPCs, missile charges, weather
beacons, filaments and eligibility lists. For an update, review the diff in NPC
types and effects, beacon operations and target attributes, rosters and counts,
and starting HP before updating the source locks. Ambiguous tables are recorded
in `pending`. Selected variants from variable compositions are conditional
examples, with their parent table still pending.

The published tables leave weather, entry class and spawn probabilities
unverified. The simulator holds the weather roll across three rooms using
documented encounters as repeat stress cases plus a sequence of three distinct limiting families. It uses a direct route, finite
supplies and two fixed movement cases. EFT represents a fresh ship with full
magazines and unused crystals plus the spare amounts listed in cargo.
