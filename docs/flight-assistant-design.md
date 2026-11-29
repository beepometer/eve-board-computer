# Flight assistant: merged design (draft for discussion)

Merged from four independent brainstorms run on the same brief: two Opus (PvE combat;
threats before contact) and two Fable (experience design; unconventional inference), plus
the earlier board-computer design. Where they disagreed, the options are listed in section 8.
Numbers are starting values to tune on real fights, not game constants. Items marked
**(verify)** must be checked against real logs or the SDE before anything is built on them.

## 1. Principles everyone converged on

1. **The log is a sensor, the fitting engine is the model.** The combat log records exactly
   what happened to you and who did it; static data says exactly what each NPC can do; the
   engine knows your ship. Joined, they let us *estimate* what we cannot see (HP, cap, enemy
   count, range), with error bars.
2. **Most deaths are decided before the fight.** Undocking into a roam, jumping into a camp,
   sitting in a site while probes are out, taking a duel against a hull built to beat you. So
   the assistant is first a **threat forecaster**, second a fight coach.
3. **Attention is the scarcest resource; trust is what makes a word worth saying.** Speak only
   what changes the next 10 seconds. Say facts flat, guesses with a fixed hedge word. Admit
   blindness out loud.
4. **Advice, never action.** Every key is pressed by the pilot. Voice commands and phone buttons
   update the app's model only.

## 2. Five phases of a flight

### Phase 1: Docked, before undock
- **Identify the job.** ESI has no active-mission endpoint. Sources: the pilot says it
  ("mission Blockade"), copies the journal text, or pastes the probe-scanner result for a site;
  fallback is fingerprinting the first NPC names in the log (Phase 3).
