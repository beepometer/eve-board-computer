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
const age = (at, now) => {
  const mins = Math.max(0, Math.floor((now - stamp(at)) / 60000));
  if (mins < 1) return "<1m";
  if (mins < 60) return mins + "m";
  if (mins < 1440) return Math.floor(mins / 60) + "h";
  return Math.floor(mins / 1440) + "d";
};
const time = new Intl.DateTimeFormat("en-GB", { timeZone: "UTC", hour: "2-digit", minute: "2-digit" });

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
const eventHash = hash => /^#event=([a-f0-9]{32}|[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12})$/i.exec(hash)?.[1];

async function openLinkedEvent(retry = false) {
  const id = eventHash(location.hash);
  if (pairing) return;
  if (id !== openedEvent?.id) openedEvent = id ? { id } : undefined;
  const request = openedEvent;
  if (!request || !connected || request.loading || request.detail || (request.failed && !retry)) {
    render();
    return;
  }
  request.loading = true;
  request.failed = false;
  render();
  try {
    const detail = await api("/api/event/" + id);
    if (openedEvent === request && id === eventHash(location.hash)) request.detail = detail;
  } catch (error) {
    if (openedEvent !== request || id !== eventHash(location.hash)) return;
    if (error instanceof Unauthorized) return showPair();
    request.failed = true;
  } finally {
    request.loading = false;
  }
  if (openedEvent === request) render();
}

function closeEvent() {
  history.replaceState(null, "", location.pathname + location.search);
  void openLinkedEvent();
}

