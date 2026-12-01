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
MANIFEST = Path(__file__).with_name("abyss-room-sources.json")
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
    (1, "drones", 1): [[(1, f"{name}grip Tessera")] for name in ("Ember", "Blast", "Spark")],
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
    (1, "triglavians", 4): [[(1, "Shining Drekavac")]],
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
    (4, "sleepers", 1): [[(2, "Lucid Deepwatcher"), (n, "Ephialtes Dissipator"),
                          (1, "Lucid Firewatcher"), (3, "Lucid Aegis")] for n in (1, 2, 3)],
    (5, "sleepers", 3): [[(3, "Lucid Deepwatcher")], [(3, "Lucid Deepwatcher"), (1, "Lucid Escort")]],
}
ALIASES = {"Karybdis Tyrannos (Foothold)": "Drifter Foothold Battleship",
           "Karybdis Tyrannos (Rearguard)": "Drifter Rearguard Battleship",
           "Karybdis Tyrannos (Frontline)": "Drifter Frontline Battleship",
           "Karybdis Tyrannos (Vanguard)": "Drifter Vanguard Battleship",
           "Karybdis Tyrannos (Assault)": "Drifter Assault Battleship",
           "Karybdis Tyrannos (Command)": "Drifter Command Battleship"}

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


def read_source(path, source):
    parsed = json.loads(path.read_text(encoding="utf-8"))["parse"]
    text = parsed["wikitext"]
    require(parsed["revid"] == source["revision"] and parsed["title"] == source["title"]
            and hashlib.sha256(text.encode()).hexdigest() == source["wikitext_sha256"],
            f"Source lock mismatch: {path}")
    return text


TIER_SECTION = re.compile(r"(?m)^==[ ]*Tier ([0-6]) Abyssal Deadspace[ ]*==[ ]*\n(.*?)(?=^==[^=]|\Z)", re.S)
TABLE_HEADER = re.compile(r"{{NPCTableHead(?:\|[^}]*)?}}")
TABLE_ROW = re.compile(r"{{NPCTableRow\|([^|{}]+)\|([^|{}]+)\|([^|{}\n]+)([^}\n]*)")


def npc_name(name, annotations):
    name = name.strip()
    if name == "Scylla Tyrannos":
        role = re.search(r"\|(?:ewar|point)=([^|]+)", annotations)
        return {"web": "Drifter Entanglement Cruiser", "scram": "Drifter Nullwarp Cruiser",
                "neut": "Drifter Nullcharge Cruiser"}.get(role[1].lower() if role else "", name)
    return re.sub(r"^Karybdis Tyrannos\s*\(", "Karybdis Tyrannos (", name)


def archive_rosters(wiki, tier, entry):
    sections = dict((int(n), body) for n, body in TIER_SECTION.findall(wiki))
    table = TABLE_HEADER.split(sections[tier])[entry["table"]].split("|}", 1)[0]
    rows_found = TABLE_ROW.findall(table)
    require(rows_found, f"Missing archived table {entry} in tier {tier}")
    members, hazards = [], []
    optional = None
    for kind, count, name, annotations in rows_found:
        if kind == "Structure":
            hazards.append(name.strip())
            continue
        npc = npc_name(name, annotations)
        if count.isdecimal():
            members.append((int(count), npc))
        else:
            interval = re.fullmatch(r"(\d+)-(\d+)", count)
            require(entry.get("expand_single_count_range") and interval and optional is None,
                    f"Unresolved archived count {count} in {entry}")
            require("limit_optional_count_to" not in entry or entry["limit_optional_count_to"] <= int(interval[2]),
                    f"Archived count cap exceeds source: {entry}")
            optional = (npc, int(interval[1]), entry.get("limit_optional_count_to", int(interval[2])))
    if optional is not None:
        npc, low, high = optional
        return [members + ([(n, npc)] if n else []) for n in range(low, high + 1)], hazards
    return [members], hazards