- **Pre-simulate it.** For a known mission or site, run every wave through the engine against
  the current fit and mode: peak and sustained incoming DPS against your tank, capacitor
  timeline, best crystal per wave (from NPC orbit distance and resist holes), the wave where it
  goes wrong. Optionally against two or three saved fits ("the second fit finishes 3 minutes
  faster and never drops below half armor").
- **Undock briefing + pre-mortem** (≤ 30 s, spoken only while docked or in warp):
  > "Blood Raiders. EM and thermal, you're tanked for it. Two neuting cruisers in wave two —
  > your real threat. Peak incoming about 140 against your 190. Most likely way you lose this
  > ship tonight: neuted dry in wave two with the scrambler alive."
- **Hunter weather** for where you are going (Phase 2 data).
- **Pocket rehearsal on the phone**: swipe through waves with predicted margin and suggested
  crystal/mode per wave, before accepting the mission.

### Phase 2: Travel and threat forecasting
- **Hazard per system**, continuous:
  `λ(s,t) = λ_prior(s, hour-of-week) + Σ live kills·decay + Σ hunter tracks·P(here) + Σ intel·conf·decay`.
  - Prior from ~90 days of zKillboard history per system, bucketed by hour of week, plus
    CCP's monthly kill baseline (already in the app).
  - Hourly ESI counts as a slow correction: a high ratio of pod kills to ship kills (> 0.6)
    is a camp signature; high NPC kills means ratters, so hunters will come.
  - Live kills (zKillboard feed) decay over 15 minutes (gate), 30 (sites) or 60 (structures),
    weighted up when the victim was a PvE hull like yours killed at a site.
  - Transit risk per jump: `P(death) ≈ 1 − exp(−λ · exposure · vulnerability)`, with exposure
    = your align time on the gate.
- **Gate-camp classifier**: repeated kills on the same gate within 30 minutes, the same
  attackers (overlap ≥ 0.5), pods killed within 2 minutes, smartbombs, gate-gun-tanking hulls,
  mixed victim classes; minus points after 40 quiet minutes. Above 0.7 = avoid, 0.4–0.7 = scout
  or wait. "Probable camp on the Amamake gate in Osoggur. Four kills in twenty minutes, same six
  pilots. Alternative adds three jumps." Rerouting only after the pilot says yes.
- **Hunter tracks with arrival times**: attackers on nearby kills become tracks; tracks merge
  into gangs by corp and timing; a motion model moves them across the jump map (frigates about
  45 s per jump, cruisers about 70 s, biased toward ratting systems and their home). Spoken as
  an arrival time, not a map: "Seven-man gang, Thrashers and a Hecate, four jumps out, heading
  your way. Earliest arrival about three minutes." Then a countdown, like a missile warning.
- **Local paste → dossier**: per pilot, from public killboard data: danger, *site-hunter
  signature* (share of kills on PvE hulls away from gates and stations), usual gang size,
  signature ships, cyno/bait flags, whether they are usually active at this hour, age
  (scout alt or new player = "eyes, not teeth"). Spoken: the worst two names only; full table
  on the phone.
- **Local diff**: paste again and it speaks only who arrived. The highest-value habit to build.
- **D-scan paste as radar**:
  - combat probes on scan = urgent ("Combat probes, three AU. Someone is probing.");
  - two pastes a few seconds apart give closing speed from the distance column
    ("Hecate closing, in warp toward you");
  - composition flags tackle, neut boats and probers;
  - in wormholes (no Local) it asks for a paste only when the hazard rises, and treats an old
    scan as lower confidence.
- **Intel channels**: system/ship/count tokenizer over the static data, reporter reliability
  learned from whether a kill followed.
- **Wormholes**: class, statics, effect (fed into the engine: a Wolf-Rayet doubles your small
  laser damage), the residents and their active hours ("they killed three explorers this week;
  assume you're watched").

### Phase 3: First contact (the first seconds)
- **Site fingerprint**: the first 2–3 NPC names identify the site and pocket from mission data;
  an unexpected name means the wrong pocket, or a player.
- **Player contact**: a name that is not an NPC, or a player scram/point line, triggers an
  instant dossier (≤ 2 s) and a **duel verdict**:
  - Likely fits from their own losses in that hull (loss mails carry full fits), the weapons on
    their kills, and the common fits for that hull from recent low-sec losses.
  - Each run through the engine against your ship, both ways: time to kill, neut pressure,
    whether they can hold you.
  - The result is a win chance with a spread, cut for bait: a lone tanky ship from a corp whose
    kills average five or more attackers.
  - "Comet, blaster brawler likely. You win about seventy percent at ten kilometres. Fight in
    Sharpshooter." / "Sentinel. Neuts. Run." / "Hecate solo, but his corp averages eight on
    kills. Bait likely. Leave."
  - Refined during the fight: their top volley (a 1.49× hit) reveals their base damage after
    your resists, which picks the fit that explains it.
  - Pre-computed for every active hunter within 5 jumps, so the answer is already cached when
    one lands on you.
- **Tackle facts**: scram vs disruptor ("Disruptor, not scram. Your propulsion works. Burn out
  of range."), webs, neuts with exact GJ. Tackle type also brackets range.

### Phase 4: The fight (state estimation + decisions)
**Estimation**
- **Your HP.** Logged incoming damage is already after resists, signature and mode **(verify)**,
  so HP is a running sum. The unknown is your **local repairer, whose cycles are probably not
  logged (verify)**. All four brainstorms agree on the same three fixes:
  1. A small particle filter over starting HP, repairer on/off/heated and its start time.
     Report the 10th–90th percentile band; warnings always use the pessimistic end.
  2. **Pilot as sensor**: "armor sixty" by voice, or a one-thumb 10-button pad on the phone,
     collapses the band. The cheapest accuracy gain in the product.
  3. **Layer fingerprint**: against an NPC with a known damage profile, the ratio of logged to
     raw damage jumps when shield breaks into armor (very different resists). That is a free
     "shield gone" anchor, and it also shows how far the reactive hardener has adapted.
  4. Optional hotkey screenshot, one read per press (section 7).
- **Capacitor**: each laser cycle is visible as a hit or miss, and neuts are logged with the
  amount drained, so cap is replayed from what actually happened. The derived fact is the
  important one: **"rep stops at 1:40"**.
- **Enemy count, kills, waves**: each NPC fires on a fixed cycle (static data), so the stream
  of hits and misses per name can be separated into individual shooters ("pulse-train
  de-interleaving"; one-second timestamps limit it **(verify)**). Kills: a run of your shots at
  one name totalling ≥ 85% of its raw HP, and that shooter's cadence stops. Waves: new names,
  matched to the mission's trigger table ("Trigger down. Wave two: four frigates, one
  scrams.").
- **Range without an overview**: invert the turret formula on your observed hit quality. The
  roll gives a hit chance estimate **(verify the roll model)**; with your tracking/optimal/
  falloff and the NPC's orbit radius and speed, that becomes "they're in falloff" or "they're
  inside your tracking".
- **Clocks**: weapons timer (60 s after aggressing a player: "you can jump in 22 seconds"),
  enemy neut cycles ("neut in three seconds"), heat time.

**Decisions**
- **One margin number**: `M = time until you die (pessimistic) ÷ time until you win` (remaining
  enemy EHP in kill order, including waves until the next trigger). Green > 2, amber 1–2,
  red < 1, held 3 s before it changes colour.
- **Leave**: compare time-to-die with your exit time = align (Propulsion mode) + your learned
  reaction time + margin. Pre-warn at 3× ("Losing. Plan exit."), command at 1.5× ("Warp out
  now."), stricter when a player is involved. When scrammed, leaving is off the table and the
  question becomes a race: "Scrammer dies in 12 seconds, you have 30. Keep shooting it."
- **Target priority** is a solved scheduling problem: shooting in descending order of (their
  applied DPS on you ÷ your time to kill them) minimises damage taken (Smith's rule). Overrides:
  scrambler, then web, neut, ECM; the trigger dies last unless you're comfortably winning.
  Spoken only when the right target differs from what you are shooting.
- **Overheat** only when it flips the outcome (margin crosses 1, or the scrammer dies first);
  the app runs a heat clock and says "Guns off heat."
- **Crystal and mode** from the hit-quality mix every 10 shots; lasers swap crystals almost
  instantly, so these calls are cheap to follow.
- **Capacitor**: spoken at 90 / 45 / 20 seconds left, never continuously.

### Phase 5: After, and learning
- **Debrief**: site time, lowest armor, calls made and taken, ISK/hour; a "ghost run" of your
  best run of the same mission to compare against.
- **Loss autopsy with counterfactuals**: replay the last two minutes through the simulator and
  find the point of no return: "You were dead 40 s before the pod. Leaving at the second
  attacker would have worked. Overheating at the scram would not."
- **Learning proposes, never silently applies**: your reaction time feeds the leave call; your
  applied-vs-paper DPS per faction corrects kill times; advice you ignored three times with a
  good outcome is offered for removal in the debrief ("Stop the range calls? [Yes] [Keep]").
- **Trust page**: every prediction is scored afterwards. "When I said 'likely', I was right 84%
  of the time (61 calls)." If that slips under 75%, the app demotes its own wording one step
  and says so.

## 3. Interaction design

| Channel | Used for | Never for |
|---|---|---|
| Voice | action within 10 s; answers to questions | lists, more than one number, repeats |
| Earcons | recurring states (new wave, wave clear, estimate stale) | first occurrence of anything |
| Phone | state, bands, lists, reasons, history | anything that must be noticed now |
| Phone vibration | scram and player contact (backup to voice) | routine events |
| TV / game window | nothing | everything (no overlays) |

- **Attention budget**: a bucket of speech-seconds per minute (combat 6 s, travel 12 s, warp
  20 s, docked unlimited). Urgent bypasses it but is capped at 5 words.
- **Say it once**, then an earcon, then silence; re-spoken only when it escalates.
  **Escalate by words, not volume**: "Margin thinning." → "Leave soon." → "Leave now."
- **Silence must mean "fine"**: if the combat log stops updating while in space, it says so once.
- **Fixed confidence words**: no hedge = logged fact; "likely" > 80%; "probably" 60–80%;
  "maybe" 30–60%; "unknown". Numbers rounded to tens.
- **Mid-fight voice grammar** (about 25 phrases, no AI model in the loop, answer first):
  "Status." → "Holding. Armor near sixty, likely." · "Stay or go?" · "Who's on me?" →
  "Four. One scrambling, one neuting." · "Primary?" · "How long?" · "**Why?**" → the rule
  that fired · "Armor forty." → "Copy." · "Say again." · "Quiet." · "Mark." (bookmarks the
  debrief timeline).
- **Latency targets**: log line parsed ≤ 250 ms; urgent audio ≤ 700 ms (pre-rendered clips);
  voice answer starts ≤ 1.2 s; phone updated ≤ 500 ms; Local paste of 30 names → spoken
  verdict ≤ 4 s. Claude is for planning and debriefs, never in-fight answers.
- **Personas**: Silent running (urgent only), Wingman (default), Instructor (adds the "why";
  retires itself rule by rule once you follow a rule five times).
- **Phone modes switch automatically**: Fight (state colour for peripheral vision: teal
  holding, amber thinning, red leave, violet player; armor band, in/out DPS, tackle list,
  [ARMOR?] [QUIET] [MARK]), Travel (route strip with risk per jump, next system, camp verdict,
  [PASTE LOCAL] [ALT ROUTE]), Docked (debrief, questions, pre-mortem).
- **Optional sonification**: a quiet tone under the game audio whose pitch follows the margin.

## 4. What it should learn, and never do
Learn: reaction times, bail points, applied DPS per faction, site times and ISK/hour, which
calls help, intel-reporter reliability, personal no-go systems and hours.
Never: act in the client; nag for screenshots; quieten urgent calls after lucky survivals;
present a guess as a fact; apply a threshold change without asking; send pilot data anywhere;
keep dossiers on other players beyond public killboard data (local, expire after 30 days).

## 5. Rule lines (all four flagged the same set)
- Screenshot hotkey: one capture per deliberate press of a physical key; no timer, no
  hold-to-repeat, no voice trigger, no "press once to start watching", rate-limited, and the
  app must not keep asking for it.
- The app never causes a copy (no simulated Ctrl+A/Ctrl+C); it only reads what the pilot copied.
- ESI writes (waypoints, open window) only on an explicit pilot command, never as an automatic
  reaction.
- No overlay on the game window.
- Don't bypass ESI caching with several characters; respect zKillboard rate limits.

## 6. Disagreements to decide
- **Leave thresholds**: 1.5×/3× exit time (pre-warn/command), or 2.5× (4× with a player).
- **Alert budget**: per-minute speech-seconds bucket, or per-class cooldowns (1 urgent / 8–10 s,
  1 notable / 20–30 s). They can combine.
- **Particle filter vs simple band**: a 200–500 particle filter, or a two-case band (reps on /
  reps off) first.
- **Hunter motion model**: random walk biased to ratting systems vs simple "earliest arrival".
- **Duel verdict**: Monte Carlo win chance vs a deterministic race with the spread across
  candidate fits.

## 7. Verify before building
1. How fast the client writes the combat log to disk (flush latency), and timestamp resolution
   (one second?).
2. Whether local repairer cycles, remote reps and hardener changes appear in the log.
3. That logged damage is after resists, and the exact turret roll model (hit chance, 0.49
   offset, wrecking hits), also for NPC weapons.
4. Exact NPC rate-of-fire/orbit attributes in the static data and how well NPCs keep them.
5. Mission/dungeon data coverage for wave and trigger tables (EVE Uni/EveSurvival vs SDE).
6. Whether escalations show up in ESI notifications.
7. Fitted modules of the current ship: assets (1-hour cache) vs a fit paste.

## 8. Proposed build order
**Phase A: foundations — built 2026-11-29** (`Computer/FightState.cs`): fight state from the
combat log (incoming/outgoing damage, attackers, player detection, tackle registry, neuts,
remote reps), HP band per layer with "assumed full at fight start" anchor, pilot pins by voice
("armor sixty", "rep on/off") or phone pad, measured readings from optional modules; calls:
scrambled/pointed, player, losing (3× exit time), warp out (1.5×), tank fading while tackled;
voice "status", "why", "stay or go", "who's on me"; phone Fight screen; ship profile from the
current fit through the engine. Log is read 4×/s during a fight. Verified with a simulated fight
through the live app; still to verify on real combat logs (section 7).
**Phase A (original plan), about 2 days.**
- Measure the log (section 7), build the fight state core: incoming/outgoing DPS, tackle
  registry, player-vs-NPC detection.
- Urgent calls: "Scrammed", "Player", "Warp out" (simple band).
- Voice grammar v1: status, armor N, quiet, why, say again.
- Phone Fight screen.

**Phase B: forecasting — built 2026-11-29** (`Computer/ThreatField.cs`, `Computer/ScanMemory.cs`):
gate-camp classifier on live kills (same gate, same attackers, pods, smartbombs, gate-gun
tankers, mixed victims, decay after 40 quiet minutes); gangs by alliance/corp with a trail,
speed from their hulls and an earliest arrival ("3-man gang, 2 jumps out, heading your way");
Local repeat paste → who arrived (worst two named with their ship); d-scan → combat-probe
alarm, ships closing in warp from two pastes, new contacts; phone "Threats near you"; voice
"threats". Offline, it locates the pilot once and keeps the picture silently for the phone.
**Phase B leftovers built 2026-11-29 (#29):**
- Hour-of-week hazard prior (`Services/HazardPrior.cs`, `Computer/Features/HazardPriorFeature.cs`):
  zKillboard's per-system activity heatmap (day of week × UTC hour, about the last 90 days) →
  168 smoothed kills-per-hour buckets (neighbour hours share a quarter; sparse buckets shrink
  toward the same hour's weekly mean, weight 2/(2+mean)). Looked up only for systems the pilot
  frequents (low/null after one visit, high-sec after three) or routes through, at most weekly
  per system and 40 lookups a day; cached in `hazard-prior.json`. It shifts camp scores by up to
  ±1 log-odds (neutral at 0.3 kills/hour), gives gangs a probability, and lets eve_route_danger
  say "usually busy at this hour".
- Route checks on autopilot (`Computer/RouteWatch.cs`, `Computer/Features/RouteFeature.cs`): ESI
  does not expose the in-game route, so only a destination set through eve_set_destination (or
  the phone) is known. Planned over the stargate map; a jump off the plan is explained by the
  other route preference when it fits (inferred), else re-planned with warnings paused until the
  jumps follow again. The next three systems are checked every 2 s: a camp (p ≥ 0.5) on the
  arrival or exit gate → `route.camp_ahead` ("Camp likely on the X gate in Y, two jumps ahead"),
  a recent gate kill there → `route.gate_kill_ahead`.
- Intel-reporter reliability (`Computer/ReporterReliability.cs`): a report is confirmed by a
  player kill in its system (−5 to +15 min) or by another reporter; else half a miss. Beta
  posterior shrunk to the channel mean (4 pseudo-reports), 28-day half-life, kept locally in
  `intel-reporters.json`. It is the `intel.report` confidence; eve_computer action=intel lists it.
- Rule IDs and confidences for calibration: `threat.camp` (camp probability), `threat.gang` (gang
  probability), `route.camp_ahead` / `route.gate_kill_ahead` (camp probability of that gate),
  `intel.report` (reporter reliability before the report).
**Phase B (original plan), about 2 days.**
- Local dossier + diff, d-scan radar with probe alarm and closing speed.
- Hazard field + gate-camp classifier on route; hunter tracks with arrival time.

**Phase C: knowing the fight — built 2026-11-29**: NPC catalog from the SDE; contact/new-wave
calls; kill counting; Smith's-rule kill order with tackle/ewar overrides; grazing/missing calls;
capacitor replay with logged neuts; mission planner from the wiki's NPC tables with per-wave
verdicts and trigger tracking ("Trigger down. Next wave"). Not yet: pulse-train enemy counts,
the resist-layer anchor, inverse range estimation, crystal choice by NPC resists.
**Phase C follow-ups built 2026-11-29 (#37)**: the range inversion takes the engine's turret
numbers (`WeaponReport.Application`; the static data rates tracking at a 40 km signature
resolution); the grazing call uses weak hits as a share of hits (`FightState.GrazingShare` = 60%:
under the section-7 roll a shot is weak with chance min(c, 0.26) − 0.01, so at most 25% of all
shots, 25% of hits at optimal and 95% of hits at 1.5 falloffs; to be confirmed on real logs, #28);
wave paper damage counts each NPC (plan counts, else cadence counts; the planner keeps the wiki's
"2-3" ranges as their middle); ammo advice for projectiles, hybrids and missiles
(`AmmoAdvisor`, same 12% rule as crystals); tower sentry names checked against the SDE
("Light/Medium/Heavy Sentry" → tier I/II/III stays an inference: one wiki page uses it).
**Phase C (original plan), about 3 days.**
- Site fingerprint + pre-simulation, undock briefing and pre-mortem.
- Wave/trigger tracker, Smith's-rule target caller, crystal/mode calls, cap replay.

**Phase D: duels — first part built 2026-11-29** (`Tools/DuelTools.cs`, eve_duel): fit priors from
the pilot's own losses of the hull (else recent hull losses), engine both ways with each side's
damage mix and repairs, tackle/neut/speed; spoken after "Player." in a fight.
**Phase D leftovers built 2026-11-29 (#31)** (`Services/DuelModel.cs`): win chance P(win) with a
spread from a Monte Carlo over the candidate fits (own losses ×2, half weight per 90 days of
age), heat on/off per side, their skill multiplier from character age (0.85 / 0.95 / 1.0) and
hit-quality jitter; verdicts from P(win) (> 0.65 win, < 0.35 lose). Damage is applied at the
range the faster ship picks (turret tracking and falloff, missile explosion radius/velocity
against signature and speed; scram switches the MWD off, webs slow), with a note when one side
cannot apply at the other's range. Bait penalty from the corp's median gang on its recent kills,
other players already on you and corp mates in Local. Their weapon and top hit re-weight the
fits. Still open: the board computer's duel call passes none of the fight context yet (other
players on you, Local, their weapon and top hit) because FightState does not keep per-attacker
weapon and biggest hit.
**Phase D (original plan), about 2 days.**
- Fit priors from losses, duel verdict and race calls, bait detector.

**Phase E: trust and learning, about 2 days.**
- Prediction ledger, Trust page, debrief, loss autopsy with counterfactuals, proposed
  thresholds, Instructor mode.