function accept(next) {
  if (connected && snapshot && stamp(next.At) < stamp(snapshot.At)) return;
  const reconnected = !connected;
  snapshot = next;
  connected = true;
  received = performance.now();
  if (stopError !== next.StopRouteId) stopError = null;
  if (reconnected) void openLinkedEvent(true);
  else render();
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

const position = {
  docked: { Title: "Docked", Tone: "dock" },
  space: { Title: "In space" },
  offline: { Title: "Pilot offline", Tone: "offline" },
  no_pilot: { Title: "No pilot" }
};
const routeState = { off_route: "Off route", paused: "Paused", pending: "Awaiting position", unavailable: "Unavailable" };
const gateState = { camp: "CAMP", kill: "KILL", clear: "CLEAR" };

const marks = {
  dock: [["path", { d: "M6 5v16c0 8 6 12 12 14 6-2 12-6 12-14V5M13 5v15c0 4 2 6 5 7 3-1 5-3 5-7V5" }]],
  offline: [["path", { d: "M18 3v13M9 9a14 14 0 1 0 18 0" }]],
  clear: [["circle", { cx: 18, cy: 18, r: 15 }], ["path", { d: "m10 18 6 6 11-13" }]],
  reroute: [["path", { d: "M2 28h10L25 10h8m-7-7 7 7-7 7" }]],
  warning: [["path", { d: "m18 2 16 16-16 16L2 18zM18 10v10m0 5v1" }]],
  scram: [["path", { d: "M3 12V3h9m12 0h9v9m0 12v9h-9m-12 0H3v-9m18-17-9 13h11l-8 10" }]],
  point: [["path", { d: "M3 12V3h9m12 0h9v9m0 12v9h-9m-12 0H3v-9M18 9v18M9 18h18" }]],
  fire: [["path", { d: "m2 5 8 8M2 18h9M2 31l8-8m11-9 4-9 2 9 8-3-5 7 5 7-8-3-2 9-4-9-7 3 4-7-4-7z" }]],
  web: [["path", { d: "M18 3 31 10.5v15L18 33 5 25.5v-15L18 3v30M5 10.5l26 15M5 25.5l26-15" }]],
  neut: [["path", { d: "M3 9h27v18H3zm27 6h3v6h-3m-20-3h13" }]]
};

const combatCue = tone => tone === "scram" || tone === "point" || tone === "fire";

function mark(kind, label) {
  if (!marks[kind]) return null;
  const ns = "http://www.w3.org/2000/svg";
  const svg = document.createElementNS(ns, "svg");
  svg.setAttribute("viewBox", "0 0 36 36");
  if (label) {
    svg.setAttribute("role", "img");
    svg.setAttribute("aria-label", label);
  } else {
    svg.setAttribute("aria-hidden", "true");
  }
  for (const [tag, attrs] of marks[kind]) {
    const shape = document.createElementNS(ns, tag);
    for (const [name, value] of Object.entries(attrs)) shape.setAttribute(name, value);
    svg.append(shape);
  }
  return svg;
}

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
  const now = snapshot ? stamp(snapshot.At) + performance.now() - received : Date.now();
  const label = !connected ? (snapshot ? "Disconnected" : "PC offline") : current ? "" : "PC inactive";
  $("#connection").classList.toggle("online", Boolean(current));
  const connectionLabel = $("#connection-label");
  const connectionText = current ? "Connected" : label;
  if (connectionLabel.textContent !== connectionText) connectionLabel.textContent = connectionText;
  $("#utc").textContent = time.format(now) + " UTC";

  const mute = $("#alert-mute");
  const muteText = current?.MutedUntil && stamp(current.MutedUntil) > now
    ? "Muted until " + time.format(stamp(current.MutedUntil)) + " UTC" : "";
  mute.hidden = !muteText;
  if (mute.textContent !== muteText) mute.textContent = muteText;

  const route = current?.Route;
  const clear = current?.Enabled && current.Position === "space"
    && route?.Gates[0]?.State === "clear" && !route.Gates.some(gate => gate.State === "camp" || gate.State === "kill");
  const idle = current?.Enabled ? position[current.Position] ?? { Title: "Position unknown" }
    : { Title: current ? "Paused" : label };
  const cue = current?.Cue ?? (clear ? { Tone: "clear", Title: "Clear" } : idle);
  const stop = cue.Tone === "reroute" ? cue.StopRouteId ?? current?.StopRouteId : null;
  const others = current?.OtherCues ?? [];
  const eventCombat = [cue, ...others].filter(item => combatCue(item.Tone));
  const eventCue = eventCombat[0] ?? idle;
  $("#flight").hidden = Boolean(openedEvent && current && !eventCombat.length);
  fill("#flight", [Boolean(openedEvent), cue, others, current?.System, stop, Boolean(stopping), stopError], () =>
    openedEvent ? [cueSlab(eventCue, current), ...eventCombat.slice(1).map(other => smallCue(other, current))]
      : [cueSlab(cue, current, stop), ...others.map(other => smallCue(other, current))]);

  $("#board").hidden = Boolean(openedEvent);
  $("#event").hidden = !openedEvent;
  if (openedEvent) {
    const { detail, failed } = openedEvent;
    const title = detail?.Title ?? (failed ? "Event unavailable" : "Loading event");
    fill("#event", [openedEvent.id, detail, title, failed, connected], () => {
      const close = h("button", { type: "button" }, "Close");
      close.addEventListener("click", closeEvent);
      const retry = failed ? h("button", { type: "button", disabled: !connected }, "Retry") : null;
      retry?.addEventListener("click", () => void openLinkedEvent(true));
      return [
        h("div", { class: "summary" }, h("strong", {}, title), close),
        detail?.Text ? h("p", {}, detail.Text) : null,
        detail ? h("p", { class: "muted" }, join(detail.Pilot, detail.Place, detail.Source),
          detail.At ? [" · ", h("time", { datetime: detail.At, "data-age": detail.At, "data-ago": true })] : null) : null,
        retry ? h("p", {}, retry) : null
      ];
    });
  } else {
    $("#route").hidden = !route;
    const crossing = cue.PilotId == null ? cue.Crossing : null;
    const routePilot = (cue.PilotId != null || others.some(other => other.PilotId != null)) ? current.Character : null;
    fill("#route", [route, crossing, cue.Tone, routePilot], () =>
      route ? routePanel(route, cue.Tone, crossing, routePilot) : []);
    const watch = current?.Watch;
    $("#watch").hidden = !watch;
    fill("#watch", watch ?? null, () => watch ? [
      h("span", {}, `${watch.Actor} · CAMP WATCH ≤${watch.MaxJumps} JUMPS`), h("b", {}, "ARMED")
    ] : []);
  }

  for (const item of document.querySelectorAll("[data-age]"))
    item.textContent = age(item.dataset.age, now) + (item.dataset.ago != null ? " ago" : "");
}

function cueSlab(cue, current, stop) {
  const { Tone, Title, Pilot, Detail, Place, Source, ExtraJumps, HullSeconds, Webbed, Neuted } = cue;
  const delta = ExtraJumps == null ? null : (ExtraJumps >= 0 ? "+" : "") + ExtraJumps;
  const combat = combatCue(Tone);
  const fitWarning = Tone === "fit-warning";
  const critical = combat && (Tone !== "fire" || HullSeconds != null);
  const foot = combat ? [
    Source ? h("span", { class: "source" }, Source) : null,
    Webbed || Neuted ? h("span", { class: "combat-marks" },
      Webbed ? mark("web", "Webbed") : null, Neuted ? mark("neut", "Neuted") : null) : null
  ] : {
    "fit-warning": [],
    dock: [current?.System],
    clear: [join(current?.System, "In space")],
    reroute: [h("span", { class: "receipt" }, join(Place, Detail) || "Avoided camp"), stop ? stopButton(cue.PilotId ?? current.CharacterId, stop) : null],
    warning: [h("strong", {}, Detail), Place ? h("span", { class: "location" }, Place) : null]
  }[Tone] ?? [current?.System];
  return h("section", { class: ["cue", Tone, combat ? "combat" : "", critical ? "critical" : ""].join(" ") },
    h("div", { class: "cue-head" }, mark(fitWarning ? "warning" : Tone),
      h("div", { class: "cue-title" }, h("h1", {}, Title), Pilot ? h("p", { class: "cue-pilot" }, Pilot) : null),
      delta == null ? null : h("span", { class: "delta" }, delta, h("small", {}, "JUMPS")),
      HullSeconds == null ? null : h("span", { class: "hull-seconds", role: "img",
        "aria-label": `About ${HullSeconds} seconds to hull` }, h("small", {}, "HULL"), "~" + HullSeconds + "s")),
    foot.some(Boolean) ? h("div", { class: "cue-foot" }, foot) : null);
}