def room_pack(wiki, names, tiers, manifest, archives):
    rooms, pending, completed = [], [], []
    sources = {s["revision"]: s for s in manifest["sources"]}
    entries = {(r["tier"], r["family"], r["table"]): r for r in manifest["entries"]}
    profiles = {npc: p for p in manifest["starting_hp"] for npc in p["npcs"]}
    base = sources[REVISION]

    def add_gap(key, reason, variants=0):
        tier, family, index = key
        evidence = entries[key]
        pending.append(dict(tier=tier, family=family, table=index, name=evidence["name"], reason=reason,
                            **({"note": evidence["note"]} if "note" in evidence else {}),
                            **({"conditional_variants": variants} if variants else {})))

    for tier, section in TIER_SECTION.findall(wiki):
        tier = int(tier)
        if tier not in tiers:
            continue
        for label, tab in re.findall(r'<tab name="([^"]+)">(.*?)</tab>', section, re.S):
            family = FAMILIES[label]
            tables = tab.split("{{NPCTableHead}}")
            if len(tables) == 1:
                add_gap((tier, family, 0), "empty_family")
            for index, entry in enumerate(tables[1:], 1):
                key = (tier, family, index)
                review = entries.get(key, {})
                table = entry.split("|}", 1)[0]
                start_evidence = tables[index - 1].split("|}")[-1] + table
                rows_found = [(count, npc_name(name, annotations))
                              for _, count, name, annotations in TABLE_ROW.findall(table)]
                reason = None
                if key in CHOICES:
                    variants = CHOICES[key]
                    reason = "partial_table"
                elif not rows_found or any(not count.isdecimal() or len(names[name]) != 1
                                           for count, name in rows_found):
                    variants, reason = [], "unresolved_roster"
                else:
                    variants = [[(int(count), name) for count, name in rows_found]]
                room_count = 0
                emitted = set()

                def add_room(members, revision, source_table, hazards=(), seed_profiles=False):
                    nonlocal room_count
                    require(all(len(names[name]) == 1 and count > 0 for count, name in members), f"Invalid {key}: {members}")
                    rows = []
                    for count, name in members:
                        item = dict(type_id=names[name][0], count=count)
                        if name == "Vila Swarmer":
                            item["non_blocking"] = True
                        if (*key, name) in START:
                            item["start"] = START[(*key, name)]
                        elif seed_profiles and name in profiles:
                            profile = profiles[name]
                            item["start"] = profile["start"]
                            if "firestorm_start" in profile:
                                item["firestorm_start"] = profile["firestorm_start"]
                            item["start_profile"] = profile["id"]
                        rows.append(item)
                    signature = tuple(sorted((row["type_id"], row["count"]) for row in rows))
                    if signature in emitted:
                        return
                    emitted.add(signature)
                    room_count += 1
                    room = dict(id=f"t{tier}-{family}-{index}-{room_count}", tier=tier, family=family, table=index,
                                members=rows, source_revision=revision)
                    if source_table is not None:
                        room["source_table"] = source_table
                    if hazards:
                        room["documented_hazards"] = hazards
                    rooms.append(room)

                seed_profiles = key in {(1, "triglavians", 4), (3, "sleepers", 4),
                                         (4, "sleepers", 1), (5, "sleepers", 3)} or any(
                    name.startswith("Drifter ") and name.endswith("Cruiser") for _, name in rows_found)
                for members in variants:
                    if UNCERTAIN_HP.search(start_evidence) and not any(
                            (*key, name) in START or seed_profiles and name in profiles for _, name in members):
                        reason = "starting_hp_unverified"
                        continue
                    # The archived Strikegrip exact table is added by the same provenance path as other archives.
                    add_room(members, REVISION, None, seed_profiles=seed_profiles)
                for archive in review.get("archive", []):
                    if archive.get("exclude_reason"):
                        continue
                    archived, hazards = archive_rosters(archives[archive["revision"]], tier, archive)
                    for members in archived:
                        add_room(members, archive["revision"], archive["table"], hazards, seed_profiles=True)
                if "complete_table" in review:
                    require(room_count > 0, f"Completed table contains no roster: {key}")
                    completed.append(dict(tier=tier, family=family, table=index, name=review["name"],
                                          source_revisions=sorted(set(review["table_sources"]) | {
                                              r["source_revision"] for r in rooms[-room_count:]}),
                                          basis=review["complete_table"]))
                elif reason:
                    add_gap(key, reason, room_count)
    return dict(schema=1, sde_build=BUILD, revision=REVISION, source=base["url"],
                wikitext_sha256=base["wikitext_sha256"], attribution=base["attribution"],
                license=base["license"], license_url=base["license_url"],
                changes="Selected encounter variants, normalized counts, recovered older tables, resolved CCP type IDs and recorded gaps.",
                class_scope="unverified", weather_scope="unverified", hazard_scope="unverified",
                sequence_scope="unverified", sources=manifest["sources"],
                local_observations=[row for row in manifest["local_observations"] if row["tier"] in tiers],
                starting_hp_sources=manifest["starting_hp"],
                completed_tables=completed, rooms=rooms, pending=pending)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("sde", type=Path)
    parser.add_argument("wiki", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--source-dir", required=True, type=Path, help="Directory of pinned supplemental API JSON files, named REVISION.json")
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
    manifest = json.loads(MANIFEST.read_text(encoding="utf-8"))
    sources = {s["revision"]: s for s in manifest["sources"]}
    wiki = read_source(args.wiki, sources[REVISION])
    archives = {rev: read_source(args.source_dir / f"{rev}.json", source)
                for rev, source in sources.items() if rev != REVISION}
    args.output.write_text(json.dumps(room_pack(wiki, names, args.tiers, manifest, archives), indent=2) + "\n", encoding="utf-8")
    if args.audit:
        args.audit.write_text(json.dumps(audit, sort_keys=True, separators=(",", ":")) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
