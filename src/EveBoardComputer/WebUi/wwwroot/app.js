"use strict";

const $ = (selector, root = document) => root.querySelector(selector);

function h(tag, attrs, ...children) {
  const element = document.createElement(tag);
  for (const [key, value] of Object.entries(attrs))
    if (value != null && value !== false) element.setAttribute(key, value === true ? "" : value);
  for (const child of children.flat())
    if (child != null && child !== false) element.append(child instanceof Node ? child : String(child));
  return element;
}

const stamp = value => Date.parse(/^\d{4}-\d{2}-\d{2}T[\d:.]+$/.test(value) ? value + "Z" : value);
const join = (...parts) => parts.filter(Boolean).join(" · ");
const jumps = (count, signed = false) => (signed && count >= 0 ? "+" : "") + count
  + (Math.abs(count) === 1 ? " jump" : " jumps");
const age = (at, now) => {
  const mins = Math.max(0, Math.floor((now - stamp(at)) / 60000));
  if (mins < 1) return "<1m ago";
  if (mins < 60) return mins + "m ago";
  if (mins < 1440) return Math.floor(mins / 60) + "h ago";
  return Math.floor(mins / 1440) + "d ago";
};
const time = new Intl.DateTimeFormat(undefined, { timeZone: "UTC", hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
const date = new Intl.DateTimeFormat(undefined, { timeZone: "UTC", month: "short", day: "numeric" });

class Unauthorized extends Error {}
async function api(path, body) {
  const response = await fetch(path, body === undefined ? { cache: "no-store" } : {
    method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body)
  });
  if (response.status === 401) throw new Unauthorized();
  if (!response.ok) throw new Error("Request failed");
  return response.json();
}

const query = new URLSearchParams(location.search);
const snapshotsOnly = query.has("nolive");
let snapshot = null;
let received = 0;
let connected = false;
let events;
let pairing = false;
let stopping;
let stopError;
let openedEvent;
let eventDetail;
const eventHash = hash => /^#event=([a-f0-9]{32}|[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12})$/i.exec(hash)?.[1];

async function openLinkedEvent() {
  const id = eventHash(location.hash);
  if (pairing || id === openedEvent) return;
  openedEvent = id;
  eventDetail = null;
  render();
  if (!id) return;
  try {
    const detail = await api("/api/event/" + id);
    if (openedEvent === id && id === eventHash(location.hash) && !pairing) eventDetail = detail;
  } catch (error) {
    if (openedEvent !== id || id !== eventHash(location.hash)) return;
    if (error instanceof Unauthorized) return showPair();
    eventDetail = { Title: "Event unavailable" };
  }
  render();
}

function closeEvent() {
  history.replaceState(null, "", location.pathname + location.search);
  void openLinkedEvent();
}

function accept(next) {
  if (connected && snapshot && stamp(next.At) < stamp(snapshot.At)) return;
  snapshot = next;
  connected = true;
  received = performance.now();
  if (stopError !== next.StopRouteId) stopError = null;
  render();
}

function disconnect() {
  connected = false;
  render();
}

function connectEvents() {
  const stream = events = new EventSource("/api/events");
  stream.addEventListener("status", event => accept(JSON.parse(event.data)));
  stream.onerror = async () => {
    if (events !== stream) return;
    disconnect();
    try {
      const next = await api("/api/status");
      if (events === stream && stream.readyState !== EventSource.OPEN) accept(next);
    } catch (error) {
      if (events === stream && error instanceof Unauthorized) showPair();
    }
  };
}

const position = { docked: "Docked", space: "In space", offline: "Pilot offline", no_pilot: "No pilot" };
const routeState = { off_route: "Off route", paused: "Paused", pending: "Awaiting position", unavailable: "Unavailable" };
const evidenceKind = { likely_camp: "Likely camp", possible_camp: "Possible camp", gate_kill: "Gate kill",
  intel_report: "Hostiles reported", intel_clear: "Clear report" };
const feedState = { live: "Live", late: "Late", gap: "Gap", unavailable: "Unavailable", off: "Off" };
const watchState = { armed: "Armed", paused: "Paused", waiting: "Waiting" };
const watchDelivery = { both: "Desktop + Phone", desktop: "Desktop", phone: "Phone" };

function fill(id, value, draw) {
  const slot = $(id);
  const key = JSON.stringify(value);
  if (slot.dataset.content === key) return;
  slot.dataset.content = key;
  slot.replaceChildren(...draw().filter(child => child != null));
}

function render() {
  if (pairing) return;
  const current = connected && snapshot?.Active ? snapshot : null;
  const elapsed = performance.now() - received;
  const now = snapshot ? stamp(snapshot.At) + elapsed : Date.now();
  const label = !connected ? (snapshot ? "Disconnected" : "PC offline") : current ? "" : "PC inactive";
  const connection = $("#connection");
  connection.classList.toggle("online", Boolean(current));
  const connectionLabel = $("#connection-label");
  const connectionText = current ? "Connected" : label;
  if (connectionLabel.textContent !== connectionText) connectionLabel.textContent = connectionText;
  $("#delivery-mute").hidden = !current?.MutedUntil || stamp(current.MutedUntil) <= now;

  const cue = current?.Cue;
  const stopId = current?.StopRouteId;
  const stopHere = Boolean(stopId && !current.Route && (cue?.Tone === "reroute" || cue?.Title === "Reroute failed"));
  const idle = current
    ? join(current.Enabled ? position[current.Position] : "Paused", current.System) || "Position unknown"
    : label;
  fill("#flight", [cue, idle, current?.Character, stopHere && stopId, stopHere && stopping, stopHere && stopError, !!snapshot], () => {
    const extra = cue?.ExtraJumps;
    const title = cue ? join(cue.Title, extra == null ? null : jumps(extra, true)) : idle;
    return [h("section", { class: "flight " + (cue?.Tone || "idle") },
      h("div", { class: "flight-content" },
        h("h1", {}, title),
        cue?.Source || cue?.Place ? h("p", { class: "flight-source" }, cue.Source || cue.Place) : null,
        h("p", { class: "muted flight-meta" },
          current ? join(current.Character, cue && (cue.Source ? cue.Place : current.System))
            : snapshot ? h("span", { "data-updated": true }, "") : null,
          cue?.At ? [" · ", h("time", { datetime: cue.At, "data-age": cue.At })] : null)),
      stopHere ? stopButton(current) : null)];
  });

  $("#event").hidden = !eventDetail;
  fill("#event", eventDetail ?? null, () => {
    if (!eventDetail) return [];
    const close = h("button", { class: "btn", type: "button", "aria-label": "Close event" }, "Close");
    close.addEventListener("click", closeEvent);
    return [
      h("div", { class: "route-head" }, h("h2", {}, eventDetail.Title), close),
      eventDetail.Text ? h("p", {}, eventDetail.Text) : null,
      h("p", { class: "muted" }, join(eventDetail.Pilot, eventDetail.Place, eventDetail.Source),
        eventDetail.At ? [" · ", h("time", { datetime: eventDetail.At, "data-age": eventDetail.At })] : null)
    ];
  });

  const watched = current?.Route;
  const routeSlot = $("#route");
  routeSlot.hidden = !watched && (!stopId || stopHere);
  const openKeys = new Set([...routeSlot.querySelectorAll("details[open]")].map(gate => gate.dataset.gate));
  const focused = document.activeElement?.parentElement?.dataset.gate;
  fill("#route", [current?.CharacterId, current?.System, watched, !stopHere && stopId, !stopHere && stopping, !stopHere && stopError], () => [
    watched ? h("div", { class: "route-head" },
      h("div", {}, h("h2", {}, "Route"), h("strong", { class: "destination" }, watched.Destination),
        watched.SetBy ? h("p", { class: "muted attribution" }, "Set by " + watched.SetBy) : null),
      h("div", { class: "route-state" }, watched.JumpsLeft == null
        ? routeState[watched.State] : jumps(watched.JumpsLeft))) : null,
    watched?.Issue ? h("p", { class: "muted issue" }, watched.Issue) : null,
    watched?.Gates.length ? h("div", { class: "gates" }, watched.Gates.map((gate, index) => {
      const key = [current.CharacterId, current.System, watched.Destination, index, gate.System].join("/");
      return gateRow(gate, watched.Feed, key, openKeys.has(key));
    })) : null,
    !stopHere && stopId ? h("div", { class: "route-stop" }, stopButton(current)) : null
  ]);
  if (focused && document.activeElement === document.body)
    [...routeSlot.querySelectorAll("details")].find(gate => gate.dataset.gate === focused)?.firstElementChild.focus({ preventScroll: true });

  const tripWatches = current?.TripWatches ?? [];
  $("#trip-watches").hidden = tripWatches.length === 0;
  fill("#trip-watches", tripWatches, () => [
    h("h2", {}, "Trip watches"),
    h("ul", { class: "trip-watch-list" }, tripWatches.map(rule => h("li", {},
      h("div", { class: "route-head" },
        h("strong", {}, "Fresh camp · ≤ " + jumps(rule.MaxJumps)),
        h("span", { class: "route-state " + rule.State }, watchState[rule.State])),
      h("p", { class: "muted" }, join(rule.Actor, watchDelivery[rule.Delivery]), " · Trip end or ",
        h("time", { datetime: rule.ExpiresAt, "data-due": rule.ExpiresAt })),
      rule.LastMatch ? h("p", { class: "muted watch-match" }, join(rule.LastMatch.Place, rule.LastMatch.Source), " · ",
        h("time", { datetime: rule.LastMatch.EvidenceAt, "data-age": rule.LastMatch.EvidenceAt })) : null)))
  ]);

  $("#soon").hidden = !current?.Soon.length;
  fill("#soon", current?.Soon ?? [], () => [
    h("h2", {}, "Soon"),
    h("ul", { class: "timer-list" }, (current?.Soon ?? []).map(item => h("li", { class: "timer" },
      h("div", {}, h("strong", {}, item.Label),
        h("p", { class: "muted" }, join(item.Pilot, item.Subject))),
      item.At ? h("time", { class: item.Kind === "courier_overdue" ? "overdue" : "", datetime: item.At, "data-due": item.At }) : null)))
  ]);

  $("#rules").hidden = !current?.WatchRules.length;
  fill("#rules", current?.WatchRules ?? [], () => [
    h("h2", {}, "Watch rules"),
    h("ul", { class: "rules-list" }, (current?.WatchRules ?? []).map(rule => h("li", {}, rule)))
  ]);

  for (const item of document.querySelectorAll("[data-age]")) item.textContent = age(item.dataset.age, now);
  for (const item of document.querySelectorAll("[data-updated]")) item.textContent = "Updated " + age(snapshot.At, now);
  for (const item of document.querySelectorAll("[data-due]")) updateTimer(item, now);
}

function gateRow(gate, feed, key, open) {
  const state = gate.State === "gap" && feed?.State === "late" ? "late" : gate.State;
  const feedBadge = ["gap", "late"].includes(feed?.State) ? "Feed " + feed.State : null;
  return h("details", { class: "gate", "data-gate": key, open },
    h("summary", {},
      h("span", { class: "gate-node", "aria-hidden": "true" }),
      h("strong", {}, gate.System),
      h("span", { class: "gate-state " + state }, state),
      h("span", { class: "chevron", "aria-hidden": "true" })),
    h("div", { class: "evidence" },
      gate.Reports.map(report => h("div", { class: "report" },
        h("div", { class: "report-head" },
          h("strong", {}, evidenceKind[report.Kind]),
          report.At ? h("time", { class: "muted", datetime: report.At, "data-age": report.At }) : null),
        h("p", { class: "muted" }, join(report.System, report.Gate, report.Side)),
        h("p", { class: "muted" }, join(report.Source,
          report.Coverage === feedBadge ? null : report.Coverage)),
        report.Evidence ? h("p", { class: "report-detail" }, report.Evidence) : null,
        report.Elsewhere && report.ElsewhereAt ? h("p", { class: "muted" },
          "Attacker sighting · " + report.Elsewhere + " · ",
          h("time", { datetime: report.ElsewhereAt, "data-age": report.ElsewhereAt })) : null)),
      gate.Reports.length ? null : h("p", { class: "muted" }, "No gate reports"),
      feed ? h("p", { class: "feed muted " + feed.State }, join("Killfeed", feedState[feed.State]),
        feed.Through ? [" · ", h("time", { datetime: feed.Through, "data-age": feed.Through })] : null) : null));
}

function updateTimer(item, now) {
  const when = stamp(item.dataset.due);
  const mins = Math.ceil((when - now) / 60000);
  item.title = date.format(when) + " · " + time.format(when) + " UTC";
  item.textContent = mins <= 0 ? time.format(when) + " UTC"
    : mins < 60 ? mins + "m"
    : mins < 1440 ? Math.floor(mins / 60) + "h " + (mins % 60 ? mins % 60 + "m" : "")
    : date.format(when) + " · " + time.format(when);
}

function stopButton(current) {
  const stopId = current.StopRouteId;
  const button = h("button", { class: "btn stop", type: "button", "aria-label": "Stop auto rerouting",
    disabled: Boolean(stopping) }, "Stop");
  button.addEventListener("click", () => stopRoute(current.CharacterId, stopId));
  return h("div", { class: "stop-control" }, button,
    stopError === stopId ? h("p", { class: "overdue", role: "status" }, "Stop failed") : null);
}

async function stopRoute(pilotId, routeId) {
  if (!connected || stopping || snapshot?.CharacterId !== pilotId || snapshot.StopRouteId !== routeId) return;
  stopping = routeId;
  stopError = null;
  render();
  try {
    accept(await api("/api/route/stop", { pilotId, routeId }));
  } catch (error) {
    if (error instanceof Unauthorized) showPair();
    else stopError = routeId;
  } finally {
    stopping = null;
    render();
  }
}

function showPair() {
  events?.close();
  events = null;
  pairing = true;
  openedEvent = undefined;
  eventDetail = null;
  $("#board").hidden = true;
  $("#pair").hidden = false;
  $("#connection").hidden = true;
}

async function start() {
  const link = location.hash.match(/^#pair=([0-9]{4})$/);
  if (link) {
    history.replaceState(null, "", location.pathname + location.search);
    try { await api("/api/pair", { pin: link[1] }); } catch { /* Status determines whether pairing succeeded. */ }
  }
  const scenario = query.get("scenario");
  try {
    const next = await api(scenario ? "/api/status?scenario=" + encodeURIComponent(scenario) : "/api/status");
    pairing = false;
    $("#board").hidden = false;
    $("#pair").hidden = true;
    $("#connection").hidden = false;
    accept(next);
    void openLinkedEvent();
  } catch (error) {
    if (error instanceof Unauthorized) return showPair();
    disconnect();
  }
  if (!snapshotsOnly && !events) connectEvents();
}

$("#pair-form").addEventListener("submit", async event => {
  event.preventDefault();
  const form = event.currentTarget;
  const button = $("button", form);
  button.disabled = true;
  $("#pair-msg").textContent = "";
  try {
    await api("/api/pair", { pin: $("#pair-pin").value });
    form.reset();
    await start();
  } catch (error) {
    $("#pair-msg").textContent = error instanceof Unauthorized ? "Invalid or expired PIN" : "PC offline";
  } finally {
    button.disabled = false;
  }
});

window.addEventListener("hashchange", () => void openLinkedEvent());

setInterval(() => {
  if (!snapshotsOnly && connected && performance.now() - received > 8000) disconnect();
  else render();
}, 1000);
start();