function smallCue(cue, current) {
  const delta = cue.ExtraJumps == null ? null : (cue.ExtraJumps >= 0 ? "+" : "") + cue.ExtraJumps;
  return h("div", { class: "small-cue " + (combatCue(cue.Tone) ? "combat" : cue.Tone) },
    h("span", {}, h("b", {}, join(cue.Title, cue.Pilot)), delta == null ? null : " · " + delta + " jumps"),
    cue.StopRouteId ? stopButton(cue.PilotId ?? current.CharacterId, cue.StopRouteId) : null);
}

function routePanel(route, tone, cueCrossing, pilot) {
  const passed = route.Passed ?? 0;
  const rows = route.Gates.slice(0, combatCue(tone) ? 2 : 3).map((gate, i) => ({ gate, jump: i + 1 }));
  const crossing = cueCrossing ?? route.WatchCrossing;
  if (crossing > rows.length && route.Gates[crossing - 1]?.State === "camp")
    rows.splice(-1, 1, { gate: route.Gates[crossing - 1], jump: crossing });
  return [
    h("span", { class: pilot ? "tab route-pilot" : "tab" }, join("ROUTE", pilot)),
    route.SetBy ? h("span", { class: "tab setter", "aria-label": "Route set by " + route.SetBy }, route.SetBy) : null,
    h("div", { class: "summary" }, h("h2", {}, route.Destination),
      route.JumpsLeft == null ? h("span", { class: "unit" }, routeState[route.State])
        : h("div", { class: "count" }, route.JumpsLeft, h("span", { class: "unit" }, "JUMPS"))),
    route.Gates.length ? h("div", {
      class: passed + route.Gates.length > 48 ? "strip compact" : "strip", role: "img",
      "aria-label": `${passed} jumps completed, ${route.Gates.length} remaining, ${route.Gates.filter(gate => gate.DisplayState === "clear").length} checked, ${route.Gates.filter(gate => gate.DisplayState === "camp").length} camps`
    }, Array.from({ length: passed }, () => h("i", { class: "passed" })),
    route.Gates.map((gate, index) => h("i", {
      class: [gate.DisplayState, index === 0 ? "here" : ""].join(" ")
    }))) : null,
    ...rows.map(({ gate, jump }) => gateRow(gate, jump))
  ];
}

function gateRow(gate, jump) {
  const status = gateState[gate.DisplayState];
  const row = h("div", { class: "gate" },
    h("span", { class: "num" }, String(jump).padStart(2, "0")),
    h("span", { class: "name" }, gate.System),
    status ? h("span", { class: "status " + gate.DisplayState }, status) : null);
  if (!gate.Camp) return row;
  const { Kills, SpanMinutes, At, Side } = gate.Camp;
  const metric = (value, unit) => h("b", {}, value ?? "–", h("small", {}, unit));
  return h("div", {}, row,
    h("div", { class: "evidence" },
      metric(Kills, "KILLS"), metric(SpanMinutes == null ? null : SpanMinutes ? SpanMinutes + "m" : "<1m", "SPAN"),
      metric(At ? h("time", { datetime: At, "data-age": At }) : null, "AGO"),
      metric(Side === "arrival" ? "AFTER" : "BEFORE", "JUMP")));
}

function stopButton(pilotId, stopId) {
  const button = h("button", { class: "stop", type: "button", "aria-label": "Stop auto rerouting",
    disabled: Boolean(stopping) }, stopError === stopId ? "RETRY" : "STOP");
  button.addEventListener("click", () => stopRoute(pilotId, stopId));
  return button;
}

async function stopRoute(pilotId, routeId) {
  if (!connected || stopping || !snapshot) return;
  const cues = [snapshot.Cue, ...(snapshot.OtherCues ?? [])];
  if (!cues.some(cue => cue?.Tone === "reroute" && (cue.PilotId ?? snapshot.CharacterId) === pilotId
    && (cue.StopRouteId ?? (cue === snapshot.Cue ? snapshot.StopRouteId : null)) === routeId)) return;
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
  connected = false;
  snapshot = null;
  openedEvent = undefined;
  $("#flight").hidden = true;
  $("#alert-mute").hidden = true;
  $("#board").hidden = true;
  $("#event").hidden = true;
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
  } catch (error) {
    if (error instanceof Unauthorized) return showPair();
    disconnect();
    void openLinkedEvent();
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
