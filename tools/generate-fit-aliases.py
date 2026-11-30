#!/usr/bin/env python3
"""Generate EFT aliases from published English type names joined on CCP typeID.
Run with --cache /path/to/cache. Python 3.9+ and bsdtar are required.
"""
# Sources: Fuzzwork's historical invTypes conversions (fuzzwork.co.uk/dump/old/) CCP SDE releases archived by EVE Ref (data.everef.net/ccp/sde/) and Pyfa historical SQLite exports (sourceforge.net/projects/pyfa/files/db/); cross-ID conversions use CCP patch notes.
# T3 sources: CCP's July 2017 transition sheets preserved by Pyfa, joined to the June 13 and July 12 Fuzzwork SDEs by name and to today's SDE by type ID.

import argparse
import bz2
from collections import Counter, defaultdict
from concurrent.futures import ThreadPoolExecutor
import csv
import hashlib
import io
import json
from pathlib import Path
import re
import sqlite3
import subprocess
import tarfile
import tempfile
import time
from urllib.error import HTTPError
from urllib.request import Request, urlopen
import unicodedata
import zipfile

ROOT = Path(__file__).resolve().parent
FUZZWORK = "https://www.fuzzwork.co.uk/dump/old/"
EVEREF = "https://data.everef.net/ccp/sde/"
OUTPUT = ROOT.parent / "src/EveBoardComputer/Sde/fit-aliases.json"
T3_OUTPUT = OUTPUT.with_name("fit-subsystems-2017.json")
MANIFEST = ROOT / "fit-alias-sources.json"
FIT_CATEGORIES = {6, 7, 8, 18, 20, 32, 65, 66, 87}
CONVERSION_NOTES = (
    "https://www.eveonline.com/news/view/patch-notes-for-december-release",
    "https://www.eveonline.com/news/view/patch-notes-for-march-2016-release",
)
CONVERSION = re.compile(r" (?:is being|has been) converted (?:in)?to ", re.IGNORECASE)
T3_MIRROR = "https://raw.githubusercontent.com/pyfa-org/Pyfa/307ccd10e8b6dc607adf303245db70dc1389f6f7/scripts/"
T3_LOOSE = ("t3conversionSheetLoose.csv", "c91f0622882603df9ba9135007eddaca85488e5efe81b6d5252f1075ea8b99f1")
T3_LAYOUTS = ("t3conversionSheet.csv", "3201644359fc2131abe00abf5c467fde167acb7d74741c636b339b965eee64e0")
T3_HULLS = ("Legion", "Loki", "Proteus", "Tengu")
T3_OLD_SLOTS = ("Electronics", "Defensive", "Engineering", "Offensive", "Propulsion")
T3_NEW_GROUPS = (958, 954, 956, 957)


def fetch(url, byte_range=None):
    headers = {"User-Agent": "EVE Board Computer/fit-alias-generator (+https://github.com/beepometer/eve-board-computer)"}
    if byte_range:
        headers["Range"] = f"bytes={byte_range[0]}-{byte_range[1] - 1}"
    for attempt in range(4):
        try:
            with urlopen(Request(url, headers=headers), timeout=45) as response:
                if byte_range and (response.status != 206 or not response.headers["Content-Range"].startswith(
                        f"bytes {byte_range[0]}-{byte_range[1] - 1}/")):
                    raise ValueError(f"Unexpected byte range for {url}")
                return response.read()
        except OSError as error:
            if attempt == 3 or (isinstance(error, HTTPError) and error.code == 404):
                raise
            time.sleep(2 ** attempt)


class RemoteZip(io.RawIOBase):
    """Fetch only the central directory and tables requested by zipfile."""

    def __init__(self, url, size):
        self.url, self.size, self.position = url, size, 0
        self.start = max(0, size - 65536)
        self.buffer = fetch(url, (self.start, size))

    def seek(self, offset, whence=io.SEEK_SET):
        origin = {io.SEEK_SET: 0, io.SEEK_CUR: self.position, io.SEEK_END: self.size}
        self.position = origin[whence] + offset
        return self.position

    def seekable(self):
        return True

    def tell(self):
        return self.position

    def read(self, count=-1):
        end = self.size if count < 0 else min(self.position + count, self.size)
        if end <= self.position:
            return b""
        if not self.start <= self.position <= end <= self.start + len(self.buffer):
            self.start = self.position
            self.buffer = fetch(self.url, (self.start, min(self.size, max(end, self.start + 4096))))
        data = self.buffer[self.position - self.start:end - self.start]
        self.position = end
        return data


