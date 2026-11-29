"use strict";
// EVE Board Computer: web control center. No framework, no build step; everything is built with
// DOM calls (never innerHTML with data), so nothing from ESI or chat can inject markup.

// ---------- helpers ----------
const $ = (sel, root = document) => root.querySelector(sel);
function h(tag, attrs, ...kids) {
  const el = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs || {})) {
    if (v == null || v === false) continue;
    if (k === "class") el.className = v;
    else if (k.startsWith("on")) el.addEventListener(k.slice(2), v);
    else if (k === "value") el.value = v;
    else if (k === "checked") el.checked = !!v;
    else el.setAttribute(k, v === true ? "" : v);
  }
  for (const kid of kids.flat(Infinity)) if (kid != null && kid !== false) el.append(kid instanceof Node ? kid : document.createTextNode(String(kid)));
  return el;
}
const human = k => String(k).replace(/_/g, " ").replace(/([a-z])([A-Z])/g, "$1 $2").replace(/^./, c => c.toUpperCase());
const fmtNum = n => Math.abs(n) >= 1e4 ? n.toLocaleString(undefined, { maximumFractionDigits: 0 }) : n.toLocaleString(undefined, { maximumFractionDigits: 2 });
function ago(t) {
  const s = (Date.now() - new Date(t).getTime()) / 1000;
  return s < 60 ? "now" : s < 3600 ? Math.floor(s / 60) + " min ago" : s < 86400 ? Math.floor(s / 3600) + " h ago" : new Date(t).toLocaleDateString();
}
function toast(text, bad) {
  const t = h("div", { class: "toast" + (bad ? " bad" : "") }, text);
  $("#toasts").append(t);
  setTimeout(() => t.remove(), bad ? 6000 : 3500);
}
const loading = (text = "Working…") => h("div", { class: "loading" }, h("span", { class: "spin" }), text);
/** Arguments after the page in the address, for links and bookmarks: #contracts?want=Confessor, #fight?mission=The%20Blockade&level=4. */
const hashArgs = () => new URLSearchParams(location.hash.split("?")[1] || "");

// ---------- API ----------
class Unauthorized extends Error {}
async function api(path, body) {
  const res = await fetch(path, body === undefined ? { credentials: "same-origin" } : {
    method: "POST", credentials: "same-origin", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body)
  });
  if (res.status === 401) throw new Unauthorized();
  const type = res.headers.get("content-type") || "";
  const data = type.includes("json") ? await res.json() : await res.text();
  if (!res.ok) throw new Error(data && data.error ? data.error : typeof data === "string" ? data : res.statusText);
  return data;
}
/** Run a board-computer tool; the answer is JSON or plain text. */
const tool = (name, args = {}, confirm = false) => api("/api/tool/" + name, { args, confirm });

