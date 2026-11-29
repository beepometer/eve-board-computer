"""Three-way check: EVE Board Computer vs Pyfa vs refine, same fits, all skills V.
Usage: python compare3.py <eve-board-computer.exe> <fits.json> <pyfa_out.json> <refine_out.json>"""
import json
import re
import subprocess
import sys

exe, fits_path, pyfa_path, refine_path = sys.argv[1:5]
fits = json.load(open(fits_path, encoding="utf-8"))
REFINE_ALIGN = pyfa_path == "-"  # no Pyfa: compare our warp tick with refine's
pyfa = {r["name"]: r for r in json.load(open(pyfa_path, encoding="utf-8"))} if pyfa_path != "-" else {}
refine = {r["name"]: r for r in json.load(open(refine_path, encoding="utf-8"))}

p = subprocess.Popen([exe], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
def send(o): p.stdin.write((json.dumps(o) + "\n").encode()); p.stdin.flush()
def recv(i):
    while True:
        m = json.loads(p.stdout.readline())
        if m.get("id") == i: return m
send({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "cmp3", "version": "1"}}}); recv(1)
send({"jsonrpc": "2.0", "method": "notifications/initialized"})

def num(t):
    m = re.match(r"\s*([\d.]+)", str(t)); return float(m.group(1)) if m else None

LAYERS = ("shield", "armor", "hull"); DMG = ("em", "thermal", "kinetic", "explosive")

def flat_pyfa(r):
    d = {"dps": r["dps"], "volley": r["volley"], "ehp_total": r["ehp_total"], "max_speed": r["max_speed"],
         "align_time": r["align_time"], "signature": r["signature"], "lock_range_km": r["lock_range_km"], "scan_res": r["scan_res"],
         "cap_capacity": r["cap_capacity"], "cap_stable": r["cap_stable"], "cap_state": r["cap_state"],
         "cpu_used": r["cpu_used"], "pg_used": r["pg_used"]}
    for L in LAYERS:
        d[f"{L}_hp"] = r["hp"][L]
        for t in DMG: d[f"{L}_{t}"] = r["resists"][L][t]
    return d

def flat_refine(r):
    d = {k: r.get(k) for k in ("dps", "volley", "ehp_total", "max_speed", "align_time", "signature", "lock_range_km", "scan_res", "cap_capacity", "cap_stable", "cap_state", "cpu_used", "pg_used")}
    for L in LAYERS:
        d[f"{L}_hp"] = (r.get("hp") or {}).get(L)
        for t in DMG: d[f"{L}_{t}"] = ((r.get("resists") or {}).get(L) or {}).get(t)
    return d

def flat_ours(s):
    c = s["capacitor"]
    d = {"dps": s["damage"]["dps"], "volley": s["damage"]["volley"], "ehp_total": s["tank"]["ehp"],
         "max_speed": s["navigation"]["velocity_with_prop"] or s["navigation"]["max_velocity"],
         "align_time": s["navigation"]["warps_in_s"] if REFINE_ALIGN else (s["navigation"].get("align_with_prop_s") or s["navigation"]["align_time_s"]),
         "signature": s["navigation"].get("signature_with_prop_m") or s["navigation"]["signature_m"],
         "lock_range_km": s["targeting"]["lock_range_km"], "scan_res": s["targeting"]["scan_resolution_mm"],
         "cap_capacity": c["capacity"], "cap_stable": c["stable"],
         "cap_state": c["stable_at_pct"] if c["stable"] else None,
         "cpu_used": num(s["fitting"]["cpu"]), "pg_used": num(s["fitting"]["powergrid"])}
    for i, L in enumerate(LAYERS):
        d[f"{L}_hp"] = s["tank"]["layers"][i]["hp"]
        for t in DMG: d[f"{L}_{t}"] = s["tank"]["layers"][i]["resists_pct"][t] / 100
    return d

def close(a, b, key):
    if a is None or b is None: return True
    if isinstance(a, bool) or isinstance(b, bool): return bool(a) == bool(b)
    if key.split("_")[-1] in DMG: return abs(a - b) <= 0.006
    if key == "cap_state": return abs(a - b) <= 2.5
    if key == "align_time": return abs(a - b) <= 0.6  # refine rounds up to the warp tick
    return abs(a - b) <= 0.01 * max(abs(b), 1)

summary = {"all three agree": 0}
for i, f in enumerate(fits, start=10):
    args = {"fit": f["eft"], "skills": "all5"}
    if f.get("mode"): args["tacticalMode"] = f["mode"].lower()
    for k_in, k_out in (("overheat", "overheat"), ("environment", "environment"), ("boosters", "boosters"), ("enemy", "enemy")):
        if f.get(k_in): args[k_out] = f[k_in]
    send({"jsonrpc": "2.0", "id": i, "method": "tools/call", "params": {"name": "eve_fit_stats", "arguments": args}})
    ours = flat_ours(json.loads(recv(i)["result"]["content"][0]["text"])["fit"]["stats"])
    rf = flat_refine(refine[f["name"]])
    py = flat_pyfa(pyfa[f["name"]]) if f["name"] in pyfa else dict(rf)  # no Pyfa run: compare ours vs refine
    if f["name"] in pyfa and not pyfa[f["name"]]["cap_stable"]: py["cap_state"] = None
    if not refine[f["name"]].get("cap_stable"): rf["cap_state"] = None
    issues = []
    for k in ours:
        o, p_, r_ = ours[k], py.get(k), rf.get(k)
        op, orf, prf = close(o, p_, k), close(o, r_, k), close(p_, r_, k)
        if op and orf: continue
        who = "ours differs" if (not op and not orf and prf) else "refine differs" if (op and not orf and not prf) else "pyfa differs" if (orf and not op and not prf) else "all differ"
        issues.append(f"   {k}: ours {o}  pyfa {p_}  refine {r_}  -> {who}")
    print(f"== {f['name']}: {'all three agree' if not issues else str(len(issues)) + ' issues'}")
    for line in issues: print(line)
p.stdin.close(); p.wait(timeout=20)