def zip_tables(source, *members):
    with zipfile.ZipFile(RemoteZip(source["url"], source["size"])) as archive:
        for member in members:
            yield [json.loads(row) for row in archive.read(member + ".jsonl").splitlines()]


def json_types(rows):
    return [(row["_key"], row["name"]["en"], row["groupID"], row.get("published", False))
            for row in rows if row.get("name", {}).get("en")]


def csv_types(data, delimiter=",", encoding="utf-8-sig"):
    return [(int(row["typeID"].replace(".", "")), row["typeName"], int(row["groupID"].replace(".", "")),
             row["published"].lower() in {"1", "true"})
            for row in csv.DictReader(io.StringIO(data.decode(encoding)), delimiter=delimiter)
            if row.get("typeID") and row.get("typeName")]


def sql_types(data):
    sql = data.decode("utf-8")
    columns = re.findall(r"^  `([^`]+)` ", sql, re.MULTILINE)
    literal = re.compile(r"'((?:[^'\\]|\\.)*)'|([^,()]+)")
    result = []
    for line in sql.splitlines():
        insert = re.match(r"INSERT INTO `invTypes`(?: \(([^)]+)\))? VALUES (.*);$", line)
        if not insert:
            continue
        fields = re.findall(r"`([^`]+)`", insert[1]) if insert[1] else columns
        id_col, name_col, group_col, pub_col = (fields.index(key) for key in ("typeID", "typeName", "groupID", "published"))
        values = [s or u for s, u in literal.findall(insert[2])]
        if len(values) % len(fields):
            raise ValueError("Malformed invTypes SQL values")
        for start in range(0, len(values), len(fields)):
            name = re.sub(r"\\(.)", lambda m: {"n": "\n", "r": "\r", "t": "\t"}.get(m[1], m[1]), values[start + name_col])
            result.append((int(values[start + id_col]), name, int(values[start + group_col]), values[start + pub_col] == "1"))
    return result


def old_types(source):
    url = source["url"]
    if source["format"] == "rmr":
        with tarfile.open(fileobj=io.BytesIO(fetch(url)), mode="r:bz2") as archive:
            rar = archive.extractfile("red-moon-rising-sde/data_misc_csv.rar").read()
        # bsdtar can unpack the original CCP RAR without any Python dependencies.
        data = subprocess.run(["bsdtar", "-xOf", "-", "dbo_invTypes.csv"], input=rar, capture_output=True, check=True).stdout
        return csv_types(data, delimiter=";", encoding="cp1252")
    if source["format"] == "pyfa":
        with tarfile.open(fileobj=io.BytesIO(fetch(url)), mode="r:bz2") as archive:
            with tempfile.TemporaryDirectory() as directory:
                path = Path(directory) / "eve.db"
                (member,) = (member for member in archive.getmembers() if member.name.endswith(".db"))
                path.write_bytes(archive.extractfile(member).read())
                with sqlite3.connect(path) as database:
                    return database.execute("select typeID, typeName, groupID, published from invTypes").fetchall()
    if source["format"] == "crucible":
        return [(int(id_), name, int(group), True) for id_, name, group in csv.reader(io.StringIO(fetch(url).decode("utf-8-sig")))]
    try:
        return csv_types(bz2.decompress(fetch(url + "invTypes.csv.bz2")))
    except HTTPError as error:
        if error.code != 404:
            raise
        return sql_types(bz2.decompress(fetch(url + "invTypes.sql.bz2")))


def history(source, cache):
    name = hashlib.sha256(source["url"].encode()).hexdigest()[:16] + ".json"
    path = cache / name
    if path.exists():
        return json.loads(path.read_text(encoding="utf-8"))
    if source["format"] == "jsonl":
        rows = json_types(next(zip_tables(source, "types")))
    else:
        rows = old_types(source)
    if len(rows) < 10000:
        raise ValueError(f"Incomplete invTypes table ({len(rows)} rows) at {source['url']}")
    path.write_text(json.dumps(rows, ensure_ascii=False), encoding="utf-8")
    return rows