// ---------- generic rendering of tool answers ----------
function render(v, depth = 0) {
  if (v == null) return h("span", { class: "dim" }, "—");
  if (typeof v === "string") {
    if (/^https?:\/\//.test(v)) return h("a", { href: v, target: "_blank", rel: "noopener" }, v.replace(/^https?:\/\//, "").slice(0, 60));
    return v.includes("\n") ? h("pre", { class: "text" }, v) : h("span", {}, v);
  }
  if (typeof v === "number") return h("span", { class: "num" }, fmtNum(v));
  if (typeof v === "boolean") return h("span", { class: v ? "good" : "dim" }, v ? "yes" : "no");
  if (Array.isArray(v)) {
    if (v.length === 0) return h("span", { class: "dim" }, "none");
    if (v.every(x => x == null || typeof x !== "object")) return h("div", { class: "chips" }, v.map(x => h("span", { class: "chip" }, x == null ? "—" : typeof x === "number" ? fmtNum(x) : String(x))));
    const flat = v.every(x => x && typeof x === "object" && !Array.isArray(x) && Object.values(x).every(y => y == null || typeof y !== "object"));
    const keys = flat ? [...new Set(v.flatMap(Object.keys))] : [];
    if (flat && keys.length <= 7 && window.innerWidth > 640) {
      return h("div", { class: "table-wrap" }, h("table", {},
        h("thead", {}, h("tr", {}, keys.map(k => h("th", {}, human(k))))),
        h("tbody", {}, v.map(row => h("tr", {}, keys.map(k => h("td", {}, render(row[k], depth + 1))))))));
    }
    return h("div", { class: "items" }, v.slice(0, 200).map(x => h("div", { class: "item" }, render(x, depth + 1))));
  }
  const entries = Object.entries(v).filter(([, x]) => x != null);
  return h("div", { class: "kv" }, entries.map(([k, x]) => {
    const nested = x && typeof x === "object" && (Array.isArray(x) ? x.some(y => y && typeof y === "object") || x.length > 12 : Object.keys(x).length > 0);
    if (nested && depth >= 1) return [h("div", { class: "k" }, human(k)), h("div", { class: "v" }, h("details", {}, h("summary", {}, Array.isArray(x) ? `${x.length} items` : "show"), render(x, depth + 1)))];
    return [h("div", { class: "k" }, human(k)), h("div", { class: "v" }, render(x, depth + 1))];
  }));
}
/** A card that runs a tool and renders the answer. */
function toolCard(title, name, args, opts = {}) {
  const body = h("div", {}, loading());
  const run = async () => {
    body.replaceChildren(loading());
    try {
      const data = await tool(name, args);
      body.replaceChildren(opts.view ? opts.view(data) : render(data));
      if (opts.cacheKey) sessionStorage.setItem(opts.cacheKey, JSON.stringify({ t: Date.now(), data }));
    } catch (e) { handle(e, body); }
  };
  const cached = opts.cacheKey && JSON.parse(sessionStorage.getItem(opts.cacheKey) || "null");
  if (cached && Date.now() - cached.t < (opts.maxAge || 300000)) body.replaceChildren(opts.view ? opts.view(cached.data) : render(cached.data));
  else run();
  return h("section", { class: "card" }, h("div", { class: "card-head" }, h("h2", {}, title), h("button", { class: "btn small", onclick: run }, "Refresh")), body);
}
function handle(e, into) {
  if (e instanceof Unauthorized) return showPair();
  const msg = h("p", { class: "bad" }, e.message || String(e));
  if (into) into.replaceChildren(msg); else toast(e.message || String(e), true);
}
/** A button that asks for a second tap before an in-game action. */
function confirmButton(label, action) {
  let armed = null;
  const b = h("button", { class: "btn small" }, label);
  const result = h("div", { "aria-live": "polite" });
  b.addEventListener("click", async () => {
    if (!armed) {
      result.replaceChildren();
      b.textContent = "Confirm";
      b.classList.add("primary");
      armed = setTimeout(() => { armed = null; b.textContent = label; b.classList.remove("primary"); }, 4000);
      return;
    }
    clearTimeout(armed); armed = null;
    b.disabled = true; b.textContent = "Sending…";
    try {
      const reply = await action();
      if (reply?.opened !== "contract") throw new Error("EVE did not acknowledge the request.");
      result.replaceChildren(h("span", { class: "good" }, "EVE accepted the request."));
    } catch (e) { handle(e, result); }
    b.disabled = false; b.textContent = label; b.classList.remove("primary");
  });
  return [b, result];
}

// ---------- live state ----------
const state = { status: null, statusListeners: new Set(), config: null, listeners: new Set(), fight: null, fightListeners: new Set() };
function alertEl(a, fresh) {
  const contracts = a.RuleId?.startsWith("contract.");
  const orders = a.Kind === "market" && !contracts;
  return h("div", { class: `alert p${a.Priority}${fresh ? " fresh" : ""}` },
    h("div", { class: "meta" }, h("span", {}, contracts ? "Contract watch" : human(a.Kind)), h("span", {}, ago(a.Time)),
      a.Priority >= 2 ? h("span", { class: "bad" }, "Urgent") : null),
    h("div", { class: "text" }, a.Text, " ",
      contracts ? h("a", { href: "#contracts" }, "Contracts") :
      orders ? h("a", { href: "#pilot?tab=orders" }, "Orders") :
      a.Url ? h("a", { href: a.Url, target: "_blank", rel: "noopener" }, a.Kind === "kill" ? "Killmail" : "Details") : null));
}
function setStatus(s) {
  state.status = s;
  $("#who").textContent = s.Character ? `${s.Character} · ${s.System || "?"}` : "No character";
  $("#dot").className = "dot " + (s.Online ? "on" : "off");
  state.statusListeners.forEach(fn => fn(s));
}
let events;
function connectEvents() {
  events?.close();
  events = new EventSource("/api/events");
  events.addEventListener("alert", ev => {
    const a = JSON.parse(ev.data);
    if (a.Priority >= 2) { toast(a.Text, true); navigator.vibrate?.([120, 60, 120]); }
    state.listeners.forEach(f => f(a));
  });
  events.addEventListener("status", ev => setStatus(JSON.parse(ev.data)));
  events.addEventListener("fight", ev => {
    const f = JSON.parse(ev.data);
    const starting = !state.fight || !state.fight.active;
    state.fight = f;
    state.fightListeners.forEach(fn => fn(f));
    // A fight starting pulls the Now to Fight
    if (starting && f.active && (location.hash || "#now") === "#now") location.hash = "#fight";
  });
  events.addEventListener("config", () => { state.config = null; });
  events.onerror = () => {
    $("#dot").className = "dot";
    state.statusListeners.forEach(fn => fn(null));
  };
}
async function refreshStatus() { setStatus(await api("/api/status")); }

// ---------- pages ----------
const pages = {};

pages.now = main => {
  const alerts = liveAlerts(300, [
    { title: "Urgent alerts", limit: 3, filter: a => a.Priority >= 2, history: true },
    { title: "Contract watch", limit: 2, filter: a => a.RuleId?.startsWith("contract."), hideEmpty: true }
  ]);
  const [urgent, watch] = alerts.cards;
  const notices = h("section", { class: "card", hidden: true });
  const drawStatus = s => {
    const items = [];
    if (s?.Setup) items.push(h("p", { class: "warn" }, s.Setup));
    if (!s?.Active) items.push(h("p", { class: "warn" }, "Start EVE Board Computer on the PC."));
    else if (!s.Enabled) items.push(h("p", { class: "warn" }, "Alerts paused. ", h("a", { href: "#settings" }, "Settings")));
    if (s && !s.Character) items.push(h("p", {}, "Log in from Characters on the PC."));
    notices.hidden = !items.length;
    notices.replaceChildren(h("h2", {}, "Board computer"), items);
  };
  drawStatus(state.status);
  state.statusListeners.add(drawStatus);
  main.dispose = () => { alerts.dispose(); state.statusListeners.delete(drawStatus); };
  main.append(h("h1", {}, "Now"), h("div", { class: "grid" }, urgent, notices,
    toolCard("Needs attention", "eve_briefing", {}, { cacheKey: "attention", view: briefingView }),
    watch));
};

function briefingView(d) {
  const items = [];
  const unavailable = d.unavailable || [];
  const training = d.training;
  const link = (name, href) => h("a", { href }, name);
  if (d.market?.undercut_or_outbid) items.push([`${d.market.undercut_or_outbid} undercut or outbid · `, link("Orders", "#pilot?tab=orders")]);
  if (training && !unavailable.some(s => s.startsWith("queue:"))) {
    if (!training.queue_length) items.push(["Skill queue empty · ", link("Skills", "#pilot?tab=skills")]);
    else if (training.paused) items.push([`Skill queue paused${d.clone === "Alpha" ? " (Alpha)" : ""} · `, link("Skills", "#pilot?tab=skills")]);
    else if (training.queue_ends && new Date(training.queue_ends) - Date.now() < 86400000)
      items.push([`Skill queue ends ${new Date(training.queue_ends).toLocaleString()} · `, link("Skills", "#pilot?tab=skills")]);
  }
  if (training?.unallocated_sp) items.push([`${fmtNum(training.unallocated_sp)} unallocated SP · `, link("Skills", "#pilot?tab=skills")]);
  if (d.industry?.ready) items.push([`${d.industry.ready} jobs ready · `, link("Industry", "#pilot?tab=industry")]);
  if (d.contracts?.assigned_to_you) items.push(`${d.contracts.assigned_to_you} assigned contracts waiting in EVE`);
  if (d.important_notifications?.length) items.push([`Notifications · ${d.important_notifications.map(human).join(", ")} · `, link("Alerts", "#alerts?kind=notification")]);
  return h("div", {},
    items.length ? h("ul", { class: "briefing" }, items.map(item => h("li", {}, item)))
      : h("div", { class: "empty" }, unavailable.length ? "Briefing incomplete" : "Nothing pending"),
    unavailable.length ? h("details", {}, h("summary", {}, "Unavailable"), h("ul", {}, unavailable.map(s => h("li", { class: "warn" }, s)))) : null);
}

function liveAlerts(count, views) {
  let items = [], disposed = false, loaded = false;
  const error = h("div", {});
  const cards = views.map(({ title, limit, filter, history, hideEmpty }) => {
    const list = h("div", { class: "alerts" }, loading());
    const card = h("section", { class: "card", hidden: hideEmpty }, h("div", { class: "card-head" }, h("h2", {}, title),
      history ? h("a", { href: "#alerts", class: "btn small" }, "History") : null), list);
    return {
      card,
      draw(fresh) {
        const shown = items.filter(filter).slice(-limit).reverse();
        list.replaceChildren(...(shown.length ? shown.map(a => alertEl(a, a === fresh))
          : [loaded ? h("div", { class: "empty" }, "No alerts") : loading()]));
        card.hidden = !!hideEmpty && !shown.length;
      }
    };
  });
  cards[0].card.append(error);
  const fill = fresh => cards.forEach(view => view.draw(fresh));
  const on = a => {
    items.push(a);
    if (items.length > count) items.shift();
    fill(a);
  };
  state.listeners.add(on);
  api("/api/alerts?count=" + count).then(history => {
    if (disposed) return;
    const received = new Set(items.map(a => JSON.stringify(a)));
    items = history.filter(a => !received.has(JSON.stringify(a))).concat(items).slice(-count);
    loaded = true;
    fill();
  }).catch(e => {
    if (disposed) return;
    loaded = true;
    fill();
    handle(e, error);
  });
  return {
    cards: cards.map(view => view.card),
    refreshFilter: () => fill(),
    dispose: () => { disposed = true; state.listeners.delete(on); }
  };
}

// ---------- fight ----------
const VERDICT = {
  idle: ["QUIET", "v-idle"], holding: ["HOLDING", "v-hold"], thinning: ["LOSING · PLAN EXIT", "v-thin"],
  leave: ["WARP OUT NOW", "v-leave"], tackled: ["TACKLED", "v-tackle"]
};
function band(label, b) {
  if (!b || b.mid == null) return h("div", { class: "layer" }, h("span", { class: "lname" }, label), h("span", { class: "dim" }, "unknown"));
  const low = b.low ?? 0, high = b.high ?? low, mid = b.mid ?? low;
  return h("div", { class: "layer" },
    h("span", { class: "lname" }, label),
    h("div", { class: "bar" },
      h("div", { class: "fill-band", style: `left:${low}%;width:${Math.max(1, high - low)}%` }),
      h("div", { class: "fill", style: `width:${low}%` }),
      h("div", { class: "mid", style: `left:${mid}%` })),
    h("span", { class: "num pct" }, high - low >= 10 ? `${low}–${high}%` : `${mid}%`));
}
pages.fight = async main => {
  const verdict = h("div", {}, loading());
  const tank = h("div", {});
  const mission = h("section", { class: "card", hidden: true });
  const attackers = h("section", { class: "card", hidden: true });
  const rationale = h("div", {});
  const details = h("details", { hidden: true }, h("summary", {}, "Combat details"), rationale);
  const errors = h("div", { "aria-live": "polite" });
  let wasActive, liveVersion = 0, snapshotRequest = 0;
  const update = f => {
    if (current !== main) return;
    state.fight = f;
    if (f.active && !wasActive) planner.open = false;
    else if (wasActive == null) planner.open = true;
    wasActive = f.active;

    const [label, cls] = VERDICT[f.verdict] || VERDICT.idle;
    // A leave or tackle warning takes precedence over the PvP colour.
    const player = (f.attackers || []).some(a => a.Player) && !["leave", "tackled"].includes(f.verdict);
    verdict.replaceChildren(h("section", { class: `card verdict ${player ? "v-player" : cls}` },
      h("div", { class: "vlabel" }, f.active ? label : "NO FIGHT"),
      h("div", { class: "vsub" }, f.ship || "Ship unknown",
        f.time_to_hull_s == null ? "" : f.time_to_hull_s < 1 ? " · Tank gone" : ` · Tank ~${f.time_to_hull_s}s · Exit ~${f.exit_s}s`),
      f.tackle?.length ? h("div", { class: "chips tackle" }, f.tackle.map(t =>
        h("span", { class: "chip " + (t.Kind === "scram" || t.Kind === "point" ? "bad" : "warn") },
          `${t.Kind.toUpperCase()} · ${t.Source}`))) : null));

    tank.replaceChildren(
      h("div", { class: "card-head" }, h("h2", {}, "Tank estimate"),
        f.hp ? h("span", { class: "dim small" }, f.hp.source, f.hp.since_s == null ? "" : ` · ${f.hp.since_s}s ago`) : null),
      f.hp ? [band("Shield", f.hp.shield), band("Armor", f.hp.armor), band("Hull", f.hp.hull)]
        : h("p", { class: "dim" }, "Ship fit unavailable"),
      h("div", { class: "chips" },
        h("span", { class: "chip bad" }, `In ${f.incoming_dps} DPS`),
        h("span", { class: "chip good" }, `Repairs ${f.repairs_per_s == null ? "—" : f.repairs_per_s + "/s"}`),
        h("span", { class: "chip" }, `Out ${f.outgoing_dps} DPS`),
        f.capacitor ? h("span", { class: "chip " + (f.capacitor.empty_in_s != null && f.capacitor.empty_in_s < 45 ? "bad" : "") },
          `Cap ${f.capacitor.pct}%${f.capacitor.empty_in_s == null ? "" : ` · empty in ${f.capacitor.empty_in_s}s`}`) : null));
    repOn.setAttribute("aria-pressed", f.repairer === "on");
    repOff.setAttribute("aria-pressed", f.repairer === "off");

    mission.hidden = !f.mission;
    mission.replaceChildren(f.mission ? h("h2", {}, "Tracked mission") : "", f.mission?.title || "",
      f.mission?.next_wave ? h("div", { class: "dim" }, `Next wave · ${f.mission.next_wave}`) : "");

    attackers.hidden = !f.active && !f.attackers?.length;
    attackers.replaceChildren(h("h2", {}, "Attackers"),
      f.attackers?.length ? h("div", { class: "items" }, f.attackers.map(a => h("div", { class: "item row" },
        h("span", { class: a.Player ? "warn" : "" }, a.Player ? `${a.Name} (${a.Ship})` : a.Label || a.Name),
        a.Ewar ? h("span", { class: "chip warn" }, a.Ewar) : null,
        a.Name === f.target ? h("span", { class: "chip good" }, "Target") : null,
        h("span", { class: "spacer" }),
        h("span", { class: "num dim" }, `${fmtNum(a.Damage)} dmg`)))) : h("div", { class: "empty" }, "No attackers"),
      f.hit_quality ? h("p", { class: "dim" }, `Shots · ${f.hit_quality.weak_pct}% weak · ${f.hit_quality.miss_pct}% missed`) : null,
      f.kill_order?.length ? h("div", {}, h("div", { class: "section-title" }, "Kill order"),
        h("ol", { class: "order" }, f.kill_order.map(o => h("li", {}, h("strong", {}, o.name), h("span", { class: "dim" }, ` — ${o.reason}`))))) : null,
      f.kills?.length ? h("p", { class: "dim small" }, "Kills · " + f.kills.map(k => `${k.count}× ${k.name}`).join(", ")) : null);
    details.hidden = !f.why && f.log_delay_s == null;
    rationale.replaceChildren(...[
      f.why ? h("p", {}, f.why) : null,
      f.log_delay_s != null ? h("p", { class: "dim small" }, `Estimated combat log delay · ${f.log_delay_s.toFixed(1)} s`) : null
    ].filter(Boolean));
  };
  const refresh = async () => {
    const request = ++snapshotRequest, version = liveVersion;
    const f = await api("/api/fight");
    if (request === snapshotRequest && version === liveVersion) update(f);
  };
  const setTank = async (path, args) => {
    errors.replaceChildren();
    try {
      const f = await api(path, args);
      ++snapshotRequest;
      update(f);
    } catch (e) { if (current === main) handle(e, errors); }
  };
  const pad = h("div", { class: "pad" }, [10, 20, 30, 40, 50, 60, 70, 80, 90, 100].map(p =>
    h("button", { class: "btn", "aria-label": `Set armor to ${p}%`, onclick: () => setTank("/api/fight/anchor", { layer: "armor", pct: p }) }, `${p}%`)));
  const repOn = h("button", { class: "btn small", onclick: () => setTank("/api/fight/repairer", { on: true }) }, "Repairer on");
  const repOff = h("button", { class: "btn small", onclick: () => setTank("/api/fight/repairer", { on: false }) }, "Repairer off");
  const controls = h("details", {}, h("summary", {}, "Set armor or repairer"), pad, h("div", { class: "row fight-repair" }, repOn, repOff), errors);
  const planner = missionCard(hashArgs(), refresh);
  main.append(h("h1", {}, "Fight"), h("div", { class: "grid" }, verdict,
    h("section", { class: "card fight-tank" }, tank, controls), mission, attackers, details, planner));
  const on = f => { ++liveVersion; update(f); };
  state.fightListeners.add(on);
  main.dispose = () => state.fightListeners.delete(on);
  // A previous visit may have left an old fight in memory, particularly with the stream disconnected.
  try { await refresh(); }
  catch (e) { if (current === main && !liveVersion) handle(e, verdict); }
};

/** A mission link fills the form. Tracking changes only on submit or Clear. */
function missionCard(args, refresh) {
  const name = h("input", { placeholder: "Mission name", "aria-label": "Mission name", required: true });
  const level = h("select", { "aria-label": "Mission level" }, [1, 2, 3, 4, 5].map(l => h("option", { value: l, selected: l === 4 }, `Level ${l}`)));
  const faction = h("input", { placeholder: "Faction (optional)", "aria-label": "Faction" });
  const out = h("div", {});
  const show = plan => {
    if (plan.error) return out.replaceChildren(h("p", { class: "bad" }, plan.error));
    out.replaceChildren(
      h("p", {}, h("strong", {}, plan.mission), " · ", h("a", { href: plan.source, target: "_blank", rel: "noopener" }, "EVE University"),
        plan.blitz ? h("span", { class: "dim" }, ` · blitz: ${plan.blitz}`) : null),
      h("p", { class: "dim" }, `Fit estimate · ${fmtNum(plan.your_fit.ehp_vs_this_mission)} EHP · ${plan.your_fit.repairs_ehp_per_s} repairs/s · ${plan.your_fit.dps} DPS`),
      h("p", { class: "warn" }, plan.most_likely_trouble),
      h("div", { class: "items" }, plan.waves.map(w => h("div", { class: "item" },
        h("div", { class: "row" }, h("strong", {}, [w.pocket, w.wave].filter(Boolean).join(" · ")), h("span", { class: "spacer" }),
          h("span", { class: w.verdict.startsWith("dangerous") ? "bad" : w.verdict.startsWith("tight") ? "warn" : "good" }, w.verdict)),
        h("div", { class: "dim small" }, `In ~${w.incoming_dps_paper} DPS · Tank ${w.tank_lasts_s == null ? "holds" : `~${w.tank_lasts_s}s`} · Clear ${w.clear_s == null ? "unknown" : `~${w.clear_s}s`}`),
        h("div", { class: "small" }, w.npcs.join(", ")),
        w.trigger ? h("div", { class: "warn small" }, `Trigger · ${w.trigger}`) : null,
        w.ewar?.length ? h("div", { class: "warn small" }, "EWAR: " + w.ewar.join("; ")) : null,
        w.kill_order?.length ? h("div", { class: "small" }, "Kill order: " + w.kill_order.join(" → ")) : null))),
      h("p", { class: "dim small" }, plan.note));
  };
  const plan = async () => {
    const mission = name.value.trim();
    if (!mission) return handle(new Error("Enter a mission name."), errors);
    out.replaceChildren(loading("Planning mission…"));
    await changeTracking(async () => show(await api("/api/mission", { name: mission, level: +level.value, faction: faction.value.trim() || null })));
  };
  const changeTracking = async action => {
    track.disabled = clear.disabled = true;
    errors.replaceChildren();
    try { await action(); await refresh(); }
    catch (e) { out.querySelector(".loading")?.remove(); handle(e, errors); }
    finally { track.disabled = clear.disabled = false; }
  };
  if (args?.get("mission")) {
    name.value = args.get("mission");
    if (["1", "2", "3", "4", "5"].includes(args.get("level"))) level.value = args.get("level");
    faction.value = args.get("faction") || "";
  }
  const errors = h("div", { "aria-live": "polite" });
  const track = h("button", { class: "btn primary" }, "Track mission");
  const clear = h("button", { class: "btn small", type: "button", onclick: () => changeTracking(async () => {
    await api("/api/mission/clear", {});
    out.replaceChildren();
    toast("Tracking cleared.");
  }) }, "Clear tracking");
  return h("details", { class: "card mission-planner" }, h("summary", {}, "Mission planner"),
    h("form", { class: "row", onsubmit: e => { e.preventDefault(); plan(); } }, name, level, faction, track, clear),
    errors, out);
}

pages.alerts = async main => {
  const kinds = ["all", "combat", "kill", "intel", "system", "market", "skills", "industry", "notification", "planets", "session", "briefing", "debrief", "status"];
  const requested = hashArgs().get("kind");
  let kind = kinds.includes(requested) ? requested : "all", minP = 0;
  const box = liveAlerts(300, [{ title: "History", limit: 300,
    filter: a => (kind === "all" || a.Kind === kind) && a.Priority >= minP }]);
  const tabs = h("div", { class: "tabs" }, kinds.map(k => h("button", { class: "btn small" + (k === kind ? " active" : ""), onclick: e => { kind = k; [...tabs.children].forEach(b => b.classList.toggle("active", b === e.target)); box.refreshFilter(); } }, human(k))));
  const pr = h("select", { "aria-label": "Priority", onchange: () => { minP = +pr.value; box.refreshFilter(); } }, h("option", { value: 0 }, "All priorities"), h("option", { value: 1 }, "Notable and urgent"), h("option", { value: 2 }, "Urgent only"));
  main.append(h("h1", {}, "Alerts"), tabs, h("div", { class: "row", style: "margin-bottom:10px" }, pr), ...box.cards);
  main.dispose = box.dispose;
};

pages.intel = async main => {
  const paste = h("textarea", { placeholder: "Paste Local pilot names or a d-scan", "aria-label": "Local or d-scan" });
  const out = h("div", {});
  const run = async () => {
    const text = paste.value.trim();
    if (!text) return;
    const dscan = text.split("\n").some(l => l.includes("\t") && /\b(km|AU|m)\b|-$/.test(l));
    out.replaceChildren(loading());
    try { out.replaceChildren(render(dscan ? await tool("eve_dscan", { scan: text }) : await tool("eve_intel_pilots", { pilots: text }))); }
    catch (e) { handle(e, out); }
  };
  const from = h("input", { placeholder: "Origin system", "aria-label": "Origin system", required: true }), to = h("input", { placeholder: "Destination system", "aria-label": "Destination system", required: true });
  const route = h("div", {});
  // Live threats first: on a phone they are what matters at a glance; the paste and route tools below
  main.append(h("h1", {}, "Intel"),
    threatsCard(),
    h("div", { class: "grid two", style: "margin-top:12px" },
      h("section", { class: "card" }, h("h2", {}, "Local or d-scan"), paste, h("div", { class: "row", style: "margin-top:8px" },
        h("button", { class: "btn", onclick: async () => { try { paste.value = await navigator.clipboard.readText(); } catch { toast("Clipboard unavailable. Paste into the field.", true); } } }, "Paste"),
        h("span", { class: "spacer" }), h("button", { class: "btn primary", onclick: run }, "Analyse")), out),
      h("section", { class: "card" }, h("h2", {}, "Route check"),
        h("form", { class: "row", onsubmit: async e => {
          e.preventDefault(); route.replaceChildren(loading("Checking the route…"));
          try { route.replaceChildren(render(await tool("eve_route_danger", { origin: from.value, destination: to.value }))); } catch (er) { handle(er, route); }
        } }, from, to, h("button", { class: "btn primary" }, "Check")), route)),
    h("div", { style: "margin-top:12px" }, toolCard("Nearby activity", "eve_hot_systems", {}, { cacheKey: "hot", maxAge: 120000 })));
};

/** Camps and roaming gangs near you, from the live killfeed (refreshes every 30 s). */
function threatsCard() {
  const body = h("div", {}, loading());
  const draw = t => {
    const items = [];
    for (const c of t.camps) items.push(h("div", { class: "item" },
      h("div", { class: "row" }, h("strong", { class: c.verdict === "avoid" ? "bad" : "warn" }, c.verdict === "avoid" ? "CAMP" : "POSSIBLE CAMP"),
        h("span", {}, `${c.gate} in ${c.system}`), h("span", { class: "spacer" }), h("span", { class: "dim" }, `${c.jumps} jumps · ${c.minutes_ago} min ago`)),
      h("div", { class: "dim" }, `${c.kills} kills${c.pods ? `, ${c.pods} pods` : ""}, ${c.pilots} pilots${c.ships.length ? " · " + c.ships.join(", ") : ""} · Camp estimate ${Math.round(c.probability * 100)}%`),
      c.why ? h("details", {}, h("summary", {}, "Evidence"), c.why) : null));
    for (const g of t.gangs) items.push(h("div", { class: "item" },
      h("div", { class: "row" }, h("strong", { class: g.closing ? "bad" : "warn" }, g.closing ? "CLOSING" : "GANG"),
        h("span", {}, `${g.pilots} pilots · ${g.ships.join(", ") || "ships unknown"}`), h("span", { class: "spacer" }),
        h("span", { class: "dim" }, `${g.jumps} jumps · ETA ${g.earliest_arrival_min < 1 ? "<1" : Math.ceil(g.earliest_arrival_min)} min`)),
      h("div", { class: "dim small" }, `Trail: ${g.trail.join(" → ")} · last kill ${g.minutes_ago} min ago`)));
    body.replaceChildren(...(items.length ? items : [h("div", { class: "empty" }, "No nearby camps or gangs")]));
  };
  const refresh = () => api("/api/threats").then(draw).catch(e => handle(e, body));
  refresh();
  const timer = setInterval(() => { if (!document.body.contains(body)) clearInterval(timer); else refresh(); }, 30000);
  return h("section", { class: "card" }, h("div", { class: "card-head" }, h("h2", {}, "Nearby threats"), h("button", { class: "btn small", onclick: refresh }, "Refresh")), body);
}

pages.contracts = async main => {
  const cfg = await getConfig();
  const watch = h("input", { value: cfg.ContractWatch || "", placeholder: "Confessor, Imperial Navy Heat Sink" });
  const disc = h("input", { type: "number", min: 0, max: 90, value: cfg.ContractMinDiscount });
  const watchJumps = h("input", { type: "number", min: 0, max: 30, value: cfg.ContractJumps });
  const maxPrice = h("input", { type: "number", min: 0, value: cfg.ContractMaxPrice });
  const saveMsg = h("div", { "aria-live": "polite" });
  const want = h("input", { placeholder: "Ship or item (optional)", "aria-label": "Ship or item" });
  const jumps = h("input", { type: "number", min: 0, max: 30, value: 10 });
  const out = h("div", { class: "items" });
  const search = async () => {
    out.replaceChildren(loading("Searching contracts…"));
    try { showDeals(out, await tool("eve_contract_deals", { want: want.value, jumps: jumps.value })); } catch (e) { handle(e, out); }
  };
  main.append(h("h1", {}, "Contracts"),
    h("div", { class: "grid two" },
      h("section", { class: "card" }, h("h2", {}, "Search"),
        h("form", { class: "row", onsubmit: e => { e.preventDefault(); search(); } },
          want, h("label", { class: "field", style: "max-width:110px" }, "Jumps", jumps), h("button", { class: "btn primary" }, "Search"))),
      h("section", { class: "card" }, h("h2", {}, "Contract watch"),
        h("form", { class: "row", onsubmit: async e => {
          e.preventDefault();
          try {
            await saveConfig({ ContractWatch: watch.value.trim() || null, ContractMinDiscount: +disc.value,
              ContractJumps: +watchJumps.value, ContractMaxPrice: maxPrice.value ? +maxPrice.value : null });
            saveMsg.replaceChildren(h("span", { class: "good" }, "Watch saved."));
          } catch (err) { handle(err, saveMsg); }
        } }, h("label", { class: "field", style: "width:100%" }, "Ships or items", watch),
          h("label", { class: "field" }, "% below parts", disc),
          h("label", { class: "field" }, "Jumps", watchJumps),
          h("label", { class: "field" }, "Or price at most (ISK)", maxPrice),
          h("button", { class: "btn" }, "Save watch")), saveMsg)),
    h("div", { style: "margin-top:12px" }, out));
  // #contracts?want=Confessor&jumps=5 searches at once (want= alone: the best deals)
  const args = hashArgs();
  if (args.has("want")) {
    want.value = args.get("want");
    if (args.get("jumps")) jumps.value = args.get("jumps");
    search();
  }
};
function showDeals(out, data) {
  if (typeof data === "string") return out.replaceChildren(h("p", { class: "bad" }, data));
  const head = h("details", {}, h("summary", {}, "Coverage and valuation"),
    h("p", {}, [data.from, data.coverage].filter(Boolean).join(" · ")),
    data.prices ? h("p", {}, data.prices) : null,
    data.notes?.map(note => h("p", { class: "warn" }, note)));
  if (!data.results.length) return out.replaceChildren(head, h("div", { class: "empty" }, "No matching contracts"));
  out.replaceChildren(head, ...data.results.map(d => {
    const good = d.discount_pct != null && d.discount_pct >= 0;
    const [open, result] = confirmButton("Open in EVE", () => tool("eve_open_window", { window: "contract", target: String(d.contract_id) }, true));
    return h("section", { class: "card deal" },
      h("div", { class: "row" }, h("span", { class: "price" }, d.price), h("span", { class: "value " + (good ? "good" : "bad") }, d.verdict), h("span", { class: "spacer" }), open),
      result,
      h("div", { class: "dim" }, `${d.where}${d.jumps != null ? ` · ${d.jumps} jumps` : ""} · ${d.security} sec · parts ${d.parts_value}`),
      d.title ? h("div", {}, `“${d.title}”`) : null,
      h("ul", {}, d.contains.map(c => h("li", {}, c)), d.more_lines ? h("li", { class: "dim" }, `+${d.more_lines} more`) : null),
      d.instant_resale ? h("div", { class: "good" }, "Resale: " + d.instant_resale) : null,
      d.warnings ? h("ul", { class: "warns" }, d.warnings.map(w => h("li", {}, w))) : null,
      h("div", { class: "dim", style: "font-size:.8rem" }, `Contract ${d.contract_id} · expires ${d.expires}`));
  }));
}

pages.pilot = async main => {
  const tabs = [
    ["Overview", "eve_me_overview"], ["Skills", "eve_me_skills"], ["Wallet", "eve_me_wallet"], ["Orders", "eve_me_orders"],
    ["Industry", "eve_me_industry"], ["Planets", "eve_me_planets"], ["Ships", "eve_me_ships"], ["Opportunities", "eve_opportunities"], ["History", "eve_history"]
  ];
  const holder = h("div", {});
  const bar = h("div", { class: "tabs" });
  const open = i => {
    [...bar.children].forEach((b, j) => b.classList.toggle("active", i === j));
    holder.replaceChildren(toolCard(tabs[i][0], tabs[i][1], {}, { cacheKey: "pilot-" + tabs[i][1] }));
  };
  tabs.forEach(([label], i) => bar.append(h("button", { class: "btn small", onclick: () => open(i) }, label)));
  main.append(h("h1", {}, "Pilot"), bar, holder);
  const tab = hashArgs().get("tab");
  open(Math.max(0, tabs.findIndex(([label]) => label.toLowerCase() === tab)));
};

// ---------- settings ----------
async function getConfig() { return state.config ??= await api("/api/config"); }
async function saveConfig(patch) { state.config = await api("/api/config", patch); return state.config; }
function sw(cfg, key, label) {
  const input = h("input", { type: "checkbox", checked: cfg[key], onchange: async () => { try { await saveConfig({ [key]: input.checked }); toast(`${label}: ${input.checked ? "on" : "off"}`); } catch (e) { handle(e); } } });
  return h("label", { class: "switch" }, h("span", {}, label), h("span", { class: "toggle" }, input, h("span", {})));
}
function field(cfg, key, label, opts = {}) {
  const input = h("input", { type: opts.type || "text", value: Array.isArray(cfg[key]) ? cfg[key].join(", ") : cfg[key] ?? "",
    min: opts.min, max: opts.max });
  input.addEventListener("change", async () => {
    let v = input.value;
    if (opts.list) v = v.split(",").map(x => x.trim()).filter(Boolean);
    else if (opts.type === "number") v = v === "" ? null : +v;
    try { await saveConfig({ [key]: v }); toast(`${label} saved.`); } catch (e) { handle(e); }
  });
  return h("label", { class: "field" }, label, input);
}
pages.settings = async main => {
  const c = await getConfig();
  const web = c._web || {};
  const labels = { combat: "Combat", kill: "Nearby kills", intel: "Intel", system: "Jumps", notification: "Notifications",
    session: "Sessions", debrief: "Debriefs", briefing: "Undock", skills: "Skills", industry: "Industry",
    market: "Market", planets: "Planets", status: "Status" };
  const ev = h("div", { class: "settings-fields" }, (web.events || []).map(e => {
    const s = h("select", { onchange: async () => {
      try { await saveConfig({ _events: { [e.kind]: s.value } }); toast("Alert saved."); }
      catch (err) { handle(err); }
    } }, e.mode === "silent" ? h("option", { value: "silent", selected: true, disabled: true }, "Silent (PC)") : null,
    (web.modes || []).map(m => h("option", { value: m, selected: m === e.mode }, human(m))));
    return h("label", { class: "field" }, labels[e.kind] || e.label, s);
  }));
  main.append(h("h1", {}, "Settings"),
    h("div", { class: "grid two" },
      h("section", { class: "card" }, h("h2", {}, "Monitoring"),
        sw(c, "Enabled", "Enable alerts"), sw(c, "Killfeed", "Nearby kills"), sw(c, "ChatIntel", "Intel chat"),
        sw(c, "CombatAlerts", "Combat alerts"), sw(c, "SystemReports", "Jump reports"),
        sw(c, "Watchers", "Character activity"), sw(c, "DangerBaseline", "Historical danger"),
        h("div", { class: "grid two settings-fields" },
          field(c, "Radius", "Watch radius (jumps)", { type: "number", min: 0, max: 30 }),
          field(c, "IntelChannels", "Intel channels (comma-separated)", { list: true }))),
      h("section", { class: "card" }, h("h2", {}, "Alert types"), ev),
      h("section", { class: "card" }, h("h2", {}, "Delivery"),
        sw(c, "Notifications", "Urgent Windows notifications"),
        h("div", { class: "kv settings-fields" }, h("div", { class: "k" }, "Phone push"), h("div", { class: "v" }, web.push || "Off")),
        field(c, "PushIdleMinutes", "Push after PC idle (min)", { type: "number", min: 0, max: 120 })),
      h("section", { class: "card" }, h("h2", {}, "Phone"),
        h("div", { class: "kv" }, (web.addresses || []).map(a => [h("div", { class: "k" }, human(a.kind)), h("div", { class: "v" }, a.url)])),
        web.problem ? h("p", { class: "bad" }, web.problem) : null)));
};

pages.tools = async main => {
  const list = await api("/api/tools");
  const search = h("input", { placeholder: "Search tools" });
  const names = h("div", { class: "tool-list" });
  const panel = h("section", { class: "card" }, h("div", { class: "empty" }, "Pick a tool."));
  const fill = () => {
    const q = search.value.toLowerCase();
    names.replaceChildren(...list.filter(t => !q || t.Name.includes(q) || t.Description.toLowerCase().includes(q))
      .map(t => h("button", { class: "btn small", onclick: () => openTool(t) }, t.Name.replace(/^eve_/, ""), t.Action ? " ⚑" : "")));
  };
  const openTool = t => {
    const inputs = {};
    const out = h("div", { style: "margin-top:12px" });
    const form = h("form", { class: "grid two", onsubmit: async e => {
      e.preventDefault();
      const args = {};
      for (const [k, el] of Object.entries(inputs)) if (el.type === "checkbox" ? el.dataset.touched : el.value !== "") args[k] = el.type === "checkbox" ? el.checked : el.value;
      out.replaceChildren(loading());
      try { out.replaceChildren(render(await tool(t.Name, args, t.Action))); } catch (er) { handle(er, out); }
    } }, t.Params.map(p => {
      const el = p.Type === "boolean"
        ? h("input", { type: "checkbox", checked: p.Default === true, onchange: e => { e.target.dataset.touched = "1"; } })
        : p.Description && p.Description.length > 90 && p.Type === "string" ? h("textarea", { placeholder: p.Default ?? "" }) : h("input", { placeholder: p.Default != null ? String(p.Default) : "", required: p.Required });
      inputs[p.Name] = el;
      return h("label", { class: "field" }, `${human(p.Name)}${p.Required ? " *" : ""}`, el, p.Description ? h("small", { class: "dim" }, p.Description) : null);
    }), h("div", { class: "row" }, h("button", { class: "btn primary" }, t.Action ? "Run (changes something in game)" : "Run")));
    panel.replaceChildren(h("h2", {}, t.Name), h("p", { class: "dim" }, t.Description), form, out);
  };
  search.addEventListener("input", fill);
  fill();
  main.append(h("h1", {}, "Tools"), h("p", { class: "dim" }, "Everything Claude can use, run directly. ⚑ = changes something in game (asks to confirm)."),
    h("div", { class: "grid two" }, h("section", { class: "card" }, search, h("div", { style: "margin-top:8px" }, names)), panel));
};

// ---------- pairing and routing ----------
function showPair() {
  current?.dispose?.();
  current = null;
  events?.close();
  $("#nav").style.display = "none";
  const main = $("#main");
  main.replaceChildren($("#pair-tpl").content.cloneNode(true));
  const pairWith = async code => {
    try { await api("/api/pair", { code }); location.hash = "#now"; $("#nav").style.display = ""; start(); }
    catch (e) { $("#pair-msg").textContent = e instanceof Unauthorized ? "Invalid or expired pairing code." : e.message; }
  };
  $("#pair-form").addEventListener("submit", e => { e.preventDefault(); pairWith($("#pair-code").value); });
}

let current = null;
async function route() {
  const name = (location.hash || "#now").slice(1).split("?")[0];
  const page = Object.hasOwn(pages, name) ? name : "now";
  document.querySelectorAll(".nav a").forEach(a => a.classList.toggle("active", a.dataset.page === page));
  current?.dispose?.();
  const main = h("div", {});
  current = main;
  $("#main").replaceChildren(main);
  window.scrollTo(0, 0);
  try { await pages[page](main); } catch (e) { handle(e, main); }
}

let started = false;
async function start() {
  // A QR code from the tray carries the pairing code in the address (#pair=…): use it once, then forget it
  const m = location.hash.match(/pair=([\w-]+)/);
  if (m) {
    const rest = location.hash.replace(/[#&]?pair=[\w-]+/, "").replace(/^#?&?/, "");
    history.replaceState(null, "", location.pathname + location.search + "#" + (rest || "now"));
    try { await api("/api/pair", { code: m[1] }); } catch { /* falls through to the pairing screen */ }
  }
  try { await refreshStatus(); }
  catch (e) { if (e instanceof Unauthorized) return showPair(); }
  if (!new URLSearchParams(location.search).has("nolive")) connectEvents(); // ?nolive: snapshots without the live stream
  if (!started) window.addEventListener("hashchange", route);
  started = true;
  route();
}

start();
