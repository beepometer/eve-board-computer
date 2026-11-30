#!/usr/bin/env python3
"""Aggregate public Workbench runs and normalize EFT loadouts for offline calibration."""
from collections import Counter
import argparse
import hashlib
import json
from datetime import datetime, timezone
from pathlib import Path
import statistics
import time
import urllib.request

API = "https://api.eveworkbench.com/v1"
TIERS = "Tranquil Calm Agitated Fierce Raging Chaotic Cataclysmic".split()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="Existing fixture with cohort selection to refresh")
    parser.add_argument("--snapshots", type=Path, help="Read previously downloaded API pages and EFTs")
    parser.add_argument("--captured", help="Capture date in UTC for existing snapshots")
    args = parser.parse_args()
    if args.snapshots and not args.captured:
        parser.error("--captured is required with --snapshots")
    fixture = json.loads(args.output.read_text())
    pages = {}
    fits = {}

    def read(route, file):
        if args.snapshots:
            return (args.snapshots / file).read_bytes()
        req = urllib.request.Request(API + route, headers={"User-Agent": "EVE Board Computer calibration"})
        with urllib.request.urlopen(req, timeout=20) as response:
            raw = response.read()
        time.sleep(.5)
        return raw

    for cohort in fixture["cohorts"]:
        weather, tier, fit = cohort["weather"].title(), TIERS[cohort["tier"]], cohort["fit_id"]
        route = f"/abyss-tracker/runs/{weather}/{tier}"
        if route not in pages:
            runs, digests = {}, []
            for page in (1, 2):
                raw = read(f"{route}?page={page}", f"{weather}-{tier}-{page}.json")
                data = json.loads(raw)
                for row in data["Runs"]:
                    if row["NumberOfShips"] == 1 and isinstance(row["Survived"], bool):
                        runs[row["Id"]] = row
                digests.append(hashlib.sha256(raw).hexdigest())
                if data["NumberOfPages"] <= page:
                    break
            pages[route] = runs.values(), digests
        if fit not in fits:
            raw = read(f"/fits/{fit}/eft", f"fit-{fit}.txt").decode()
            if raw.lstrip().startswith("{"):
                raw = json.loads(raw)["Eft"]
            header, *loadout = raw.strip().splitlines()
            hull = header.partition(",")[0].lstrip("[")
            fits[fit] = hull, [f"[{hull}, Calibration]", *loadout]
        hull, eft = fits[fit]
        runs, digests = pages[route]
        rows = [r for r in runs if r["FitId"] == fit]
        completed = [r for r in rows if r["Survived"]]
        timing = [r["TimeSpendSeconds"] for r in completed if 0 < r["TimeSpendSeconds"] <= 1200]
        dates = sorted(r["DateAdded"][:10] for r in rows)
        cohort.update(hull=hull, eft=eft, starts=len(rows), survived=len(completed), timed=len(timing),
                      median_seconds=statistics.median(timing) if timing else None,
                      first_date=dates[0] if dates else None, last_date=dates[-1] if dates else None,
                      loot_reports=dict(sorted(Counter(r["LootType"] for r in rows).items())), pages_sha256=digests)
    fixture["captured_utc"] = args.captured or datetime.now(timezone.utc).date().isoformat()
    args.output.write_text(json.dumps(fixture, indent=2, ensure_ascii=False) + "\n")


if __name__ == "__main__":
    main()