def discover(cutoff):
    links = re.findall(r'href="([^"/]+/)"', fetch(FUZZWORK).decode())
    legacy = {link for link in links if re.fullmatch(
        r"(?:sde-.*-TRANQUILITY(?:-2)?|(?:retribution|odyssey|rubicon|kronos|crius|hyperion|oceanus|phoebe|rhea|proteus|tiamat|scylla|mosaic|sdecarnyx|aegis|galatea|vanguard|parallax|frostline|yc118)-[\w.-]+)/", link)}
    # Phoebe 0.9, Crius beta and Singularity were test builds.
    legacy.difference_update({"phoebe-0.9-106316/", "crius-beta3/", "odyssey-1.0.12-89967-fixed/"})
    legacy.update("Crucible/cru16 Escalation/escalation1.0 Inferno/inferno10 Inferno/inferno11 Inferno/inferno12".split())
    sources = [{"format": "rmr", "url": EVEREF + "older/red-moon-rising-sde.tar.bz2"},
               {"format": "crucible", "url": FUZZWORK + "Crucible/typeids-cru1-5.csv"}]
    pyfa_files = ("eve-101786.db", "eve-dominion.db", "eve-dominion-1.1.1.db", "eve-tyrannis-1.0.1-156690", "eve-tyrannis-1.0.3-167296")
    sources[1:1] = [{"format": "pyfa", "url": f"https://downloads.sourceforge.net/project/pyfa/db/{name}.tar.bz2"} for name in pyfa_files]
    sources.extend({"format": "fuzzwork", "url": FUZZWORK + path.rstrip("/") + "/"} for path in sorted(legacy))
    for year in range(2025, int(cutoff[:4]) + 1):
        files = json.loads(fetch(EVEREF + f"{year}/index.json"))["files"]
        sources.extend({"format": "jsonl", "url": row["url"], "size": row["size"]}
                       for row in sorted(files, key=lambda row: row.get("sequence_number", 0))
                       if row["type"] == "sde-v2-jsonl" and row["last_modified"][:10] <= cutoff)
    return sources


def key(name):
    return "".join(c for c in unicodedata.normalize("NFKC", name).upper()
                   if not c.isspace() and unicodedata.category(c) != "Pd" and c not in "'‘’\"“”.,")


def replacements(historical, live, cache):
    """Only accept documented conversions with a unique old and current SDE type ID."""
    conversions = defaultdict(set)
    for url in CONVERSION_NOTES:
        path = cache / (url.rsplit("/", 1)[-1] + ".html")
        if not path.exists():
            path.write_bytes(fetch(url))
        article = path.read_text(encoding="utf-8")
        for value in re.findall(r'"value":("(?:\\.|[^"\\])*")', article):
            names = CONVERSION.split(json.loads(value).strip(), maxsplit=1)
            if len(names) != 2:
                continue
            from_ids = historical.get(key(names[0]), set())
            to_ids = live.get(key(names[1]), set())
            if len(from_ids) == len(to_ids) == 1:
                conversions[next(iter(from_ids))].add(next(iter(to_ids)))
    return {id_: next(iter(ids)) for id_, ids in conversions.items() if len(ids) == 1}


def transition_sheet(source, cache):
    filename, digest = source
    path = cache / filename
    data = path.read_bytes() if path.exists() else fetch(T3_MIRROR + filename)
    if hashlib.sha256(data).hexdigest() != digest:
        raise ValueError(f"Unexpected checksum for {filename}")
    path.write_bytes(data)
    return csv.reader(io.StringIO(data.decode("utf-8-sig")))


