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
let eventRetry;
let eventRetryDelay = 1000;
let pairing = false;
let stopping;
let stopError;
let dismissGatePopover;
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
  if (!routeControls(next).some(control => control.StopRouteId === stopError)) stopError = null;
  if (reconnected) {
    void openLinkedEvent(true);
    void setupPush();
  } else render();
}

function disconnect() {
  connected = false;
  render();
}

function connectEvents() {
  const stream = events = new EventSource("/api/events");
  stream.onopen = () => { eventRetryDelay = 1000; };
  stream.addEventListener("status", event => accept(JSON.parse(event.data)));
  stream.onerror = async () => {
    if (events !== stream) return;
    disconnect();
    if (stream.readyState === EventSource.CLOSED && eventRetry == null) {
      eventRetry = setTimeout(() => {
        eventRetry = undefined;
        if (events !== stream) return;
        events = null;
        connectEvents();
      }, eventRetryDelay);
      eventRetryDelay = Math.min(eventRetryDelay * 2, 8000);
    }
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
const gateState = { camp: "CAMP", kill: "KILL", no_kills: "NO KILLS" };

const marks = {
  dock: [["path", { d: "M6 5v16c0 8 6 12 12 14 6-2 12-6 12-14V5M13 5v15c0 4 2 6 5 7 3-1 5-3 5-7V5" }]],
  offline: [["path", { d: "M18 3v13M9 9a14 14 0 1 0 18 0" }]],
  no_kills: [["circle", { cx: 18, cy: 18, r: 15 }], ["path", { d: "m10 18 6 6 11-13" }]],
  reroute: [["path", { d: "M2 28h10L25 10h8m-7-7 7 7-7 7" }]],
  warning: [["path", { d: "m18 2 16 16-16 16L2 18zM18 10v10m0 5v1" }]],
  scram: [["path", { d: "M3 12V3h9m12 0h9v9m0 12v9h-9m-12 0H3v-9m18-17-9 13h11l-8 10" }]],
  point: [["path", { d: "M3 12V3h9m12 0h9v9m0 12v9h-9m-12 0H3v-9M18 9v18M9 18h18" }]],
  fire: [["path", { d: "m2 5 8 8M2 18h9M2 31l8-8m11-9 4-9 2 9 8-3-5 7 5 7-8-3-2 9-4-9-7 3 4-7-4-7z" }]],
  hull: [["path", { d: "M18 3 6 14v14l12 5 12-5V14zM18 10v10m0 5v1" }]],
  cap: [["path", { d: "M3 9h27v18H3zm27 6h3v6h-3m-22-3h7" }]]
};

const combatCue = tone => ["scram", "point", "fire", "hull", "cap"].includes(tone);

function mark(kind) {
  if (!marks[kind]) return null;
  const ns = "http://www.w3.org/2000/svg";
  const svg = document.createElementNS(ns, "svg");
  svg.setAttribute("viewBox", "0 0 36 36");
  svg.setAttribute("aria-hidden", "true");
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
  const noKills = current?.Enabled && current.Position === "space"
    && route?.Gates.length > 0 && route.Gates.every(gate => gate.State === "no_kills");
  const idle = current?.Enabled ? position[current.Position] ?? { Title: "Position unknown" }
    : { Title: current ? "Paused" : label };
  const cue = current?.Cue ?? (noKills ? { Tone: "no_kills", Title: gateState.no_kills } : idle);
  const others = current?.OtherCues ?? [];
  const eventCombat = openedEvent ? [cue, ...others].filter(item => combatCue(item.Tone)) : [];
  const flightCue = openedEvent ? eventCombat[0] ?? idle : cue;
  const flightCues = openedEvent ? eventCombat.slice(1) : others;
  const actions = new Map(routeControls(current).map(action => [action.PilotId, action]));
  const stopFor = item => {
    if (item.Tone !== "reroute") return null;
    const pilotId = item.PilotId ?? current?.CharacterId;
    const action = actions.get(pilotId);
    if (!action?.StopRouteId) return null;
    actions.delete(pilotId);
    return action;
  };
  const primaryStop = stopFor(flightCue);
  const otherCues = flightCues.map(item => [item, stopFor(item)]);
  const receipts = [...actions.values()];
  const flightReceipts = openedEvent
    ? receipts.filter(action => eventCombat.length && action.StopRouteId)
    : route ? [] : receipts;
  $("#flight").hidden = Boolean(openedEvent && current && !eventCombat.length);
  fill("#flight", [flightCue, primaryStop, otherCues, current?.System, current?.CharacterId, flightReceipts, stopping ?? null, stopError], () =>
    [cueSlab(flightCue, current, primaryStop), ...otherCues.map(([item, stop]) => smallCue(item, stop)),
      ...flightReceipts.map(action => routeReceipt(action, current.CharacterId))]);

  $("#board").hidden = Boolean(openedEvent);
  $("#event").hidden = !openedEvent;
  if (openedEvent) {
    dismissGatePopover?.();
    const { detail, failed } = openedEvent;
    const title = detail?.Title ?? (failed ? "Event unavailable" : "Loading event");
    fill("#event", [openedEvent.id, detail, title, failed, connected], () => {
      const close = h("button", { type: "button" }, "Close");
      close.addEventListener("click", closeEvent);
      const retry = failed ? h("button", { type: "button", disabled: !connected }, "Retry") : null;
      retry?.addEventListener("click", () => void openLinkedEvent(true));
      return [
        h("div", { class: "summary" }, h("strong", {}, title), close),
        detail?.Text && detail.Text !== title ? h("p", {}, detail.Text) : null,
        detail ? h("p", { class: "muted" }, join(detail.Pilot, detail.Place, detail.Source),
          detail.At ? [" · ", h("time", { datetime: detail.At, "data-age": detail.At, "data-ago": true })] : null) : null,
        retry ? h("p", {}, retry) : null
      ];
    });
  } else {
    $("#route").hidden = !route;
    const crossing = cue.PilotId == null ? cue.Crossing : null;
    const routePilot = (cue.PilotId != null || others.some(other => other.PilotId != null)
      || receipts.some(action => action.PilotId !== current.CharacterId)) ? current.Character : null;
    fill("#route", [route, crossing, cue.Tone, routePilot, cue.Title, current?.CharacterId, receipts, stopping ?? null, stopError], () => {
      dismissGatePopover?.();
      return route ? routePanel(route, cue, crossing, routePilot, receipts, current.CharacterId) : [];
    });
    const watch = current?.Watch;
    $("#watch").hidden = !watch;
    fill("#watch", watch ?? null, () => watch ? [
      h("span", {}, `${watch.Actor} · CAMP WATCH ≤${watch.MaxJumps} JUMPS`), h("b", {}, "ARMED")
    ] : []);
  }

  for (const item of document.querySelectorAll("[data-age]"))
    item.textContent = age(item.dataset.age, now) + (item.dataset.ago != null ? " ago" : "");
}

const signedJumps = jumps => jumps == null ? null : (jumps >= 0 ? "+" : "") + jumps;
const crossingName = place => place?.replace(/ gate$/i, "");

function cynoCredit(attribution) {
  if (!attribution) return null;
  return h("details", { class: "camp-credit" }, h("summary", {}, "EVE-CYNO"),
    attribution.Sources.map(source => h("p", {}, join(source.Name, source.Url, source.License))),
    h("p", {}, attribution.Notice));
}

function cueSlab(cue, current, stop) {
  const { Tone, Title, Pilot, Detail, Place, Source, ExtraJumps } = cue;
  const delta = signedJumps(ExtraJumps);
  const combat = combatCue(Tone);
  const fitWarning = Tone === "fit-warning";
  const critical = combat && Tone !== "fire";
  const foot = combat ? [Source ? h("span", { class: "source" }, Source) : null] : {
    "fit-warning": [],
    dock: [current?.System],
    no_kills: [join(current?.System, "In space")],
    reroute: [h("span", { class: "receipt" }, join(Place, Detail) || "Avoided camp"), stop ? stopButton(stop) : null],
    "watch-warning": watchEvidence(cue),
    "waypoint-warning": [Detail ? h("strong", {}, Detail) : null,
      Place ? h("span", { class: "location", title: Place }, crossingName(Place)) : null],
    warning: [h("strong", {}, Detail), Place ? h("span", { class: "location" }, Place) : null]
  }[Tone] ?? [current?.System];
  const watch = Tone === "watch-warning";
  const compactWarning = watch || Tone === "waypoint-warning";
  return h("section", { class: ["cue", Tone, compactWarning ? "warning" : "", combat ? "combat" : "", critical ? "critical" : ""].join(" ") },
    h("div", { class: "cue-head" }, mark(fitWarning || compactWarning ? "warning" : Tone),
      h("div", { class: "cue-title" }, h("h1", {}, Title), Pilot && !watch ? h("p", { class: "cue-pilot" }, Pilot) : null),
      Pilot && watch ? h("span", { class: "watch-pilot", title: Pilot }, Pilot) : null,
      delta == null ? null : h("span", { class: "delta" }, delta, h("small", {}, "JUMPS"))),
    foot.some(Boolean) ? h("div", { class: "cue-foot" }, foot) : null, cynoCredit(cue.Attribution));
}

function smallCue(cue, stop) {
  const delta = signedJumps(cue.ExtraJumps);
  if (cue.Tone === "watch-warning") return h("div", { class: "small-cue warning watch-warning" },
    h("b", { class: "receipt" }, join(cue.Title, cue.Pilot)), h("div", { class: "cue-foot" }, watchEvidence(cue)));
  return h("div", { class: "small-cue " + (combatCue(cue.Tone) ? "combat" : cue.Tone) },
    h("span", {}, h("b", {}, join(cue.Title, cue.Pilot)), delta == null ? null : " · " + delta + " jumps"),
    stop ? stopButton(stop) : null, cynoCredit(cue.Attribution));
}

function watchEvidence(cue) {
  const distance = cue.Crossing === 1 ? "1 jump" : cue.Crossing + " jumps";
  return [h("span", { class: "receipt", title: join(cue.Place, cue.Source) }, crossingName(cue.Place)),
    h("span", { class: "watch-distance" }, distance, cue.At ? [" · ", timeAgo(cue.At, false)] : null)];
}

function routePanel(route, cue, cueCrossing, pilot, receipts, followedId) {
  const passed = route.Passed ?? 0;
  const rows = route.Gates.slice(0, combatCue(cue.Tone) ? 2 : 3).map((gate, i) => ({ gate, jump: i + 1 }));
  const crossing = cueCrossing ?? route.WatchCrossing;
  if (crossing > rows.length && route.Gates[crossing - 1]?.State === "camp")
    rows.splice(-1, 1, { gate: route.Gates[crossing - 1], jump: crossing });
  return [
    h("span", { class: pilot ? "tab route-pilot" : "tab" }, join("ROUTE", pilot)),
    route.WatchOnly ? h("span", { class: "tab setter" }, join("WATCH ONLY", route.SetBy === "You" ? null : route.SetBy))
      : route.SetBy ? h("span", { class: "tab setter", "aria-label": "Route set by " + route.SetBy }, route.SetBy) : null,
    h("header", {},
      h("div", { class: "summary" }, h("h2", {}, route.Destination),
        route.JumpsLeft == null ? h("span", { class: "unit" }, route.Issue && route.Issue !== cue.Title ? route.Issue : routeState[route.State])
          : h("div", { class: "count" }, route.JumpsLeft, h("span", { class: "unit" }, "JUMPS"))),
      receipts.map(action => routeReceipt(action, followedId))),
    route.Stops?.length ? h("div", { class: "unit" }, "Autopilot stops · " + route.Stops.join(", ")) : null,
    route.Gates.length ? routeStrip(route.Gates, passed) : null,
    ...rows.map(({ gate, jump }) => gateRow(gate, jump))
  ];
}

function routeStrip(gates, passed) {
  const note = h("div", { class: "gate-popover", id: "gate-popover", role: "status", hidden: true });
  const count = state => gates.filter(gate => gate.State === state).length;
  let selected;
  const strip = h("div", {
    class: passed + gates.length > 48 ? "strip compact" : "strip", role: "group",
    "aria-label": `${passed} jumps completed, ${gates.length} remaining, ${gates.filter(gate => gate.Checked).length} checked, ${count("camp")} camp or hostile warnings, ${count("kill")} crossings with gate kills`
  }, Array.from({ length: passed }, () => h("i", { class: "passed" })),
  gates.map((gate, index) => {
    const cls = [gate.Checked ? "checked" : gate.State, index === 0 ? "here" : ""].join(" ");
    if (gate.State !== "kill") return h("i", { class: cls });
    const detail = gate.Evidence;
    const button = h("button", { class: cls, type: "button", "aria-label": `Jump ${index + 1}, gate kill`,
      "aria-controls": note.id, "aria-expanded": "false" });
    button.addEventListener("click", () => {
      const wasOpen = selected === button;
      dismissGatePopover?.();
      if (wasOpen) return;
      selected = button;
      button.setAttribute("aria-expanded", "true");
      note.hidden = false;
      note.replaceChildren(h("b", {}, detail ? join(detail.System, detail.Gate) : gate.System),
        detail ? h("span", {}, detail.Side === "arrival" ? "After jump" : "Before jump", " · ",
          detail.At ? timeAgo(detail.At) : "Undated") : "");
      dismissGatePopover = () => {
        button.setAttribute("aria-expanded", "false");
        note.hidden = true;
        selected = null;
        dismissGatePopover = null;
      };
      render();
    });
    return button;
  }));
  return h("div", { class: "strip-wrap" }, strip, note);
}

function timeAgo(at, suffix = true) {
  return h("time", { datetime: at, "data-age": at, "data-ago": suffix });
}

function gateRow(gate, jump) {
  const evidence = gate.Evidence;
  const reported = evidence?.Kind === "intel_report";
  const status = reported ? "REPORTED" : gateState[gate.State];
  const row = h("div", { class: "gate" },
    h("span", { class: "num" }, String(jump).padStart(2, "0")),
    h("span", { class: "name" }, gate.System),
    status ? h("span", { class: "status " + gate.State }, status) : null);
  if (gate.State !== "camp" || !evidence) return row;
  const { Kills, SpanMinutes, At, Side, Source } = evidence;
  const metric = (value, unit) => h("b", {}, value ?? "–", h("small", {}, unit));
  const observed = At ? timeAgo(At, false) : null;
  return h("div", {}, row,
    h("div", { class: reported ? "evidence reported" : "evidence" },
      reported ? h("b", { class: "report-channel" }, Source)
        : [metric(Kills, "KILLS"), metric(SpanMinutes == null ? null : SpanMinutes ? SpanMinutes + "m" : "<1m", "SPAN")],
      metric(observed, "AGO"),
      metric(Side === "arrival" ? "AFTER" : "BEFORE", "JUMP")),
    cynoCredit(evidence.Attribution));
}

const routeControls = status => [status?.RouteControl, ...(status?.OtherRouteControls ?? [])].filter(Boolean);

function routeReceipt(control, followedId) {
  const { PilotId, Pilot, Destination, Stopped, ExtraJumps } = control;
  const delta = signedJumps(ExtraJumps);
  const receipt = Stopped ? "Auto reroute off" : delta == null ? null : delta + " jumps";
  return h("div", { class: "route-receipt" },
    PilotId !== followedId ? h("b", { class: "receipt" }, join(Pilot, Destination)) : null,
    receipt ? h("span", {}, receipt) : null,
    control.StopRouteId ? stopButton(control) : null);
}

function stopButton({ PilotId, Pilot, Destination, StopRouteId }) {
  const retry = stopError === StopRouteId;
  const button = h("button", { class: retry ? "stop retry" : "stop", type: "button", disabled: Boolean(stopping),
    title: retry ? "Retry stop" : null, "aria-label": join(retry ? "Retry stop" : "Stop auto rerouting", Pilot, Destination) }, "STOP");
  button.addEventListener("click", () => stopRoute(PilotId, StopRouteId));
  return button;
}

async function stopRoute(pilotId, routeId) {
  if (!connected || stopping || !snapshot?.Active) return;
  if (!routeControls(snapshot).some(control => control.PilotId === pilotId && control.StopRouteId === routeId)) return;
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
  if (eventRetry != null) clearTimeout(eventRetry);
  eventRetry = undefined;
  eventRetryDelay = 1000;
  events?.close();
  events = null;
  pairing = true;
  $("#push-bell").hidden = true;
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

function showBell(state, hint = "") {
  const bell = $("#push-bell");
  bell.hidden = pairing;
  bell.dataset.state = state;
  bell.disabled = state === "blocked" || state === "install";
  bell.title = { on: "Turn notifications off", off: "Turn notifications on",
    blocked: "Notifications blocked", install: "Add to Home Screen" }[state];
  bell.setAttribute("aria-label", bell.title);
  bell.setAttribute("aria-pressed", String(state === "on"));
  $("#push-hint").textContent = hint;
}

async function setupPush() {
  const bell = $("#push-bell");
  if (bell.dataset.preview) {
    const [state, hint] = bell.dataset.preview.split(":");
    showBell(state, hint || "");
    return;
  }
  if (!window.isSecureContext || location.protocol !== "https:" || pairing) return;
  const ios = /iP(ad|hone|od)/.test(navigator.userAgent) || navigator.platform === "MacIntel" && navigator.maxTouchPoints > 1;
  if (ios && !navigator.standalone && !matchMedia("(display-mode: standalone)").matches)
    return showBell("install", "Add to Home Screen");
  if (!("serviceWorker" in navigator) || !("PushManager" in window) || !("Notification" in window))
    return showBell("blocked", "Unavailable");
  let registration, key, subscription;
  let on = false;
  const draw = (hint = "") => {
    if (Notification.permission === "denied") showBell("blocked", "Blocked");
    else showBell(on ? "on" : "off", hint);
  };
  async function read() {
    const server = await api("/api/push/key");
    key = Uint8Array.from(atob(server.key.replace(/-/g, "+").replace(/_/g, "/")), c => c.charCodeAt(0));
    subscription = await registration.pushManager.getSubscription();
    on = !!subscription && subscription.endpoint === server.endpoint;
  }
  try {
    await navigator.serviceWorker.register("/sw.js");
    registration = await navigator.serviceWorker.ready;
    await read();
    draw();
  } catch {
    showBell("off", "Retry");
    bell.onclick = setupPush;
    return;
  }
  bell.onclick = async () => {
    bell.disabled = true;
    try {
      if (on) {
        await api("/api/push/unsubscribe", {});
        on = false;
        await subscription.unsubscribe();
        subscription = null;
      } else {
        if (await Notification.requestPermission() !== "granted") return draw();
        subscription = await registration.pushManager.getSubscription();
        const existingKey = subscription && new Uint8Array(subscription.options.applicationServerKey);
        if (existingKey && (key.length !== existingKey.length || !key.every((b, i) => b === existingKey[i]))) {
          await subscription.unsubscribe();
          subscription = null;
        }
        subscription ??= await registration.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: key });
        await api("/api/push/subscribe", subscription.toJSON());
        on = true;
      }
      draw();
    } catch {
      try { await read(); } catch { /* Keep the last confirmed state. */ }
      draw("Retry");
    }
  };
}

async function start() {
  const link = location.hash.match(/^#pair=([A-Za-z0-9_-]{43})$/);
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
document.addEventListener("click", event => {
  if (dismissGatePopover && !event.target.closest(".strip-wrap")) dismissGatePopover();
});
document.addEventListener("keydown", event => {
  if (event.key === "Escape") dismissGatePopover?.();
});

setInterval(() => {
  if (!snapshotsOnly && connected && performance.now() - received > 8000) disconnect();
  else render();
}, 1000);
start();
