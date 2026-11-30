#!/usr/bin/env python3
"""Stage Abyss room tables using the locked UniWiki revision and Tranquility SDE.

Pass the decoded MediaWiki API JSON response and the numbered SDE ZIP. The room
pack contains community-derived compositions. --audit writes local CCP facts
for review, including raw dogma, effects, weather beacons and hull type lists.
"""
import argparse
import hashlib
import json
from collections import defaultdict
from pathlib import Path
import re
from zipfile import ZipFile

BUILD = 3754864
SDE_SHA = "8f0a1e2f486aa064718bc3a912af91dbd0f4734c322f3c246a8193dd2fd2d7ef"
REVISION = 232812
WIKI_SHA = "7c41a159b5fae4f671b28011140deaf801fc08047038f66fe286968f6d0b843d"
SOURCE = "https://wiki.eveuniversity.org/index.php?title=Possible_rooms_in_Abyssal_Deadspace&oldid=232812"
FAMILIES = {"EDENCOM": "edencom", "Rogue Drones": "drones", "Angel Cartel": "angels",
            "Sleepers": "sleepers", "Triglavians": "triglavians", "Sansha Nation": "sansha"}
# IDs label deliberately selected variants. A table with unresolved count,
# identity or starting-HP evidence stays pending rather than adding maxima.
CHOICES = {
    (0, "drones", 1): [[(n, f"{name}needle Tessella")] for name in ("Spark", "Ember", "Strike", "Blast")
                       for n in (2, 3)],
    (0, "drones", 2): [[(1, f"{name}needle Tessella"), (1, f"{name}lance Tessella")]
                       for name in ("Spark", "Ember", "Strike", "Blast")],
    (0, "sleepers", 1): [[(1, "Lucid Escort")], [(1, "Lucid Aegis")]],
    (1, "edencom", 1): [[(2, "Skybreaker Disparu Troop")],
                         [(3, "Attacker Pacifier Disparu Troop")],
                         [(2, "Attacker Pacifier Disparu Troop"), (1, "Marker Pacifier Disparu Troop")]],
    (1, "drones", 1): [[(1, "Embergrip Tessera")], [(1, "Blastgrip Tessera")]],
    (1, "drones", 2): [[(3, "Blastneedle Tessella")], [(6, "Emberneedle Tessella")],
                       [(3, "Sparkneedle Tessella"), (3, "Sparklance Tessella")]],
    (1, "drones", 3): [[(1, "Photic Abyssal Overmind"), (1, "Blastneedle Tessella")],
                       [(1, "Photic Abyssal Overmind"), (2, "Blastneedle Tessella")]],
    (1, "angels", 1): [[(3, "Lucifer Dramiel")], [(3, "Lucifer Echo")]],
    (1, "angels", 2): [[(1, "Lucifer Cynabal"), (1, "Lucifer Echo")]],
    (1, "angels", 3): [[(1, "Lucifer Ixion"), (1, "Lucifer Dramiel")]],
    (1, "sleepers", 1): [[(3, "Lucid Firewatcher")], [(3, "Ephialtes Lancer")]],
    (1, "sleepers", 2): [[(1, "Lucid Sentinel")], [(1, "Lucid Upholder"), (1, "Lucid Warden")]],
    (1, "triglavians", 2): [[(3, "Striking Damavik")], [(1, "Striking Damavik"), (2, "Anchoring Damavik")]],
    (1, "sansha", 1): [[(3, "Devoted Hunter")]],
    (2, "edencom", 1): [[(1, "Attacker Marshal Disparu Troop"), (1, "Stormbringer Disparu Troop")]],
    (2, "angels", 1): [[(2, "Lucifer Cynabal")]],
    (2, "drones", 3): [[(1, "Twilit Abyssal Overmind"), (n, "Gazedimmer Tessella")] for n in (2, 3)],
    (3, "edencom", 1): [[(2, "Attacker Marshal Disparu Troop"), (2, "Thunderchild Disparu Troop")]],
    (3, "drones", 2): [[(1, "Bathyic Abyssal Overmind"), (2, "Blastneedle Tessella"),
                         (1, "Gazedimmer Tessella"), (n, "Fogcaster Tessella")] for n in (1, 2)],
    (3, "angels", 1): [[(2, "Lucifer Cynabal"), (2, "Elite Lucifer Cynabal"), (1, "Lucifer Swordspine")]],
    (3, "sleepers", 1): [[(2, "Lucid Deepwatcher")], [(2, "Lucid Deepwatcher"), (1, "Ephialtes Lancer")]],
    (3, "sansha", 1): [[(3, "Devoted Knight"), (1, "Devoted Hunter")]],
}
ALIASES = {"Scylla Tyrannos": "Drifter Entanglement Cruiser",
           "Karybdis Tyrannos (Rearguard)": "Drifter Rearguard Battleship",
           "Karybdis Tyrannos (Frontline)": "Drifter Frontline Battleship",
           "Karybdis Tyrannos (Vanguard)": "Drifter Vanguard Battleship",
           "Karybdis Tyrannos (Assault)": "Drifter Assault Battleship",
           "Karybdis Tyrannos (Command)": "Drifter Command Battleship"}
