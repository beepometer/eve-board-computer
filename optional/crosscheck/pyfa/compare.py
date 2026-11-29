"""Run the same fits through EVE Board Computer (MCP, skills all5) and compare with Pyfa's numbers."""
import json
import re
import subprocess
import sys

exe, fits_path, pyfa_path = sys.argv[1], sys.argv[2], sys.argv[3]
fits = json.load(open(fits_path, encoding="utf-8"))
pyfa = {r["name"]: r for r in json.load(open(pyfa_path, encoding="utf-8"))}

p = subprocess.Popen([exe], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
def send(o): p.stdin.write((json.dumps(o) + "\n").encode()); p.stdin.flush()
def recv(i):
    while True:
        m = json.loads(p.stdout.readline())
        if m.get("id") == i: return m
send({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "cmp", "version": "1"}}}); recv(1)
send({"jsonrpc": "2.0", "method": "notifications/initialized"})

def num(text):
    m = re.match(r"\s*([\d.]+)", str(text))
    return float(m.group(1)) if m else None

rows, worst = [], {}
for i, f in enumerate(fits, start=10):
    args = {"fit": f["eft"], "skills": "all5"}
    if f.get("mode"): args["tacticalMode"] = f["mode"].lower()
    send({"jsonrpc": "2.0", "id": i, "method": "tools/call", "params": {"name": "eve_fit_stats", "arguments": args}})
    text = recv(i)["result"]["content"][0]["text"]
    doc = json.loads(text)["fit"]
    if doc.get("unknown"): print(f"!! {f['name']}: unknown {doc['unknown']}")
    s = doc["stats"]
    ours = {
        "dps": s["damage"]["dps"], "volley": s["damage"]["volley"], "ehp_total": s["tank"]["ehp"],
        "shield_hp": s["tank"]["layers"][0]["hp"], "armor_hp": s["tank"]["layers"][1]["hp"], "hull_hp": s["tank"]["layers"][2]["hp"],
        "max_speed": s["navigation"]["velocity_with_prop"], "align_time": s["navigation"].get("align_with_prop_s") or s["navigation"]["align_time_s"],
        "signature": s["navigation"].get("signature_with_prop_m", s["navigation"]["signature_m"]),
        "lock_range_km": s["targeting"]["lock_range_km"], "scan_res": s["targeting"]["scan_resolution_mm"],
        "cap_capacity": s["capacitor"]["capacity"], "cap_recharge_s": s["capacitor"]["recharge_s"], "cap_stable": s["capacitor"]["stable"], "cap_pct": s["capacitor"]["stable_at_pct"] if s["capacitor"]["stable"] else None,
        "cpu_used": num(s["fitting"]["cpu"]), "pg_used": num(s["fitting"]["powergrid"]),
    }
    for layer, idx in (("shield", 0), ("armor", 1), ("hull", 2)):
        for dmg in ("em", "thermal", "kinetic", "explosive"):
            ours[f"{layer}_{dmg}"] = s["tank"]["layers"][idx]["resists_pct"][dmg] / 100
    py = pyfa[f["name"]]
    theirs = {
        "dps": py["dps"], "volley": py["volley"], "ehp_total": py["ehp_total"],
        "shield_hp": py["hp"]["shield"], "armor_hp": py["hp"]["armor"], "hull_hp": py["hp"]["hull"],
        "max_speed": py["max_speed"], "align_time": py["align_time"], "signature": py["signature"],
        "lock_range_km": py["lock_range_km"], "scan_res": py["scan_res"],
        "cap_capacity": py["cap_capacity"], "cap_recharge_s": py["cap_recharge_s"], "cap_stable": py["cap_stable"], "cap_pct": py["cap_state"] if py["cap_stable"] else None,
        "cpu_used": py["cpu_used"], "pg_used": py["pg_used"],
    }
    for layer in ("shield", "armor", "hull"):
        for dmg in ("em", "thermal", "kinetic", "explosive"):
            theirs[f"{layer}_{dmg}"] = py["resists"][layer][dmg]
    diffs = {}
    for k, ov in ours.items():
        tv = theirs[k]
        if isinstance(ov, bool) or isinstance(tv, bool):
            if bool(ov) != bool(tv): diffs[k] = (ov, tv, None)
            continue
        if ov is None or tv is None: continue
        tol = 0.006 if k.split("_")[-1] in ("em", "thermal", "kinetic", "explosive") else 0.01  # resist points vs 1% relative
        rel = abs(ov - tv) if tol == 0.006 else abs(ov - tv) / max(abs(tv), 1e-9)
        if rel > tol: diffs[k] = (ov, tv, round(rel * 100, 2))
        worst[k] = max(worst.get(k, 0), rel)
    rows.append((f["name"], diffs))
p.stdin.close(); p.wait(timeout=20)

for name, diffs in rows:
    print(f"== {name}: {'OK' if not diffs else f'{len(diffs)} differences'}")
    for k, (o, t, pct) in diffs.items():
        print(f"   {k}: ours {o}  pyfa {t}  ({pct}% )" if pct is not None else f"   {k}: ours {o}  pyfa {t}")
print("fields compared per fit:", len(worst))
