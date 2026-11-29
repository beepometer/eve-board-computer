"use strict";

const $ = (selector, root = document) => root.querySelector(selector);

function h(tag, attrs = {}, ...children) {
  const el = document.createElement(tag);
  for (const [key, value] of Object.entries(attrs)) {
    if (value != null && value !== false) el.setAttribute(key, value === true ? "" : value);
  }
  for (const child of children.flat(Infinity))
    if (child != null && child !== false) el.append(child instanceof Node ? child : document.createTextNode(String(child)));
  return el;
}

const row = (title, meta, detail) => h("div", { class: "item" },
  h("div", { class: "row" }, h("strong", {}, title), meta), detail);
const muted = text => h("p", { class: "dim" }, text);
const badge = (text, tone) => h("span", { class: `badge ${tone || ""}` }, text);
const section = (title, ...children) => h("section", { class: "card" }, h("h2", {}, title), children);
const plural = (n, unit) => `${n} ${unit}${n === 1 ? "" : "s"}`;
const clock = new Intl.DateTimeFormat(undefined, { timeZone: "UTC", hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
const date = new Intl.DateTimeFormat(undefined, { timeZone: "UTC", month: "short", day: "numeric" });
const isk = new Intl.NumberFormat(undefined, { notation: "compact", maximumFractionDigits: 1 });
const orderIsk = new Intl.NumberFormat(undefined, { maximumFractionDigits: 2 });
const titleCase = text => text ? text[0].toUpperCase() + text.slice(1) : "";

function time(at, includeDate = false) {
  if (!at) return null;
  const value = new Date(at);
  return h("time", { datetime: at, class: "time" }, (includeDate ? date.format(value) + " · " : "") + clock.format(value) + " UTC");
}

function age(at, now = Date.now()) {
  const seconds = Math.max(0, Math.floor((now - Date.parse(at)) / 1000));
  if (seconds < 60) return `${seconds}s ago`;
  if (seconds < 3600) return `${Math.floor(seconds / 60)}m ago`;
  return `${Math.floor(seconds / 3600)}h ago`;
}

function details(key, label, ...children) {
  return h("details", { "data-key": key }, h("summary", {}, label), h("div", { class: "expanded" }, children));
}

class Unauthorized extends Error {}
async function api(path, body) {
  const response = await fetch(path, body === undefined ? { cache: "no-store" } : {
    method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body)
  });
  if (response.status === 401) throw new Unauthorized();
  if (!response.ok) throw new Error("Request failed");
  if (response.status !== 204) return response.json();
}

const views = { now: drawNow, intel: drawIntel, inbox: drawInbox };
let activeView;
let status;
let statusReceived;
let events;
let pairing = false;
let previousPanel;

function pilotRequest(path) {
  return status?.CharacterId == null ? path : `${path}?characterId=${status.CharacterId}`;
}

function setConnection(label, tone) {
  const connection = $("#connection");
  connection.hidden = false;
  connection.className = `connection ${tone || ""}`;
  const name = $("#connection-label");
  if (name.textContent !== label) name.textContent = label;
}

function acceptStatus(next) {
  const pilotChanged = status?.CharacterId !== next.CharacterId;
  const contextChanged = pilotChanged || status?.System !== next.System
    || status?.Enabled !== next.Enabled || status?.Gate !== next.Gate;
  status = next;
  statusReceived = performance.now();
  setConnection(next.Active ? "Connected" : "Host inactive", next.Active ? "good" : "warn");
  updateCue();
  if (activeView === "now") updateNow();
  else if (contextChanged && activeView !== undefined && !activeEvent) {
    if (pilotChanged) {
      previousPanel = null;
      $("#panel")?.replaceChildren(muted("Loading…"));
    }
    refreshPanel();
  }
}

function disconnect() {
  status = null;
  setConnection("Disconnected", "bad");
  updateCue();
  if (activeView === "now") updateNow();
}

function connectEvents() {
  events?.close();
  events = new EventSource("/api/events");
  events.addEventListener("status", event => acceptStatus(JSON.parse(event.data)));
  const refreshInbox = () => {
    if (!document.hidden && activeView === "inbox") refreshPanel();
  };
  events.addEventListener("order-exceptions", refreshInbox);
  events.addEventListener("alert", event => {
    const alert = JSON.parse(event.data);
    if (alert.CharacterId === status?.CharacterId && (alert.Kind === "debrief" || alert.Kind === "market"))
      refreshInbox();
  });
  events.onerror = async () => {
    const stream = events;
    disconnect();
    try {
      const snapshot = await api("/api/status");
      if (events === stream && events.readyState !== EventSource.OPEN) acceptStatus(snapshot);
    } catch (error) {
      if (events === stream && error instanceof Unauthorized) showPair();
    }
  };
}

const combatLabels = { paused: "Monitoring paused", off: "Combat logs off", unavailable: "No combat log", monitoring: "Combat logs" };

function drawNow() {
  const pilot = h("section", { class: "card pilot", id: "pilot" });
  const watch = h("section", { class: "card", id: "watch", hidden: true });
  return [pilot, cueSlot(), watch];
}

function updateNow() {
  const pilot = $("#pilot");
  if (!pilot) return;
  const current = status;
  const key = JSON.stringify([current?.Character, current?.System, current?.Online, current?.Combat]);
  if (pilot.dataset.key !== key) {
    pilot.dataset.key = key;
    pilot.replaceChildren(
      h("div", { class: "row" }, h("h2", {}, current?.Character || (current ? "No pilot" : "PC offline")),
        current?.Character ? badge(current.Online ? "In EVE" : "Pilot offline", current.Online ? "good" : "") : null),
      current?.System ? h("p", { class: "location" }, h("span", { "aria-hidden": "true" }, "◎"), current.System) : null,
      current?.Combat ? h("div", { class: `coverage ${current.Combat === "monitoring" ? "good" : "warn"}` }, combatLabels[current.Combat]) : null);
  }

  const watch = $("#watch");
  const watchKey = JSON.stringify([current?.Mission, current?.Gate]);
  if (watch.dataset.key === watchKey) return;
  watch.dataset.key = watchKey;
  watch.hidden = !current?.Mission && !current?.Gate;
  if (current?.Mission) {
    watch.replaceChildren(h("h2", {}, "Mission trigger"),
      row(current.Mission.Trigger.replaceAll("|", " / "), null, muted(current.Mission.Mission)));
  } else if (current?.Gate) {
    watch.replaceChildren(h("a", { class: "watch-link row", href: "#intel" },
      h("div", {}, h("h2", {}, "Next watched gate"), h("strong", {}, `${current.Gate} gate`)),
      h("span", { "aria-hidden": "true" }, "›")));
  }
}

function cueSlot(sticky = false) {
  return h("aside", { class: sticky ? "cue-sticky" : "", id: "cue", "aria-live": "assertive", hidden: true });
}

function updateCue() {
  const now = status ? Date.parse(status.At) + performance.now() - statusReceived : 0;
  const mutedUntil = status?.MutedUntil;
  $("#delivery-mute").hidden = !mutedUntil || now >= Date.parse(mutedUntil);
  const slot = $("#cue");
  if (!slot) return;
  const event = status?.Cue;
  const cue = event?.Delivery;
  const link = eventLink(event);
  const fresh = !document.hidden && $("#delivery-mute").hidden && cue && link && link !== "#event=" + activeEvent
    && now < Date.parse(cue.Expires);
  slot.hidden = !fresh;
  if (!fresh) {
    slot.replaceChildren();
    delete slot.dataset.event;
    return;
  }
  if (slot.dataset.event !== event.Id) {
    slot.dataset.event = event.Id;
    const gentle = event.RuleId === "fight.player" || cue.NextSystem != null;
    slot.replaceChildren(h("a", { class: `card cue cue-link${gentle ? " contact" : ""}`, href: link },
      h("div", { class: "row" }, h("h2", {}, cue.Title), h("time", { datetime: cue.Observed, class: "time" })),
      h("div", { class: "row" }, h("strong", { class: "cue-source" }, cue.Source || cue.Place),
        h("span", { "aria-hidden": "true" }, "›")),
      muted([cue.Pilot, cue.Source && cue.Place].filter(Boolean).join(" · "))));
  }
  $("time", slot).textContent = age(cue.Observed, now);
}

function eventLink(event) {
  return event?.Id ? "#event=" + event.Id.replaceAll("-", "") : null;
}

const routeLabels = { watching: "Watching", off_route: "Off route", paused: "Watch paused", pending: "Awaiting position",
  unavailable: "Watch unavailable", arrived: "Arrived" };
const threatLabels = { likely_camp: "Likely camp", possible_camp: "Possible camp", gate_kill: "Gate kill" };

function evidence(at, ...parts) {
  return h("div", { class: "evidence" }, parts.filter(Boolean).map(part => h("p", {}, part)), time(at, true));
}

function routeSection(route, feedGap, pilot) {
  if (!route) return section("Watched route", muted("No watched route"));
  const reports = route.Reports.map(r => {
    const label = h("span", { class: "row" }, h("span", {}, r.Gate.replace(/^the /, ""),
      h("small", {}, r.System, " · ", titleCase(r.Side), " · ",
        r.At ? h("time", { datetime: r.At, "data-age": true }, age(r.At)) : "Time unavailable")),
      badge(threatLabels[r.Kind], r.Kind === "likely_camp" ? "bad" : "warn"));
    return details(`route-${r.System}-${r.Gate}-${r.Jumps}`, label, evidence(r.At,
      r.Jumps === 0 ? "Here" : plural(r.Jumps, "jump"), titleCase(r.Evidence)));
  });
  const partial = ["unavailable", "pending", "paused"].includes(route.State);
  return section("Watched route",
    row(route.Destination, badge(feedGap ? "Watching · Feed gap" : routeLabels[route.State],
      route.State === "watching" && !feedGap || route.State === "arrived" ? "good" : "warn"),
      muted([pilot, partial ? "Destination set" : null, route.Issue,
        route.JumpsLeft != null ? plural(route.JumpsLeft, "jump") + " left" : null].filter(Boolean).join(" · "))),
    reports,
    route.State === "watching" && route.Ahead.length ? h("ol", { class: "route" }, route.Ahead.map(system => h("li", {}, system))) : null);
}

function threatsSection(nearby, coverage, feedGapOnRoute) {
  const camps = (nearby?.camps || []).slice(0, 5).map(c => details(`camp-${c.system}-${c.gate}`,
    h("span", { class: "row" }, h("span", {}, c.system, h("small", {}, c.gate, " · ", age(c.last_seen))),
      badge(c.probability >= 0.7 ? "Likely camp" : "Possible camp", c.probability >= 0.7 ? "bad" : "warn")),
    evidence(c.last_seen, `${plural(c.jumps, "jump")} · ${plural(c.kills, "kill")} reported`,
      c.ships.join(", "), titleCase(c.why))));
  const gangs = (nearby?.gangs || []).slice(0, 5).map((g, i) => details(`gang-${g.last_system}-${i}`,
    h("span", { class: "row" }, h("span", {}, g.last_system, h("small", {}, `${plural(g.jumps, "jump")} · ${age(g.last_seen)}`)),
      badge(g.closing ? "Closing gang" : "Roaming gang", g.closing ? "warn" : "")),
    evidence(g.last_seen, g.closing && coverage?.State === "live" ? `Earliest arrival · ${g.earliest_arrival_min} min` : null,
      g.ships.join(", "), g.trail.join(" → "))));
  const labels = { live: "Live", off: "Off", unavailable: "Unavailable", gap: "Feed gap" };
  return section("Nearby threats",
    !camps.length && !gangs.length && coverage?.State === "live" ? muted("No recent threats") : null,
    camps, gangs,
    details("feed", h("span", { class: "row" }, h("span", {}, "Killfeed"), feedGapOnRoute ? null
      : badge(labels[coverage?.State] || "Unavailable", coverage?.State === "live" ? "good" : "warn")),
    h("div", { class: "evidence" },
      coverage?.From ? h("div", { class: "row" }, "Coverage since", time(coverage.From, true)) : null,
      coverage?.Through ? h("div", { class: "row" }, "Last checked", time(coverage.Through, true)) : muted("No successful check"))));
}

function scanSection(scans) {
  return section("PC scans", !scans.length ? muted("No scans") : scans.map(scan => {
    const summary = row(scan.Kind, time(scan.At, true), muted([
      scan.System, plural(scan.Count, scan.Kind === "Local" ? "pilot" : "ship"),
      scan.Arrived == null ? null : `+${scan.Arrived} / −${scan.Left}`
    ].filter(Boolean).join(" · ")));
    return h("div", { class: `scan ${scan.Warning ? "warn" : ""}` }, summary,
      scan.Findings.length ? h("ul", {}, scan.Findings.map(finding => h("li", {}, finding))) : null);
  }));
}

function drawIntel(data) {
  const feedGap = data.Route?.State === "watching" && data.Coverage?.State === "gap";
  return [routeSection(data.Route, feedGap, data.Character), threatsSection(data.Nearby, data.Coverage, feedGap), scanSection(data.Scans)];
}

const deadlineLabels = {
  training: "Training ends", queue_empty: "Skill queue empty", training_paused: "Training paused",
  job_due: "Industry job due", job_ready: "Industry job ready", jobs_paused: "Jobs paused",
  extractor: "Extractor expires", contract_expires: "Contract expires", contract_due: "Courier due",
  courier_overdue: "Courier overdue", war_starts: "War starts", war_ends: "War ends", war_active: "War active"
};

function checkBadge(state, checked, partial = "Partial") {
  const label = { pending: "Pending", partial, unavailable: "Unavailable",
    stale: checked ? `Stale · ${age(checked)}` : "Stale" }[state];
  const result = label ? badge(label, state === "pending" ? undefined : "warn") : time(checked);
  if (state === "stale" && checked) result.dataset.staleAt = checked;
  return result;
}

function pilotGroup(pilot, meta, ...items) {
  return h("div", { class: "order-group" },
    h("div", { class: "row identity" }, h("strong", {}, pilot), meta), items);
}

function deadlineItem(item) {
  const label = item.Kind === "jobs_ready" ? item.Count == null ? "Jobs ready" : `${plural(item.Count, "job")} ready`
    : deadlineLabels[item.Kind];
  return row(label, time(item.At, true), item.Subject && h("div", { class: "meta" }, item.Subject));
}

function pilotDeadlines(group) {
  const items = group.Checks.flatMap(check => check.Items)
    .sort((a, b) => (a.At ?? "").localeCompare(b.At ?? ""));
  const checked = group.Checks.map(check => check.LastSuccess).filter(Boolean).sort()[0];
  const issues = group.Checks.filter(check => check.State !== "ready");
  const pending = issues.length === group.Checks.length && issues.every(check => check.State === "pending");
  const visible = items.slice(0, 4).map(deadlineItem);
  if (!pending && issues.length) visible.push(details(`checks-${group.PilotId}`,
    issues.some(check => check.State === "stale") ? "Stale checks" : "Coverage",
    issues.map(check => row(check.Source, checkBadge(check.State, check.LastSuccess)))));
  if (items.length > 4) visible.push(details(`deadlines-${group.PilotId}`, "More deadlines", items.slice(4).map(deadlineItem)));
  if (!issues.length && !items.length) visible.push(muted("No deadlines"));
  return pilotGroup(group.Pilot, pending ? checkBadge("pending") : time(checked), visible);
}

function drawInbox(data) {
  const fight = data.Fight;
  const history = details("history", "History", h("div", { id: "history" }));
  history.addEventListener("toggle", () => {
    if (history.open) loadHistory($("#history", history));
  });
  const deadlines = section("Deadlines", !data.Deadlines.length ? muted("No pilots")
    : !data.Watching ? muted("Paused") : data.Deadlines.map(pilotDeadlines));
  const orders = section("Order exceptions", data.Orders.map(group => pilotGroup(
    group.Pilot, checkBadge(group.State, group.LastSuccess, "Partial check"),
    group.Items.length ? group.Items.map(order => orderException(group.PilotId, order))
      : group.State === "ready" ? muted("No exceptions") : null)));
  orders.id = "inbox-orders";
  const matches = section("Watch matches", data.Matches.map(group => {
    const items = group.Items.map(m => row(m.Name, badge(`${isk.format(m.Price)} ISK`, "good"),
      h("div", { class: "meta" }, m.Location, m.DiscountPct == null ? " · —" : ` · ${Math.round(m.DiscountPct)}% below parts`,
        h("br"), time(m.Expires, true))));
    return pilotGroup(group.Pilot, checkBadge(group.State, group.LastSuccess, "Partial scan"),
      items.slice(0, 3), items.length > 3 ? details(`matches-${group.PilotId}`, "More matches", items.slice(3)) : null,
      !items.length && group.State === "ready" ? muted("No matches") : null);
  }));
  matches.id = "inbox-matches";
  return [deadlines, ...(data.Orders.length ? [orders] : []), ...(data.Matches.length ? [matches] : []),
    section("Last fight", fight ? row(fight.Ship || "Unknown ship", time(fight.End, true),
      h("div", {}, h("p", { class: "meta" }, [fight.System, fight.Lost ? "Ship lost" : titleCase(fight.Ending)].filter(Boolean).join(" · ")),
        fight.ClosestCall ? h("p", {}, fight.ClosestCall) : null, fight.Change ? h("p", {}, fight.Change) : null)) : muted("No recorded fight")),
    h("section", { class: "card history" }, history)];
}

function orderException(pilotId, order) {
  const result = h("span", { class: "meta", role: "status" });
  const action = h("button", { class: "order-open", type: "button", "aria-label": `Open ${order.Item} on PC` },
    h("strong", {}, order.Item), h("span", { "aria-hidden": "true", class: "order-arrow" }, "↗"));
  action.addEventListener("click", async () => {
    action.disabled = true;
    try {
      await api(`/api/inbox/orders/${pilotId}/${order.OrderId}/open`, {});
      result.textContent = "Sent to PC";
    } catch (error) {
      if (error instanceof Unauthorized) showPair();
      else result.textContent = "Order unavailable";
    } finally {
      action.disabled = false;
    }
  });
  const at = order.BookAt ?? order.EvidenceAt;
  const state = order.Coverage === "ready" ? badge(order.Status, "bad")
    : checkBadge(order.Coverage, at, "Partial book");
  return h("div", { class: "item order-item" },
    action, h("div", { class: "row" }, h("span", { class: "meta" }, order.Station), state),
    h("div", { class: "row meta" }, h("span", { "aria-label": "Own / rival price" }, orderIsk.format(order.Price),
      " / ", order.RivalPrice == null ? "—" : orderIsk.format(order.RivalPrice), " ISK"),
      h("time", { datetime: order.At, "data-age": order.At }, age(order.At))),
    result);
}

async function loadHistory(into) {
  if (into.childNodes.length) return;
  into.append(muted("Loading…"));
  try {
    const events = await api(pilotRequest("/api/history"));
    if (!into.isConnected) return;
    into.replaceChildren(...(events.length ? events.reverse().map(event => {
      const kill = event.Kind === "kill" && event.Url?.startsWith("https://zkillboard.com/");
      const link = eventLink(event);
      const title = event.Delivery?.Title || (event.RuleId?.startsWith("contract.") ? "Contract watch" : titleCase(event.Kind));
      return row(link ? h("a", { href: link }, title) : title,
        time(event.Time, true), h("div", {}, h("p", {}, event.Text),
          kill ? h("a", { href: event.Url, target: "_blank", rel: "noopener" }, "Open kill") : null));
    }) : [muted("No events")]));
  } catch (error) {
    if (!into.isConnected) return;
    if (error instanceof Unauthorized) showPair();
    else into.replaceChildren(muted("History unavailable"), retry(() => {
      into.replaceChildren();
      loadHistory(into);
    }));
  }
}

function retry(action) {
  const button = h("button", { class: "btn" }, "Retry");
  button.addEventListener("click", action);
  return button;
}

let refreshId = 0;
async function refreshPanel() {
  const page = activeView;
  if (!status || activeEvent || (page !== "intel" && page !== "inbox")) return;
  const panel = $("#panel");
  const request = ++refreshId;
  try {
    const data = await api(pilotRequest(`/api/${page}`));
    if (request !== refreshId || !panel.isConnected || data.CharacterId !== status?.CharacterId) return;
    const serialized = JSON.stringify(data);
    if (serialized === previousPanel) {
      panel.querySelectorAll("[data-age]").forEach(el => { el.textContent = age(el.dataset.age); });
      panel.querySelectorAll("[data-stale-at]").forEach(el => { el.textContent = `Stale · ${age(el.dataset.staleAt)}`; });
      return;
    }
    const content = views[page](data);
    const open = new Set([...panel.querySelectorAll("details[open]")].map(d => d.dataset.key));
    const focus = document.activeElement?.closest("details")?.dataset.key;
    const history = $("#history", panel);
    panel.replaceChildren(...content);
    previousPanel = serialized;
    for (const d of panel.querySelectorAll("details")) {
      if (open.has(d.dataset.key)) d.open = true;
      if (d.dataset.key === focus) $("summary", d).focus({ preventScroll: true });
    }
    const replacement = $("#history", panel);
    if (replacement && history) replacement.replaceWith(history);
  } catch (error) {
    if (request !== refreshId || !panel.isConnected) return;
    if (error instanceof Unauthorized) showPair();
    else if (!previousPanel) panel.replaceChildren(muted("Unavailable"), retry(refreshPanel));
  }
}

function showPair() {
  events?.close();
  events = undefined;
  status = undefined;
  activeView = undefined;
  pairing = true;
  $("#nav").hidden = $("#connection").hidden = $("#delivery-mute").hidden = true;
  $("#main").replaceChildren($("#pair-tpl").content.cloneNode(true));
  const form = $("#pair-form");
  const input = $("#pair-pin");
  const button = $("button", form);
  const message = $("#pair-msg");
  input.addEventListener("input", () => {
    input.value = input.value.replace(/[^0-9]/g, "");
    if (input.value.length === 4) form.requestSubmit();
  });
  form.addEventListener("submit", async event => {
    event.preventDefault();
    if (button.disabled) return;
    button.disabled = input.readOnly = true;
    message.textContent = "";
    try {
      await api("/api/pair", { pin: input.value });
      await start();
    } catch (error) {
      message.textContent = error instanceof Unauthorized ? "Invalid or expired PIN" : "Pairing unavailable";
      input.value = "";
      input.focus();
    } finally {
      button.disabled = input.readOnly = false;
    }
  });
}

let activeEvent;

async function drawEvent(id, panel) {
  try {
    const event = await api("/api/event/" + id);
    if (!panel.isConnected) return;
    const cue = event.Delivery;
    const meta = [cue?.Pilot, cue?.Place].filter(Boolean).join(" · ");
    panel.replaceChildren(section(cue?.Title || titleCase(event.Kind),
      h("div", { class: "row" }, meta ? h("strong", {}, meta) : null, time(cue?.Deadline || cue?.Observed || event.Time, true)),
      cue?.Deadline ? null : h("p", { class: "event-detail" }, event.Text)));
  } catch (error) {
    if (!panel.isConnected) return;
    if (error instanceof Unauthorized) showPair();
    else panel.replaceChildren(muted("Event unavailable"), retry(() => drawEvent(id, panel)));
  }
}

function route() {
  if (pairing) return;
  const name = location.hash.slice(1);
  const id = name.match(/^event=([0-9a-f]{32})$/i)?.[1];
  const last = localStorage.getItem("evebc-tab");
  const page = id ? "inbox" : Object.hasOwn(views, name) ? name : Object.hasOwn(views, last) ? last : "now";
  if (page === activeView && id === activeEvent) return;
  activeView = page;
  activeEvent = id;
  localStorage.setItem("evebc-tab", page);
  previousPanel = null;
  for (const a of document.querySelectorAll("#nav a")) {
    if (a.dataset.page === page) a.setAttribute("aria-current", "page");
    else a.removeAttribute("aria-current");
  }
  const panel = h("div", { class: "stack", id: "panel" }, muted("Loading…"));
  const content = page === "now" ? [h("div", { class: "stack" }, drawNow())] : [cueSlot(true), panel];
  $("#main").replaceChildren(h("h1", {}, id ? "Event" : titleCase(page)), ...content);
  window.scrollTo(0, 0);
  updateCue();
  if (id) drawEvent(id, panel);
  else if (page === "now") updateNow();
  else refreshPanel();
}

async function start() {
  const link = location.hash.match(/^#pair=([0-9]{4})$/);
  if (link) {
    history.replaceState(null, "", location.pathname + location.search);
    try { await api("/api/pair", { pin: link[1] }); } catch { /* status selects pairing if a session was not established */ }
  }
  try {
    const demoScenario = new URLSearchParams(location.search).get("scenario");
    acceptStatus(await api(demoScenario ? "/api/status?scenario=" + encodeURIComponent(demoScenario) : "/api/status"));
  } catch (error) {
    if (error instanceof Unauthorized) return showPair();
    disconnect();
  }
  pairing = false;
  $("#nav").hidden = false;
  if (!new URLSearchParams(location.search).has("nolive")) connectEvents();
  route();
}

window.addEventListener("hashchange", route);
setInterval(() => {
  updateCue();
  if (activeView === "now") updateNow();
  if (activeView === "intel")
    for (const stamp of document.querySelectorAll("time[data-age]")) stamp.textContent = age(stamp.dateTime);
}, 1000);
setInterval(() => { if (!document.hidden) refreshPanel(); }, 15000);
document.addEventListener("visibilitychange", () => {
  updateCue();
  if (!document.hidden) refreshPanel();
});
start();