AMBIGUOUS = {(3, "sleepers", 4)}

START = {(1, "edencom", 2, "Attacker Marshal Disparu Troop"): [0, 0.28, 1]}
UNCERTAIN_HP = re.compile(r"damaged|spawns? with (?:no|half)|on hull", re.I)


def rows(z, table):
    with z.open(table + ".jsonl") as stream:
        yield from map(json.loads, stream)


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def data(z):
    require(next(rows(z, "_sde"))["buildNumber"] == BUILD, "SDE build mismatch")
    types = {r["_key"]: r for r in rows(z, "types")}
    groups = {r["_key"]: r["categoryID"] for r in rows(z, "groups")}
    npcs = {k: r for k, r in types.items() if r["groupID"] in (1982, 1997)
            and groups[r["groupID"]] == 11}
    filaments = {k for k, r in types.items() if r["groupID"] == 1979 and r.get("published")}
    beacons = set(range(47378, 47393))
    selected = set(npcs) | filaments | beacons
    dogma = {r["_key"]: r for r in rows(z, "typeDogma") if r["_key"] in selected}
    require(selected == set(dogma), "Missing type dogma")
    attrs = {k: {v["attributeID"]: v["value"] for v in r["dogmaAttributes"]} for k, r in dogma.items()}
    environments = {47862, 47863, 47864, 47865, 47866}
    require(len(filaments) == 35 and {(attrs[k][2760], attrs[k][2761]) for k in filaments}
            == {(w, t) for w in environments for t in range(7)}, "Filament grid changed")
    buffs = {r["_key"]: r for r in rows(z, "dbuffCollections")}
    for k in beacons:
        for a in (2468, 2470):
            require(buffs[attrs[k][a]]["operationName"] == "PostPercent", "Weather operation changed")
    missiles = {int(a[507]) for a in attrs.values() if 507 in a and a[507] > 0}
    dogma.update({r["_key"]: r for r in rows(z, "typeDogma") if r["_key"] in missiles})
    effects = {e["effectID"] for r in dogma.values() for e in r.get("dogmaEffects", [])}
    audit = dict(build=BUILD, dogma=dogma, effects={r["_key"]: r for r in rows(z, "dogmaEffects")
                                                  if r["_key"] in effects},
                 buffs={k: buffs[k] for k in sorted({attrs[b][a] for b in beacons for a in (2468, 2470)})},
                 type_lists=[r for r in rows(z, "typeLists") if r["_key"] in (57, 92, 233)])
    names = defaultdict(list)
    for k, r in npcs.items():
        names[r["name"]["en"]].append(k)
    for alias, name in ALIASES.items():
        names[alias] = names[name]
    return names, audit


