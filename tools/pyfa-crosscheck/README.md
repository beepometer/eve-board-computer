# Cross-checking the fitting engine against Pyfa

Pyfa is the community's reference fitting tool. These scripts run the same fits through
Pyfa's engine (headless) and through `eve_fit_stats` (all skills V), and compare 28 values
per fit: DPS, volley, EHP, hit points, all 12 resists, speed and align with the prop module
running, signature, lock range, scan resolution, capacitor (capacity, recharge, stable and
stable %) and CPU/powergrid. Tolerance: 1% (0.6 points for resists).

Pyfa is GPL-3.0 and is **not** part of this repository; the scripts only import it.

```
git clone --depth 1 --branch v2.70.1 https://github.com/pyfa-org/Pyfa.git pyfa
python -m venv venv
venv\Scripts\pip install sqlalchemy==2.0.51 logbook==1.9.2 roman==5.2 pyyaml numpy packaging python-dateutil requests requests-cache beautifulsoup4 markdown2 wxPython cryptography python-jose matplotlib
cd pyfa && ..\venv\Scripts\python db_update.py && cd ..
venv\Scripts\python pyfa_stats.py pyfa fits.json pyfa_out.json
python compare.py path\to\eve-board-computer.exe fits.json pyfa_out.json
```

Result on 2026-11-29 (Pyfa 2.70.1, 20 fits across lasers, projectiles, hybrids, rockets,
light/heavy/heavy assault/cruise missiles, medium and sentry drones, buffer and active tanks,
capacitor boosters and T3 destroyer modes): every value within tolerance except one
capacitor-stable percentage (30.6% vs 32.8%) and one time-to-empty (41m40s vs 40m49s).
