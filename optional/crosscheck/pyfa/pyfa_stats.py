"""Compute fit stats with Pyfa's engine (eos), headless, all skills at V.
Usage: python pyfa_stats.py <pyfa_dir> <fits.json> <out.json>
fits.json: [{"name": ..., "eft": "...", "mode": "Sharpshooter"|null}]
"""
import json
import sys

pyfa_dir, fits_path, out_path = sys.argv[1], sys.argv[2], sys.argv[3]
sys.path.insert(0, pyfa_dir)
sys._called_from_test = True  # in-memory saved data, no user profile

import config  # noqa: E402
config.defPaths(None)
import eos.config  # noqa: E402
import eos.db  # noqa: E402
eos.db.saveddata_meta.create_all(eos.db.saveddata_engine)

from eos.saveddata.character import Character  # noqa: E402
# Pyfa's ESI login dialog drags in the whole GUI; the engine never needs it
import types  # noqa: E402
class _Stub:
    def __init__(self, *a, **k): pass
    def __getattr__(self, name): return _Stub()
for _name in ("gui.ssoLogin", "gui.mainFrame"):
    _stub = types.ModuleType(_name)
    _stub.__getattr__ = lambda name: _Stub
    sys.modules[_name] = _stub
import service.fit  # noqa: E402,F401
from service.port.eft import importEft  # noqa: E402
from eos.gamedata import Item  # noqa: E402


def stats(entry):
    fit = importEft(entry["eft"].splitlines())
    if fit is None:
        return {"error": "import failed"}
    fit.character = Character.getAll5()
    for m in list(fit.modules) + list(fit.drones):
        if getattr(m, "owner", None) is None:
            m.owner = fit
    if entry.get("mode"):
        hull = fit.ship.item.name
        mode_item = eos.db.gamedata_session.query(Item).filter(Item.name == f"{hull} {entry['mode']} Mode").first()
        if mode_item is not None:
            from eos.saveddata.mode import Mode
            fit.mode = Mode(mode_item)
    for d in fit.drones:  # EFT import leaves drones in the bay; launch what bandwidth allows
        d.amountActive = d.amount
    fit.clear()
    fit.calculateModifiedAttributes()
    ship = fit.ship
    a = ship.getModifiedItemAttr
    ehp = fit.ehp  # uniform damage
    resist = {}
    for layer, prefix in (("shield", "shield"), ("armor", "armor"), ("hull", "")):
        resist[layer] = {
            dmg: round(1 - a(f"{prefix}{dmg.capitalize()}DamageResonance" if prefix else f"{dmg}DamageResonance"), 4)
            for dmg in ("em", "thermal", "kinetic", "explosive")
        }
    cap = fit.capState
    return {
        "ship": ship.item.name,
        "dps": round(fit.getTotalDps().total, 1),
        "weapon_dps": round(fit.getWeaponDps().total, 1),
        "drone_dps": round(fit.getDroneDps().total, 1),
        "volley": round(fit.getTotalVolley().total, 1),
        "ehp_total": round(sum(ehp.values())),
        "ehp": {k: round(v) for k, v in ehp.items()},
        "hp": {"shield": round(a("shieldCapacity")), "armor": round(a("armorHP")), "hull": round(a("hp"))},
        "resists": resist,
        "max_speed": round(fit.maxSpeed, 1),
        "align_time": round(fit.alignTime, 2),
        "signature": round(a("signatureRadius"), 1),
        "lock_range_km": round(fit.maxTargetRange / 1000, 2),
        "scan_res": round(a("scanResolution"), 1),
        "cap_capacity": round(a("capacitorCapacity"), 1),
        "cap_recharge_s": round(a("rechargeRate") / 1000, 1),
        "cap_stable": bool(fit.capStable),
        "cap_state": round(cap, 1) if isinstance(cap, (int, float)) else None,
        "cpu_used": round(fit.cpuUsed, 2),
        "cpu_total": round(a("cpuOutput"), 2),
        "pg_used": round(fit.pgUsed, 2),
        "pg_total": round(a("powerOutput"), 2),
    }


results = []
for entry in json.load(open(fits_path, encoding="utf-8")):
    try:
        results.append({"name": entry["name"], **stats(entry)})
    except Exception as ex:  # report and continue
        results.append({"name": entry["name"], "error": f"{type(ex).__name__}: {ex}"})
json.dump(results, open(out_path, "w", encoding="utf-8"), indent=1)
print(f"{len(results)} fits")