def room_pack(wiki, names, tiers):
    rooms, pending = [], []
    for tier, section in re.findall(r"== Tier ([0-6]) Abyssal Deadspace ==\n(.*?)(?=\n== |\Z)", wiki, re.S):
        tier = int(tier)
        if tier not in tiers:
            continue
        for label, tab in re.findall(r'<tab name="([^"]+)">(.*?)</tab>', section, re.S):
            family = FAMILIES[label]
            tables = tab.split("{{NPCTableHead}}")
            if len(tables) == 1:
                pending.append(dict(tier=tier, family=family, table=0, reason="empty_family"))
            for index, entry in enumerate(tables[1:], 1):
                key = (tier, family, index)
                # Text before the next header belongs to the next table.
                table = entry.split("|}", 1)[0]
                start_evidence = tables[index - 1].split("|}")[-1] + table
                rows_found = re.findall(r"{{NPCTableRow\|[^|]+\|([^|]+)\|([^|}\n]+)", table)
                reason = None
                if key in AMBIGUOUS:
                    variants, reason = [], "ambiguous_ewar_variant"
                elif key in CHOICES:
                    variants = CHOICES[key]
                    reason = "partial_table"
                elif not rows_found or any(not count.isdecimal() or len(names[name.strip()]) != 1
                                           for count, name in rows_found):
                    variants, reason = [], "unresolved_roster"
                else:
                    variants = [[(int(count), name.strip()) for count, name in rows_found]]
                for variant, members in enumerate(variants, 1):
                    if UNCERTAIN_HP.search(start_evidence) and not any((*key, name) in START for _, name in members):
                        reason = "starting_hp_unverified"
                        continue
                    require(all(len(names[name]) == 1 and count > 0 for count, name in members), f"Invalid {key}")
                    room = dict(id=f"t{tier}-{family}-{index}-{variant}", tier=tier, family=family, table=index,
                                members=[dict(type_id=names[name][0], count=count,
                                              **({"start": START[(*key, name)]} if (*key, name) in START else {}),
                                              **({"non_blocking": True} if name == "Vila Swarmer" else {}))
                                         for count, name in members])
                    rooms.append(room)
                if reason:
                    pending.append(dict(tier=tier, family=family, table=index, reason=reason))
    return dict(schema=1, sde_build=BUILD, revision=REVISION, source=SOURCE,
                wikitext_sha256=WIKI_SHA, attribution="EVE University Wiki contributors",
                license="CC BY-SA 4.0", license_url="https://creativecommons.org/licenses/by-sa/4.0/",
                changes="Selected encounter variants, normalized counts, resolved CCP type IDs and recorded gaps.",
                class_scope="unverified", weather_scope="unverified", hazard_scope="unverified",
                sequence_scope="unverified", rooms=rooms, pending=pending)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("sde", type=Path)
    parser.add_argument("wiki", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--audit", type=Path)
    parser.add_argument("--tiers", type=int, choices=range(7), nargs="+", default=list(range(7)))
    args = parser.parse_args()
    with args.sde.open("rb") as stream:
        digest = hashlib.sha256()
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(block)
        require(digest.hexdigest() == SDE_SHA, "SDE SHA-256 mismatch")
        stream.seek(0)
        with ZipFile(stream) as z:
            names, audit = data(z)
    wiki = json.loads(args.wiki.read_text(encoding="utf-8"))["parse"]
    value = wiki["wikitext"]
    require(wiki["revid"] == REVISION and hashlib.sha256(value.encode()).hexdigest() == WIKI_SHA,
            "Wiki revision or wikitext hash mismatch")
    args.output.write_text(json.dumps(room_pack(value, names, args.tiers), indent=2) + "\n", encoding="utf-8")
    if args.audit:
        args.audit.write_text(json.dumps(audit, sort_keys=True, separators=(",", ":")) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
