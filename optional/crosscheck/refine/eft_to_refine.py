"""Turn fits.json (EFT text) into refcheck input (type IDs, racks), from CCP's SDE."""
import json
import re
import sys
import zipfile

sde_zip, fits_path, out_path = sys.argv[1], sys.argv[2], sys.argv[3]
z = zipfile.ZipFile(sde_zip)
groups = {}
for line in z.open("groups.jsonl"):
    g = json.loads(line)
    groups[g["_key"]] = g.get("categoryID")
names, skills, published = {}, [], {}
for line in z.open("types.jsonl"):
    t = json.loads(line)
    n = t.get("name", {}).get("en")
    if n:
        names.setdefault(n, t["_key"])
        if t.get("published"):
            names[n] = t["_key"]
    if t.get("published") and groups.get(t.get("groupID")) == 16:
        skills.append(t["_key"])
slot = {}
SLOT_EFFECTS = {12: "high", 13: "mid", 11: "low", 2663: "rig", 3772: "subsystem"}
for line in z.open("typeDogma.jsonl"):
    d = json.loads(line)
    for e in d.get("dogmaEffects", []):
        if e["effectID"] in SLOT_EFFECTS:
            slot[d["_key"]] = SLOT_EFFECTS[e["effectID"]]

out = []
for f in json.load(open(fits_path, encoding="utf-8")):
    lines = [l.strip() for l in f["eft"].splitlines()]
    ship_name = lines[0].strip("[]").split(",")[0].strip()
    fit = {"name": f["name"], "ship": names[ship_name], "stance": None, "modules": [], "rigs": [], "drones": [], "skills": skills}
    if f.get("mode"):
        fit["stance"] = names[f"{ship_name} {f['mode']} Mode"]
    for l in lines[1:]:
        if not l or l.startswith("[Empty"):
            continue
        m = re.match(r"^(.+) x(\d+)$", l)
        if m:
            fit["drones"].append({"type_id": names[m.group(1)], "count": int(m.group(2))})
            continue
        mod, _, charge = l.partition(", ")
        tid = names[mod]
        kind = slot.get(tid)
        if kind == "rig":
            fit["rigs"].append(tid)
        elif kind in ("high", "mid", "low"):
            fit["modules"].append({"type_id": tid, "rack": kind, "charge": names[charge] if charge else None})
    if f.get("overheat"): fit["overload"] = True
    if f.get("env_type"): fit["sw_effects"] = [names[f["env_type"]]]
    if f.get("boosters"): fit["boosters"] = [names[b.strip()] for b in f["boosters"].split(",")]
    if f.get("enemy"): fit["dps_profile"] = [float(x) for x in f["enemy"].split(",")]
    out.append(fit)
json.dump(out, open(out_path, "w", encoding="utf-8"))
print(len(out), "fits,", len(skills), "skills")