def subsystem_rework(sources, cache, current_types, fit_types):
    def snapshot(day):
        source = next(row for row in sources if row["url"] == FUZZWORK + f"sde-{day}-TRANQUILITY/")
        return {name: (id_, group) for id_, name, group, published in history(source, cache) if published}

    old, new = snapshot("20170613"), snapshot("20170712")
    hull_ids = {hull: old[hull][0] for hull in T3_HULLS}
    legacy, loose = {}, {}
    for old_name, new_name in transition_sheet(T3_LOOSE, cache):
        hull, _, role = old_name.partition(" ")
        slot = role.partition(" - ")[0]
        if hull not in hull_ids or slot not in T3_OLD_SLOTS:
            continue  # The sheet also includes skills, datacores and relics.
        old_id, _ = old[old_name]
        new_id, new_group = new[new_name]
        old_slot = T3_OLD_SLOTS.index(slot)
        new_slot = (0, 1, 0, 2, 3)[old_slot]
        if (not new_name.startswith(hull + " ") or new_group != T3_NEW_GROUPS[new_slot]
                or fit_types.get(new_id) != 32 or current_types[old_id][2]):
            raise ValueError(f"Invalid loose subsystem conversion: {old_name} -> {new_name}")
        legacy[old_id] = {"id": old_id, "name": old_name, "hull": hull_ids[hull], "slot": old_slot}
        loose[old_id] = new_id
    if any(count != 4 for count in Counter((item["hull"], item["slot"]) for item in legacy.values()).values()) \
            or len(legacy) != 80:
        raise ValueError("Incomplete loose subsystem table")

    layouts = defaultdict(dict)
    replaced = 0
    for hull, *row in transition_sheet(T3_LAYOUTS, cache):
        hull_id = hull_ids[hull]
        old_ids = tuple(old[f"{hull} {slot} - {name}"][0] for slot, name in zip(T3_OLD_SLOTS, row[:5]))
        if len(row) != 10 or old_ids in layouts[hull_id] or any(id_ not in loose for id_ in old_ids):
            raise ValueError(f"Invalid or repeated layout for {hull}: {row[:5]}")
        new_ids = []
        for slot, name in enumerate(row[5:]):
            id_, group = new[name]
            valid = name.startswith(hull + " ") and (slot == 4 or group == T3_NEW_GROUPS[slot])
            if not valid and hull == "Proteus" and slot == 1:
                # The archived sheet contains incompatible Defensive entries in a block of
                # Proteus rows. Preserve the valid outputs and use the documented loose
                # conversion for Defensive. Record the substitution in the generated row.
                id_ = loose[old_ids[1]]
                replaced += 1
            elif not valid:
                raise ValueError(f"Invalid fitted subsystem conversion for {hull}: {name}")
            if fit_types.get(id_) != 32:
                raise ValueError(f"Converted subsystem {id_} is missing from the current SDE")
            new_ids.append(-id_ if not valid else id_)
        layouts[hull_id][old_ids] = new_ids
    if len(layouts) != 4 or any(len(layout) != 1024 for layout in layouts.values()):
        raise ValueError("Incomplete fitted subsystem table")

    # One row per layout, ordered as old five, new four, then the cargo refund.
    with T3_OUTPUT.open("w", encoding="utf-8", newline="\n") as output:
        output.write('{\n  "items": ' + json.dumps([legacy[id_] for id_ in sorted(legacy)]) + ',\n  "layouts": {\n')
        for i, (hull, rows) in enumerate(sorted(layouts.items())):
            entries = ",\n".join("      " + json.dumps([*old_ids, *new_ids])
                                 for old_ids, new_ids in sorted(rows.items()))
            output.write(f'    "{hull}": [\n{entries}\n    ]' + (",\n" if i < 3 else "\n"))
        output.write("  }\n}\n")
    print(f"{len(loose)} loose T3 conversions, {sum(map(len, layouts.values()))} fitted layouts. "
          f"{replaced} incompatible Defensive entries use the documented loose conversion.")
    return loose, legacy


