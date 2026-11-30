#!/usr/bin/env python3
"""Normalize public Abyssal outcome candidates without exporting pilot identities."""

import argparse
from collections import Counter
from hashlib import sha256
import json
from pathlib import Path
import tarfile
import zipfile


CLASSES = {92: "frigate", 233: "destroyer", 57: "cruiser"}


def rows(zip_file, name):
    return (json.loads(line) for line in zip_file.open(name + ".jsonl"))


def trace(hull, types, lists):
    group = types.get(hull, {}).get("groupID")
    for key, label in CLASSES.items():
        rules = lists[key]
        if (hull in rules.get("includedTypeIDs", []) or group in rules.get("includedGroupIDs", [])) and (
            hull not in rules.get("excludedTypeIDs", []) and group not in rules.get("excludedGroupIDs", [])
        ):
            return label
    return None


def archive_candidates(file, types, lists, tiers, prior_pilots, seen):
    with tarfile.open(file, "r|bz2") as archive:
        for entry in archive:
            if not entry.isfile():
                continue
            mail = json.load(archive.extractfile(entry))
            system = mail["solar_system_id"]
            if not 32000001 <= system <= 32000200 or mail["killmail_id"] in seen:
                continue
            victim = mail["victim"]
            hull = victim["ship_type_id"]
            attacker_types = sorted({
                a["ship_type_id"] for a in mail["attackers"]
                if types.get(a.get("ship_type_id"), {}).get("groupID") in (1982, 1997)
            })
            label = trace(hull, types, lists)
            pilot = victim.get("character_id")
            if not label or not attacker_types or not pilot or pilot in prior_pilots or any(
                "character_id" in a for a in mail["attackers"]
            ):
                continue
            seen.add(mail["killmail_id"])
            known = [tiers[npc] for npc in attacker_types if npc in tiers]
            options = sorted(set.intersection(*known)) if len(known) == len(attacker_types) else []
            items = []
            for item in victim.get("items", []):
                flag = item["flag"]
                if 11 <= flag <= 34 or 92 <= flag <= 99 or flag in (5, 87, 125):
                    items.append([flag, item["item_type_id"], item.get("quantity_destroyed", 0) + item.get("quantity_dropped", 0)])
            yield pilot, dict(id=mail["killmail_id"], hull=hull, trace=label, date=mail["killmail_time"][:10],
                              solo_established=label == "cruiser", system=system, npc_attackers=attacker_types,
                              listed_tier_candidates=options, loss_items=sorted(items))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("snapshots", type=Path)
    parser.add_argument("sde", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--prior-pages", required=True, type=Path)
    args = parser.parse_args()

    fixture = Path("tests/EveBoardComputer.Tests/Services/Fixtures/abyss-calibration.json")
    prior_fits = {c["fit_id"] for c in json.loads(fixture.read_text())["cohorts"]}
    prior_pilots = {r["CharacterId"] for p in args.prior_pages.glob("*-[12].json")
                    for r in json.loads(p.read_text()).get("Runs", []) if r.get("FitId") in prior_fits}
    if not prior_pilots:
        parser.error("Prior public run pages are needed to exclude previous benchmark pilots")

    with zipfile.ZipFile(args.sde) as sde:
        types = {r["_key"]: r for r in rows(sde, "types")}
        lists = {r["_key"]: r for r in rows(sde, "typeLists") if r["_key"] in CLASSES}
        filament_ids = {r["_key"] for r in rows(sde, "typeDogma") if
                        types.get(r["_key"], {}).get("groupID") == 1979}
    tiers = {}
    roompack = json.loads(Path("src/EveBoardComputer/Services/Abyss/rooms.json").read_text())
    for room in roompack["rooms"]:
        for member in room["members"]:
            tiers.setdefault(member["type_id"], set()).add(room["tier"])

    sources = []
    loss_counts = Counter()
    loss_solo = Counter()
    loss_examples = []
    seen_mails, seen_loss_pilots = set(), set()
    for file in sorted(args.snapshots.glob("killmails-*.tar.bz2")):
        url = f"https://data.everef.net/killmails/{file.name[10:14]}/{file.name}"
        sources.append([url, sha256(file.read_bytes()).hexdigest()])
        for pilot, row in archive_candidates(file, types, lists, tiers, prior_pilots, seen_mails):
            label = row["trace"]
            loss_counts[label] += 1
            loss_solo[label] += row["solo_established"]
            if (pilot, label) not in seen_loss_pilots and sum(r["trace"] == label for r in loss_examples) < 5:
                seen_loss_pilots.add((pilot, label))
                row["filament_cargo"] = [item[1] for item in row["loss_items"] if item[0] == 5 and item[1] in filament_ids]
                loss_examples.append(row)

    clear_counts = Counter()
    clear_solo = Counter()
    clear_examples = []
    seen_runs, seen_clear_pilots = set(), set()
    for file in sorted(args.snapshots.glob("workbench-*.json")):
        if file.name.startswith("workbench-detail-"):
            continue
        _, weather, tier = file.stem.split("-")
        url = f"https://api.eveworkbench.com/v1/abyss-tracker/runs/{weather}/{tier}?page=1"
        sources.append([url, sha256(file.read_bytes()).hexdigest()])
        for run in json.loads(file.read_text())["Runs"]:
            label, pilot = run.get("HullType", "").lower(), run.get("CharacterId")
            if label not in CLASSES.values() or not pilot or pilot in prior_pilots or run.get("FitId") in prior_fits or (
                not run.get("FitId") or run.get("Survived") is not True or run.get("NumberOfShips") != 1
                or not 0 < run.get("TimeSpendSeconds", 0) <= 1200 or run["Id"] in seen_runs
            ):
                continue
            seen_runs.add(run["Id"])
            clear_counts[label] += 1
            clear_solo[label] += label == "cruiser"
            if (pilot, label) not in seen_clear_pilots and sum(r["trace"] == label for r in clear_examples) < 5:
                seen_clear_pilots.add((pilot, label))
                clear_examples.append(dict(id=run["Id"], fit_id=run["FitId"], trace=label, weather=weather,
                                           tier=tier, elapsed=run["TimeSpendSeconds"], solo_established=label == "cruiser"))

    for example in clear_examples:
        fit = example["fit_id"]
        file = args.snapshots / f"audit-fit-{fit}.json"
        if file.exists():
            eft = json.loads(file.read_text()).get("Eft")
            if eft:
                header, *loadout = eft.strip().splitlines()
                hull = header.partition(",")[0].lstrip("[")
                example["eft"] = [f"[{hull}, Outcome audit]", *loadout]
                sources.append([f"https://api.eveworkbench.com/v1/fits/{fit}/eft", sha256(file.read_bytes()).hexdigest()])

    telemetry = []
    for file in sorted(args.snapshots.glob("as-detail-*.json")):
        run = json.loads(file.read_text())
        fittings = [log["Fitting"] for log in (run.get("combat_log") or {}).get("logs", [])
                    if isinstance(log.get("Fitting"), dict)]
        has_fit = any(run.get(field) for field in ("fit", "eft", "fitID", "fitting")) or any(
            f.get("eft") or f.get("modules") for f in fittings)
        rooms = run.get("rooms") or []
        telemetry.append(dict(id=run["ID"], tier=run["tier"], weather=run["weather"], success=run["success"],
                              room_durations=[room["Duration"] for room in rooms],
                              logged_ships=len((run.get("combat_log") or {}).get("logs", [])),
                              fit_present=has_fit, fitting_hash_present=any(f.get("ffh") for f in fittings),
                              timed_events=len(run.get("events") or [])))
        sources.append([f"https://abyssal.space/api/run/{run['ID']}", sha256(file.read_bytes()).hexdigest()])

    local = args.snapshots / "local-killfeed.json"
    local_counts = Counter(r["Trace"] for r in json.loads(local.read_text(encoding="utf-8-sig"))) if local.exists() else {}
    args.output.write_text(json.dumps(dict(sources=sources, local_killfeed_counts=dict(sorted(local_counts.items())),
        counts={label: dict(clear_candidates=clear_counts[label], clear_solo_established=clear_solo[label],
                            loss_candidates=loss_counts[label], loss_solo_established=loss_solo[label])
                for label in CLASSES.values()},
        clear_examples=clear_examples, loss_examples=loss_examples, telemetry=telemetry,
        scored_cases=[]), indent=2) + "\n")


if __name__ == "__main__":
    main()
