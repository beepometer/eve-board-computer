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
const integer = new Intl.NumberFormat(undefined, { maximumFractionDigits: 0 });
const plural = (n, unit) => `${integer.format(n)} ${unit}${n === 1 ? "" : "s"}`;
const clock = new Intl.DateTimeFormat("en-GB", { timeZone: "UTC", hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
const date = new Intl.DateTimeFormat(undefined, { timeZone: "UTC", month: "short", day: "numeric" });
const isk = new Intl.NumberFormat(undefined, { notation: "compact", maximumFractionDigits: 1 });
const orderIsk = new Intl.NumberFormat(undefined, { maximumFractionDigits: 2 });
const titleCase = text => text ? text[0].toUpperCase() + text.slice(1) : "";
const utcStamp = at => /^\d{4}-\d{2}-\d{2}T[\d:.]+$/.test(at) ? at + "Z" : at;
const timestamp = at => Date.parse(utcStamp(at));

function time(at, includeDate = false) {
  if (!at) return null;
  const value = new Date(timestamp(at));
  return h("time", { datetime: utcStamp(at), class: "time", "data-clock": true },
    (includeDate ? date.format(value) + " · " : "") + clock.format(value));
}

function age(at, now = Date.now()) {
  const minutes = Math.floor((now - timestamp(at)) / 60000);
  if (minutes < 1) return "just now";
  if (minutes < 60) return `${integer.format(minutes)} min ago`;
  if (minutes < 1440) return `${integer.format(Math.floor(minutes / 60))} h ago`;
  return `${integer.format(Math.floor(minutes / 1440))} d ago`;
}

function ageTime(at) {
  return at ? h("time", { datetime: utcStamp(at), "data-age": true }, age(at)) : "Undated";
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
  const systemChanged = status?.System !== next.System;
  const contextChanged = pilotChanged || systemChanged
    || status?.Enabled !== next.Enabled || status?.Gate !== next.Gate;
  const scansChanged = activeView === "intel" && status?.ScanRevision !== next.ScanRevision;
  status = next;
  statusReceived = performance.now();
  setConnection(next.Active ? "Connected" : "Host inactive", next.Active ? "good" : "warn");
  updateCue();
  if (activeView === "now") updateNow();
  else if ((contextChanged || scansChanged) && activeView !== undefined && !activeEvent) {
    if (pilotChanged || (systemChanged && activeView === "intel")) {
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
  return [pilot, cueSlot(), h("aside", { id: "reroute", class: "stack", "aria-live": "polite", hidden: true }), watch];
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
    const next = current.Mission.Next;
    watch.replaceChildren(h("h2", {}, "Mission trigger"),
      row(next.Trigger, null, [
        next.Effect ? h("div", { class: "meta" }, next.Effect) : null,
        muted([current.Mission.Title, next.Pocket, next.Wave].filter(Boolean).join(" · "))
      ]));
  } else if (current?.Gate) {
    watch.replaceChildren(h("a", { class: "watch-link row", href: "#intel" },
      h("div", {}, h("h2", {}, "Next watched gate"), h("strong", {}, `${current.Gate} gate`)),
      h("span", { "aria-hidden": "true" }, "›")));
  }
}

function cueSlot(sticky = false) {
  return h("aside", { class: sticky ? "cue-sticky" : "", id: "cue", "aria-live": "assertive", hidden: true });
}

let routePending;
let routeError;

function updateReroute() {
  const slot = $("#reroute");
  if (!slot) return;
  const route = status?.Reroute;
  const now = status ? timestamp(status.At) + performance.now() - statusReceived : 0;
  const cues = [route?.Warning, route?.AvoidedCamp, route?.Change].filter(cue => cue && cue.PilotId === status?.CharacterId
    && (!cue.Expires || timestamp(cue.Expires) > now));
  const key = JSON.stringify([cues, routePending, routeError]);
  if (slot.dataset.key === key) return;
  slot.dataset.key = key;
  slot.hidden = !cues.length;
  slot.replaceChildren(...cues.map(cue => {
    const button = cue.StopRouteId ? h("button", {
      class: "btn stop-route", disabled: routePending === cue.StopRouteId
    }, "Stop") : null;
    button?.addEventListener("click", () => stopReroute(cue));
    return h("section", { class: cue === route.Change ? "card route-change" : "card cue" },
      h("h2", {}, cue.Title), h("strong", {}, cue.Place),
      cue.Detail ? muted(cue.Detail) : null,
      button, cue.StopRouteId && routeError === cue.StopRouteId
        ? h("p", { class: "warn", role: "status" }, "Stop unavailable") : null);
  }));
}

async function stopReroute(cue) {
  if (routePending != null || cue.PilotId !== status?.CharacterId) return;
  routePending = cue.StopRouteId;
  routeError = null;
  updateReroute();
  try {
    const stopped = await api("/api/route/stop", { pilotId: cue.PilotId, routeId: cue.StopRouteId });
    if (cue.PilotId === status?.CharacterId && status.Reroute?.Change?.StopRouteId === cue.StopRouteId)
      status.Reroute = stopped;
  } catch (error) {
    if (error instanceof Unauthorized) showPair();
    else routeError = cue.StopRouteId;
  } finally {
    routePending = null;
    updateReroute();
  }
}

function updateCue() {
  updateReroute();
  const now = status ? timestamp(status.At) + performance.now() - statusReceived : 0;
  const mutedUntil = status?.MutedUntil;
  $("#delivery-mute").hidden = !mutedUntil || now >= timestamp(mutedUntil);
  const slot = $("#cue");
  if (!slot) return;
  const event = status?.Cue;
  const cue = event?.Delivery;
  const link = eventLink(event);
  const fresh = !document.hidden && $("#delivery-mute").hidden && cue && link && link !== "#event=" + activeEvent
    && now < timestamp(cue.Expires);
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
const threatLabels = { likely_camp: "Likely camp", possible_camp: "Possible camp", gate_kill: "Gate kill",
  intel_report: "Hostiles reported", intel_clear: "Clear report", crossing: "Crossed" };

function evidence(at, ...parts) {
  return h("div", { class: "evidence" }, parts.filter(Boolean).map(part => h("p", {}, part)), time(at, true));
}

function gateDrivers(why, system, at, quiet) {
  const parts = [why?.replace(/ observed (kills?)/, " $1"),
    system && at ? h("span", {}, `Attacker kill in ${system} (`, ageTime(at), ")") : null,
    quiet == null ? null : `${integer.format(quiet)} min without reports`].filter(Boolean);
  return parts.length ? h("small", { class: "gate-driver" },
    parts.flatMap((part, index) => index ? [" · ", part] : [part])) : null;
}

function gateLabel(gate, verdict, tone, side, source, at, driver) {
  return h("span", { class: "gate-report" },
    h("span", { class: "row" }, h("strong", {}, gate), badge(verdict, tone)),
    h("small", {}, [side, source].filter(Boolean).join(" · "), " · ", ageTime(at)), driver);
}

function routeSection(route, feedGap, pilot) {
  if (!route) return section("Watched route", muted("No watched route"));
  const reports = route.Reports.map(r => {
    const driver = r.Source === "zKill" ? gateDrivers(r.Evidence, r.Elsewhere, r.ElsewhereAt, r.QuietMinutes)
      : r.Evidence ? h("small", { class: "gate-driver" }, r.Evidence) : null;
    const label = gateLabel(`${r.System} / ${r.Gate.replace(/^the /, "")}`, threatLabels[r.Kind],
      r.Kind === "likely_camp" ? "bad" : r.Kind === "crossing" || r.Kind === "intel_clear" ? "" : "warn",
      titleCase(r.Side), r.Source, r.At, driver);
    return details(`route-${r.System}-${r.Gate}-${r.Side}-${r.Source}`, label,
      h("div", { class: "evidence" },
        h("div", { class: "row" }, r.Jumps === 0 ? "Here" : plural(r.Jumps, "jump"), badge(r.Coverage, r.Coverage === "Feed gap" ? "warn" : "")),
        h("div", { class: "row" }, "Event", time(r.At, true) ?? "—"),
        h("div", { class: "row" }, "Observed", time(r.Observed, true) ?? "—")));
  });
  return section("Watched route",
    row(route.Destination, h("span", { class: "route-state" },
      badge(routeLabels[route.State], route.State === "watching" || route.State === "arrived" ? "good" : "warn"),
      feedGap ? badge("Feed gap", "warn") : null),
    muted([pilot, route.WatchOnly ? "Watch only" : "Destination set", route.Issue,
      route.JumpsLeft != null ? plural(route.JumpsLeft, "jump") + " left" : null].filter(Boolean).join(" · "))),
    reports,
    route.State === "watching" && route.Ahead.length ? h("ol", { class: "route" }, route.Ahead.map(system => h("li", {}, system))) : null);
}

function threatsSection(nearby, coverage, feedGapOnRoute) {
  const camps = (nearby?.camps || []).slice(0, 5).map(c => details(`camp-${c.system}-${c.gate}`,
    gateLabel(`${c.system} / ${c.gate.replace(/^the /, "")}`,
      c.probability >= 0.7 ? "Likely camp" : "Possible camp", c.probability >= 0.7 ? "bad" : "warn",
      null, "zKill", c.last_seen, gateDrivers(c.why, c.elsewhere, c.elsewhere_at)),
    evidence(c.last_seen, plural(c.jumps, "jump"), c.ships.join(", "))));
  const gangs = (nearby?.gangs || []).slice(0, 5).map((g, i) => details(`gang-${g.last_system}-${i}`,
    h("span", { class: "row" }, h("span", {}, g.last_system, h("small", {}, `${plural(g.jumps, "jump")} · ${age(g.last_seen)}`)),
      badge(g.closing ? "Closing gang" : "Roaming gang", g.closing ? "warn" : "")),
    evidence(g.last_seen, g.closing && coverage?.State === "live" ? `Earliest arrival · ${orderIsk.format(g.earliest_arrival_min)} min` : null,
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

function scanSection(scans, pilot, system) {
  return section("PC scans",
    pilot && system ? muted(`${pilot} · ${system}`) : null,
    !scans.length ? muted("No scans") : scans.map(scan => {
      const summary = row(scan.Kind, time(scan.At, true), scan.Summary ? muted(scan.Summary) : null);
      return h("div", { class: `scan ${scan.Warning ? "warn" : ""}` }, summary,
        scan.Findings.length ? h("ul", {}, scan.Findings.map(finding => h("li", {}, finding))) : null,
        details(`scan-${scan.Kind}`, "Share", shareActions(scan.Share, scan.Prompt, scan.AskLabel)));
    }));
}

function drawIntel(data) {
  const feedGap = data.Route?.State === "watching" && data.Coverage?.State === "gap";
  return [routeSection(data.Route, feedGap, data.Character), threatsSection(data.Nearby, data.Coverage, feedGap),
    scanSection(data.Scans, data.Character, data.System)];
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
  const exceptions = data.Orders.flatMap(group => group.Items.map(order => ({ group, order })));
  const priority = { ready: 0, partial: 1, stale: 2 };
  const observed = order => order.BookAt || order.EvidenceAt || order.At;
  exceptions.sort((a, b) => (priority[a.order.Coverage] ?? 3) - (priority[b.order.Coverage] ?? 3)
    || timestamp(observed(b.order)) - timestamp(observed(a.order)));
  const orders = section("Order exceptions",
    exceptions.length ? exceptions.map(({ group, order }) => orderException(group, order, observed(order)))
      : muted(data.Orders.every(group => group.State === "ready") ? "No exceptions" : "No verified exceptions"),
    details("order-checks", "Order checks", data.Orders.map(group => pilotGroup(
      group.Pilot, checkBadge(group.State, group.LastSuccess, "Partial check")))));
  orders.id = "inbox-orders";
  const matches = section("Watch matches", data.Matches.map(group => {
    const items = group.Items.map(m => contractMatch(group.PilotId, m));
    return pilotGroup(group.Pilot, checkBadge(group.State, group.LastSuccess, "Partial scan"),
      items.slice(0, 3), items.length > 3 ? details(`matches-${group.PilotId}`, "More matches", items.slice(3)) : null,
      !items.length && group.State === "ready" ? muted("No matches") : null);
  }));
  matches.id = "inbox-matches";
  return [...(data.Orders.length && exceptions.length ? [orders] : []), deadlines, ...(data.Matches.length ? [matches] : []),
    section("Last fight", fight ? detailLink(fightLink(fight.Id), fight.Ship || "Unknown ship", titleCase(fight.Outcome),
      [fight.System, time(fight.At, true)].filter(Boolean).flatMap((part, index) => index ? [" · ", part] : [part])) : muted("No fights")),
    ...(data.Orders.length && !exceptions.length ? [orders] : []), h("section", { class: "card history" }, history)];
}

const price = value => `${isk.format(value)} ISK`;
const contractLink = (pilot, id) => `#contract=${pilot}/${id}`;
const fightLink = id => `#fight=${encodeURIComponent(id)}`;

function detailLink(href, name, value, meta) {
  return h("a", { class: "item detail-link", href }, h("div", { class: "row" }, h("strong", {}, name),
    h("span", {}, value)), h("div", { class: "meta" }, meta));
}

function inboxTarget(event) {
  switch (event.RuleId) {
    case "contract.first": return "#inbox";
    case "contract.find": return event.CharacterId && event.Payload?.contract_id
      ? contractLink(event.CharacterId, event.Payload.contract_id) : null;
    case "debrief.fight": return event.Payload?.id ? fightLink(event.Payload.id) : null;
    case "autopsy.loss": return event.Payload?.killmail_id ? fightLink(`loss-${event.Payload.killmail_id}`) : null;
    default: return null;
  }
}

function tradingOpen(path, name, unavailable, label = "") {
  const result = h("span", { class: "meta", role: "status" });
  const action = h("button", { class: "order-open", type: "button", "aria-label": `${label || "Open on PC"} · ${name}` },
    h("strong", {}, name), h("span", { "aria-hidden": "true", class: "order-arrow" }, label ? `${label} ↗` : "↗"));
  action.addEventListener("click", async () => {
    action.disabled = true;
    try {
      await api(path, {});
      result.textContent = "Sent to PC";
    } catch (error) {
      if (error instanceof Unauthorized) showPair();
      else result.textContent = unavailable;
    } finally {
      action.disabled = false;
    }
  });
  return [action, result];
}

function contractMatch(pilotId, match) {
  const [action, result] = tradingOpen(`/api/inbox/contracts/${pilotId}/${match.ContractId}/open`, match.Name, "Contract unavailable");
  return h("div", { class: "item contract-match" }, action,
    row(match.Location, price(match.Price)),
    h("div", { class: "row meta" }, h("a", { href: contractLink(pilotId, match.ContractId) }, "Details"),
      match.DiscountPct == null ? null : match.DiscountPct < 0 ? `${-match.DiscountPct}% above` : `${match.DiscountPct}% off`, time(match.Expires, true)), result);
}

function orderException(group, order, at) {
  const [action, result] = tradingOpen(`/api/inbox/orders/${group.PilotId}/${order.OrderId}/open`, order.Item,
    "Order unavailable", "Review on PC");
  const state = order.Coverage === "ready" ? badge(order.Status, "bad")
    : badge(order.Coverage === "partial" ? `${order.Status} · Partial` : "Stale", "warn");
  return h("div", { class: "item order-item" },
    action, h("div", { class: "row" }, h("strong", { class: "meta" }, group.Pilot), state),
    h("div", { class: "row meta" }, order.Station,
      at ? ageTime(at) : null),
    order.Coverage === "ready" && order.RivalPrice != null
      ? h("div", { class: "meta", "aria-label": "Own / rival price" }, orderIsk.format(order.Price),
        " / ", orderIsk.format(order.RivalPrice), " ISK") : null,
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
      const link = inboxTarget(event) || eventLink(event);
      const title = event.Delivery?.Title || (event.RuleId?.startsWith("contract.") ? "Contract watch"
        : event.Kind === "debrief" ? "Fight review" : titleCase(event.Kind));
      return row(link ? h("a", { href: link }, title) : title,
        time(event.Time, true), h("div", {}, h("p", {}, event.Payload?.summary ?? event.Text),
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
    if (request !== refreshId || !panel.isConnected || data.CharacterId !== status?.CharacterId
      || (page === "intel" && (data.System ?? null) !== (status?.System ?? null))) return;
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
    const target = inboxTarget(event);
    if (target === "#inbox") {
      location.replace(target);
      return;
    }
    const detail = inboxDetail(target?.slice(1));
    if (detail) return drawInboxDetail(detail, panel, id);
    const cue = event.Delivery;
    const meta = [cue?.Pilot, cue?.Place].filter(Boolean).join(" · ");
    panel.replaceChildren(section(cue?.Title || titleCase(event.Kind),
      h("div", { class: "row" }, meta ? h("strong", {}, meta) : null, time(cue?.Deadline || cue?.Observed || event.Time, true)),
      cue?.Deadline ? null : h("p", { class: "event-detail" },
        event.RuleId === "fight.tackle" && cue?.Source ? cue.Source : event.Text)));
  } catch (error) {
    if (!panel.isConnected) return;
    if (error instanceof Unauthorized) showPair();
    else panel.replaceChildren(muted("Event unavailable"), retry(() => drawEvent(id, panel)));
  }
}

function inboxDetail(name) {
  const contract = name?.match(/^contract=(\d+)\/(\d+)$/);
  if (contract) return { title: "Contract", path: `/api/inbox/contracts/${contract[1]}/${contract[2]}`, draw: drawContract, contract: true };
  const fight = name?.match(/^fight=([a-z0-9-]+)$/i);
  if (fight) return { title: "Fight review", path: `/api/inbox/fights/${fight[1]}`, draw: drawFight };
  return null;
}

async function drawInboxDetail(detail, panel, eventId) {
  const back = h("a", { href: "#inbox", class: "inbox-back" }, "‹ Inbox");
  $("h1", $("#main")).textContent = detail.title;
  try {
    const data = await api(detail.path + (eventId && detail.contract ? `?eventId=${eventId}` : ""));
    if (panel.isConnected) panel.replaceChildren(back, ...detail.draw(data, eventId));
  } catch (error) {
    if (!panel.isConnected) return;
    if (error instanceof Unauthorized) showPair();
    else panel.replaceChildren(back, muted("Unavailable"), retry(() => drawInboxDetail(detail, panel, eventId)));
  }
}

function drawContract(match, eventId) {
  const expired = timestamp(match.Expires) <= Date.now();
  const difference = match.DiscountPct;
  const comparison = difference > 0 ? `${difference}% below` : difference < 0 ?
    `${Math.abs(difference)}% above` : "At estimate";
  const open = expired || match.PilotId == null ? [] : tradingOpen(
    `/api/inbox/contracts/${match.PilotId}/${match.ContractId}/open${eventId ? `?eventId=${encodeURIComponent(eventId)}` : ""}`,
    "Open on PC", "Contract unavailable");
  return [
    h("section", { class: "card detail-card" }, h("h2", {}, match.Name),
      h("p", { class: "meta" }, `#${match.ContractId}`),
      h("p", {}, match.Location),
      h("div", { class: "row" }, badge(match.PickupRisk, match.Security < 0.5 ? "warn" : ""),
        h("span", { class: "meta" }, `${match.Security.toFixed(1)} sec`,
          match.Jumps == null ? null : ` · ${plural(match.Jumps, "jump")}`)),
      row(match.Buyout ? "Buyout" : "Price", h("strong", {}, `${orderIsk.format(match.Price)} ISK`)),
      match.PartsValue == null ? badge("Valuation incomplete", "warn") :
        row("Jita parts est.", price(match.PartsValue), muted(comparison)),
      h("div", { class: "row meta" }, "Scanned", time(match.Checked, true)),
      h("div", { class: expired ? "row warn" : "row meta" }, expired ? "Expired" : "Expires", time(match.Expires, true)), open.length ? h("div", { class: "contract-open" }, ...open) : null),
    section("Included", match.Included.map(item => row(`${integer.format(item.Quantity)} × ${item.Name}`,
      item.UnitValue == null ? badge("Unpriced", "warn") : null)))
  ];
}

function drawFight({ Review: fight, Prompt: prompt, AskLabel: askLabel, Share: share }) {
  const estimate = fight.Estimate;
  const mail = /^\d+$/.test(fight.KillmailId ?? "") ?
    h("a", { href: `https://zkillboard.com/kill/${fight.KillmailId}/`, rel: "noopener", target: "_blank" }, "zKillboard") : null;
  const metrics = estimate ? [
    estimate.Tank, estimate.IncomingDps == null ? null : `${integer.format(estimate.IncomingDps)} incoming DPS`,
    estimate.OutgoingDps == null ? null : `${integer.format(estimate.OutgoingDps)} outgoing DPS`,
    estimate.TimeToHull == null ? null : `${integer.format(estimate.TimeToHull)} s to hull`
  ].filter(Boolean).join(" · ") : null;
  return [
    h("section", { class: "card detail-card" },
      h("h2", {}, [fight.Ship || "Unknown ship", fight.System].filter(Boolean).join(" · ")),
      h("div", { class: "row meta" }, fight.Pilot, time(fight.At, true)),
      h("div", { class: "row" }, badge(titleCase(fight.Outcome), fight.KillmailId ? "bad" : ""),
        badge(fight.KillmailOnly ? "Killmail only" : "Combat log")),
      fight.Attackers || mail ? h("div", { class: "row" }, fight.Attackers ? h("p", {}, fight.Attackers) : null, mail) : null,
      shareActions(share, prompt, askLabel)),
    fight.Evidence ? fightGraph(fight) : null,
    estimate || fight.Counterfactual || fight.Duels.length || fight.Change ? section("Estimates",
      estimate ? h("div", { class: "item" }, time(estimate.At), h("p", {}, metrics)) : null,
      fight.Counterfactual ? h("p", {}, fight.Counterfactual.replace(/^Estimate: /, "")) : null,
      fight.Duels.map(duel => h("p", {}, duel.Said)),
      fight.Change ? h("p", {}, fight.Change) : null) : null,
    !fight.KillmailOnly && fight.Timeline.length ? section("Timeline", h("div", { class: "fight-timeline" }, fight.Timeline.map(moment =>
      h("div", { class: "review-moment" }, time(moment.At),
        h("div", {}, moment.Text, moment.Outcome && moment.Outcome !== "fact"
          ? muted([moment.Outcome, moment.Evidence].filter(Boolean).join(" · ")) : null))))) : null
  ].filter(Boolean);
}

const fightMarkers = {
  contact: "Contact", tackle: "Tackle attempt", exit: "Exit", loss: "Ship destroyed",
  "log-gap": "Log gap", "feed-gap": "Killfeed gap"
};

function fightGraph(fight) {
  const { Start, End, Damage, Markers } = fight.Evidence;
  const start = timestamp(Start);
  const span = Math.max(1000, timestamp(End) - start);
  const peak = Damage.reduce((max, point) => Math.max(max, point.In, point.Out), 0);
  const number = n => orderIsk.format(n);
  const x = at => (timestamp(at) - start) / span * 100;
  const stamp = at => clock.format(new Date(timestamp(at)));
  const key = (kind, label) => h("span", {}, h("i", { class: `graph-swatch ${kind}`, "aria-hidden": true }), label);
  const kinds = new Set(Markers.map(marker => marker.Kind));
  const plot = h("div", { class: `graph-plot ${peak ? "has-damage" : ""}` },
    peak ? h("div", { class: "graph-y", "aria-hidden": true }, h("span", {}, number(peak)), h("span", {}, "0")) : null,
    h("div", { class: "graph-lane", style: `--bar-width:${82000 / span}%` },
      Markers.map(marker => marker.Until == null ? null : h("span", { class: `graph-gap ${marker.Kind}`,
        style: `left:${x(marker.At)}%;width:${x(marker.Until) - x(marker.At)}%`,
        title: `${fightMarkers[marker.Kind]} · ${stamp(marker.At)}–${stamp(marker.Until)}` })),
      Damage.map(point => h("span", { class: "graph-point", style: `left:${x(point.At)}%`,
          title: `${stamp(point.At)} · ${number(point.In)} in / ${number(point.Out)} out` },
        point.In ? h("i", { class: "damage-in", style: `height:${point.In / peak * 100}%` }) : null,
        point.Out ? h("i", { class: "damage-out", style: `height:${point.Out / peak * 100}%` }) : null)),
      Markers.map(marker => marker.Until == null ? h("span", { class: `graph-mark ${marker.Kind}`,
        style: `left:${x(marker.At)}%`, title: `${stamp(marker.At)} · ${fightMarkers[marker.Kind]}` }) : null)));
  return section("Logged damage",
    Damage.length ? h("div", { class: "graph-key" },
      key("damage-in", fight.DamageTaken == null ? "In" : `In · ${number(fight.DamageTaken)}`),
      key("damage-out", fight.DamageDealt == null ? "Out" : `Out · ${number(fight.DamageDealt)}`)) :
      muted(kinds.has("log-gap") ? "Partial log" : "No damage logged"),
    h("figure", { class: "fight-graph", "aria-label": "Logged damage in and out by second, UTC" },
      plot, h("figcaption", { class: "graph-times" }, time(Start), stamp(Start) === stamp(End) ? null : time(End))),
    h("div", { class: "graph-key" }, Object.entries(fightMarkers).filter(([kind]) => kinds.has(kind))
      .map(([kind, label]) => key(kind, label))));
}

function shareActions(share, instruction, label) {
  const fields = ["Pilot", "Ship", "Location"].map(field => {
    const check = h("input", { type: "checkbox", disabled: !share[field] });
    return { field, check, label: h("label", {}, check, field) };
  });
  const summaryButton = h("button", { class: "btn", type: "button" }, "Copy summary");
  const promptButton = h("button", { class: "btn share-secondary", type: "button" }, label);
  const previewButton = h("button", { class: "btn share-secondary", type: "button", "aria-expanded": "false" }, "Preview");
  const result = h("span", { class: "meta", role: "status" });
  const text = h("textarea", { "aria-label": "Clipboard text", hidden: true, readonly: true });
  const clear = () => {
    previewButton.setAttribute("aria-expanded", "false");
    text.hidden = true;
    text.value = "";
    result.textContent = "";
  };
  const summary = () => {
    const include = fields.filter(({ check }) => check.checked).map(({ field }) => `${field}: ${share[field]}`);
    return [`${share.Title} · ${share.Utc}`, ...include, ...share.Lines].join("\n");
  };
  const question = () => instruction + "\n\n" + summary();
  const preview = () => {
    promptButton.title = question();
    if (previewButton.getAttribute("aria-expanded") === "true") text.value = question();
  };
  fields.forEach(({ check }) => check.addEventListener("change", () => {
    if (previewButton.getAttribute("aria-expanded") !== "true") clear();
    preview();
  }));
  previewButton.addEventListener("click", () => {
    const open = previewButton.getAttribute("aria-expanded") === "true";
    clear();
    if (open) return;
    previewButton.setAttribute("aria-expanded", "true");
    text.hidden = false;
    preview();
  });
  summaryButton.addEventListener("click", () => copy(summary(), summaryButton));
  promptButton.addEventListener("click", () => copy(question(), promptButton));
  preview();

  async function copy(value, button) {
    clear();
    try {
      await navigator.clipboard.writeText(value);
    } catch {
      text.value = value;
      text.hidden = false;
      text.select();
      let copied = false;
      try { copied = document.execCommand("copy"); } catch { /* allow manual copy */ }
      if (!copied) {
        result.textContent = "Copy selected text";
        return;
      }
      clear();
      button.focus();
    }
    result.textContent = "Copied";
  }

  return h("div", { class: "review-actions" },
    h("fieldset", { class: "share-fields" }, h("legend", {}, "Include"), fields.map(f => f.label)),
    h("div", { class: "share-buttons" }, summaryButton, promptButton, previewButton, result), text);
}

function route() {
  if (pairing) return;
  const name = location.hash.slice(1);
  const id = name.match(/^event=([0-9a-f]{32})$/i)?.[1];
  const detail = inboxDetail(name);
  const last = localStorage.getItem("evebc-tab");
  const target = detail ? name : id;
  const page = target ? "inbox" : Object.hasOwn(views, name) ? name : Object.hasOwn(views, last) ? last : "now";
  if (page === activeView && target === activeEvent) return;
  activeView = page;
  activeEvent = target;
  localStorage.setItem("evebc-tab", page);
  previousPanel = null;
  for (const a of document.querySelectorAll("#nav a")) {
    if (a.dataset.page === page) a.setAttribute("aria-current", "page");
    else a.removeAttribute("aria-current");
  }
  const panel = h("div", { class: "stack", id: "panel" }, muted("Loading…"));
  const content = page === "now" ? [h("div", { class: "stack" }, drawNow())] : [cueSlot(true), panel];
  $("#main").replaceChildren(h("h1", {}, detail?.title || (id ? "Event" : titleCase(page))), ...content);
  window.scrollTo(0, 0);
  updateCue();
  if (detail) drawInboxDetail(detail, panel);
  else if (id) drawEvent(id, panel);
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
  for (const stamp of document.querySelectorAll("time[data-age]")) {
    const displayAge = age(stamp.dateTime);
    if (stamp.textContent !== displayAge) stamp.textContent = displayAge;
  }
}, 1000);
setInterval(() => { if (!document.hidden) refreshPanel(); }, 15000);
document.addEventListener("visibilitychange", () => {
  updateCue();
  if (!document.hidden) refreshPanel();
});
start();