def generate(sources, cache, workers):
    current = sources[-1]
    types, groups, categories, mutations = zip_tables(current, "types", "groups", "categories", "dynamicItemAttributes")
    type_rows = json_types(types)
    standard_tech_one = {row["_key"] for row in types if row.get("metaGroupID") == 1 and row.get("metaLevel", 0) == 0}
    names = {id_: name for id_, name, _, published in type_rows if published}
    group_by_type = {id_: group for id_, _, group, _ in type_rows}
    category_by_group = {row["_key"]: row["categoryID"] for row in groups}
    group_names = {row["_key"]: row["name"]["en"] for row in groups}
    category_names = {row["_key"]: row["name"]["en"] for row in categories}
    fit_types = {id_: category_by_group[group] for id_, _, group, published in type_rows
                 if published and category_by_group.get(group) in FIT_CATEGORIES}
    live_fit_ids = defaultdict(set)
    for id_ in fit_types:
        live_fit_ids[key(names[id_])].add(id_)
    published_history = defaultdict(set)
    seen = defaultdict(set)
    with ThreadPoolExecutor(max_workers=workers) as pool:
        for source, rows in zip(sources, pool.map(lambda source: history(source, cache), sources)):
            print(f"{source['url']} ({len(rows)} types)", flush=True)
            for id_, name, group, published in rows:
                if published and name and (id_ in fit_types or category_by_group.get(group) in FIT_CATEGORIES):
                    seen[id_].add(name)
                    if id_ not in names:
                        published_history[key(name)].add(id_)
                    elif id_ in fit_types:
                        live_fit_ids[key(name)].add(id_)

    converted = replacements(published_history, live_fit_ids, cache)
    current_types = {id_: (name, group, published) for id_, name, group, published in type_rows}
    loose, legacy = subsystem_rework(sources, cache, current_types, fit_types)
    converted.update(loose)
    for id_, item in legacy.items():
        seen[id_].update((item["name"], current_types[id_][0]))

    owners = defaultdict(set)
    for id_, name in names.items():
        owners[name.upper()].add(id_)
    for id_, old_names in seen.items():
        target = converted.get(id_, id_)
        for name in old_names:
            owners[name.upper()].add(target)
    aliases, conversions = {}, {}
    for id_, old_names in seen.items():
        target = converted.get(id_, id_)
        if target not in fit_types:
            continue
        for name in old_names:
            if name.upper() != names[target].upper() and owners[name.upper()] == {target}:
                (conversions if id_ in converted else aliases)[name] = target

    bases = defaultdict(set)
    for row in mutations:
        for mapping in row["inputOutputMapping"]:
            output = mapping["resultingType"]
            if output in fit_types:
                bases[output].update(id_ for id_ in mapping["applicableTypes"] if id_ in fit_types)

    references = {}
    for output, ids in bases.items():
        stem = key(re.sub(r"\b(?:Abyssal|Mutated)\s+", "", names[output], count=1, flags=re.IGNORECASE))
        labelled = {id_ for id_ in ids if key(names[id_]) in {stem, stem + "I"}}
        # Families with several possible standard bases stay ambiguous.
        for candidates in (ids, labelled, ids & standard_tech_one):
            if len(candidates) == 1:
                references[output] = next(iter(candidates))
                break

    def category(id_):
        group = group_names[group_by_type[id_]]
        if group.startswith("Rig "):
            return "Rig"
        if fit_types[id_] == 8 and "script" in group.lower():
            return "Script"
        if fit_types[id_] == 20 and "Booster" in group:
            return "Booster"
        return category_names[fit_types[id_]]

    counts = Counter(category(id_) for id_ in aliases.values())
    conversion_counts = Counter(category(id_) for id_ in conversions.values())
    output = {"build": current["url"].rsplit("/", 1)[-1], "releases": len(sources),
              "aliases": dict(sorted(aliases.items())), "conversions": dict(sorted(conversions.items())),
              "mutations": {id_: sorted(ids) for id_, ids in sorted(bases.items()) if ids},
              "mutationReferences": dict(sorted(references.items()))}
    OUTPUT.write_text(json.dumps(output, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"{len(aliases)} historical names across {len(set(aliases.values()))} types: {dict(sorted(counts.items()))}")
    print(f"{len(conversions)} additional names from documented type conversions: {dict(sorted(conversion_counts.items()))}")
    print(f"{len(bases)} mutation families ({len(references)} with a unique or reference base).")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cache", type=Path, required=True, help="External directory for cached historical name tables")
    parser.add_argument("--workers", type=int, default=4)
    parser.add_argument("--refresh-through", help="Refresh the pinned release list through YYYY-MM-DD")
    args = parser.parse_args()
    if args.refresh_through:
        MANIFEST.write_text(json.dumps(discover(args.refresh_through), indent=2) + "\n", encoding="utf-8")
    args.cache.mkdir(parents=True, exist_ok=True)
    generate(json.loads(MANIFEST.read_text(encoding="utf-8")), args.cache, args.workers)


if __name__ == "__main__":
    main()
