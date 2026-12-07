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
  if (mins < 1) return "just now";
  if (mins < 60) return mins + " min ago";
  if (mins < 1440) {
    const hours = Math.floor(mins / 60);
    return hours + (hours === 1 ? " hour ago" : " hours ago");
  }
  const days = Math.floor(mins / 1440);
  return days + (days === 1 ? " day ago" : " days ago");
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

const bannerStyles = new Map([
  ["Tackled", "tackle"], ["Under fire", "fire"], ["Camp ahead", "camp"],
  ["Autopilot waiting", "waiting"],
  ["Detour set", "detour"], ["Arrived", "detour"], ["No charges", "charges"], ["Not watching", "unavailable"]
]);
const routeState = {
  off_route: "Off route", paused: "Route watch paused", pending: "Awaiting position",
  approaching: "Approaching destination", unavailable: "Route unavailable"
};
const marks = {
  docked: [["path", { d: "M6 5v16c0 8 6 12 12 14 6-2 12-6 12-14V5M13 5v15c0 4 2 6 5 7 3-1 5-3 5-7V5" }]],
  space: [["path", { d: "M18 4 30 29 18 24 6 29z" }]],
  detour: [["path", { d: "M2 28h10L25 10h8m-7-7 7 7-7 7" }]],
  camp: [["path", { d: "m18 2 16 16-16 16L2 18zM18 10v10m0 5v1" }]],
  tackle: [["path", { d: "M3 12V3h9m12 0h9v9m0 12v9h-9m-12 0H3v-9m18-17-9 13h11l-8 10" }]],
  fire: [["path", { d: "m2 5 8 8M2 18h9M2 31l8-8m11-9 4-9 2 9 8-3-5 7 5 7-8-3-2 9-4-9-7 3 4-7-4-7z" }]]
};

const combatCue = cue => cue.Title === "Tackled" || cue.Title === "Under fire";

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
  const current = connected ? snapshot : null;
  const watching = current?.Active && current.Enabled;
  const now = snapshot ? stamp(snapshot.At) + performance.now() - received : Date.now();
  $("#connection").classList.toggle("online", Boolean(current?.Active));
  const connectionLabel = $("#connection-label");
  const connectionText = current?.Active ? "Connected" : "Computer unreachable";
  if (connectionLabel.textContent !== connectionText) connectionLabel.textContent = connectionText;
  $("#utc").textContent = time.format(now) + " UTC";

  const mute = $("#alert-mute");
  const muteText = watching && current.MutedUntil && stamp(current.MutedUntil) > now
    ? "Muted until " + time.format(stamp(current.MutedUntil)) + " UTC" : "";
  mute.hidden = !muteText;
  if (mute.textContent !== muteText) mute.textContent = muteText;

  const route = current?.Route;
  const cues = !watching
    ? [{ Title: "Not watching", Text: current?.Active ? "Board paused" : "Computer unreachable" }]
    : [current.Cue, ...(current.OtherCues ?? [])].filter(cue => cue && bannerStyles.has(cue.Title));
  const shown = openedEvent ? cues.filter(cue => combatCue(cue) || cue.Title === "Not watching"
    || cue.Title === "Detour set" && cues.some(combatCue)) : cues;
  const hasAlt = cues.some(cue => cue.PilotId != null);
  const banners = shown.map(cue => [cue, cue.Title === "Detour set"
    ? routeControls(current).find(control => control.PilotId === (cue.PilotId ?? current.CharacterId) && control.StopRouteId)
    : null]);
  $("#flight").hidden = banners.length === 0;
  const followed = hasAlt ? current?.Character : null;
  fill("#flight", [banners, followed, stopping ?? null, stopError], () =>
    banners.map(([cue, stop], index) => banner(cue, stop, index !== 0, followed)));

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
          detail.At ? [" · ", timeAgo(detail.At)] : null) : null,
        retry ? h("p", {}, retry) : null
      ];
    });
  } else {
    $("#route").hidden = !route;
    const system = watching && !route && ["docked", "space", "located"].includes(current.Position) ? current.System : null;
    $("#position").hidden = !system;
    const phase = { docked: "Docked", space: "Undocked" }[current?.Position];
    fill("#position", [system, current?.Position], () => system
      ? [mark(current.Position), phase ? h("span", { class: "sr-only" }, phase) : null, system] : []);
    const endShown = watching && route?.State === "off_route"
      && cues.some(cue => cue.PilotId == null && cue.Title === "Not watching");
    fill("#route", [route ?? null, followed, endShown], () => {
      dismissGatePopover?.();
      return route ? routePanel(route, followed, endShown) : [];
    });
  }

  for (const item of document.querySelectorAll("[data-age]"))
    item.textContent = age(item.dataset.age, now);
}

function cynoCredit(attribution) {
  if (!attribution) return null;
  return h("details", { class: "camp-credit" }, h("summary", {}, "EVE-CYNO"),
    attribution.Sources.map(source => h("p", {}, join(source.Name, source.Url, source.License))),
    h("p", {}, attribution.Notice));
}

function banner(cue, stop, compact, followed) {
  const pilot = cue.Pilot ?? followed;
  const line = join(pilot, cue.Text);
  const style = bannerStyles.get(cue.Title);
  return h("section", { class: "cue " + style + (compact ? " compact-cue" : "") },
    h("div", { class: "cue-head" }, compact ? null : mark(cue.Title === "Arrived" ? "space" : style),
      h(compact ? "h2" : "h1", {}, cue.Title)),
    line ? h("p", { class: "cue-text" }, line) : null,
    cue.Instruction ? h("p", {}, cue.Instruction) : null,
    cue.HullSeconds != null ? h("p", { class: "countdown" }, `Hull gone in ${cue.HullSeconds} s`) : null,
    cue.CapSeconds != null ? h("p", { class: "countdown" },
      cue.CapSeconds === 0 ? "Capacitor empty" : `Cap empty in ${cue.CapSeconds} s`) : null,
    stop ? stopButton(stop) : null, cynoCredit(cue.Attribution));
}

function routePanel(route, pilot, endShown) {
  return [
    h("header", {},
      pilot ? h("p", { class: "route-pilot" }, pilot) : null,
      h("div", { class: "summary" }, h("h2", {}, route.Destination),
        route.JumpsLeft == null ? null : h("div", { class: "count" }, route.JumpsLeft,
          h("span", { class: "unit" }, route.JumpsLeft === 1 ? "jump left" : "jumps left"))),
      endShown ? null : h("p", { class: "route-note" }, routeState[route.State]),
      route.AutopilotOff ? h("p", { class: "route-note" }, route.WaypointStop ?? "Autopilot off. Re-engage.") : null),
    route.Gates.length ? routeStrip(route.Gates, route.Passed ?? 0) : null,
    ...route.Gates.filter(gate => gate.State === "camp" || gate.State === "kill").map(gateRow)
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
        h("span", {}, gateSentence(gate)));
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

function timeAgo(at) {
  return h("time", { datetime: at, "data-age": at });
}

function gateSentence(gate) {
  const evidence = gate.Evidence;
  if (!evidence) return gate.State === "kill" ? "Kill reported at this gate." : "Camp reported at this gate.";
  const { Kind, Kills, SpanMinutes, At, Side, Source, KillDetail } = evidence;
  const side = Side === "arrival" ? "far side of the gate" : "this side of the gate";
  const when = At ? timeAgo(At) : null;
  if (Kind === "intel_report")
    return [Source ? "Reported in " + Source : "Reported", when ? [" ", when] : null, ", ", side, "."].flat();
  if (Kills > 0) {
    const count = KillDetail ?? Kills + (Kills === 1 ? " observed kill" : " observed kills");
    const span = SpanMinutes == null ? "" : SpanMinutes === 0 ? " in under 1 min" : ` in ${SpanMinutes} min`;
    return [count + span, when ? [Kills === 1 ? ", " : ", last ", when] : null, ", ", side, "."].flat();
  }
  const event = Kind === "gate_kill" ? "Kill reported" : "Camp reported";
  return [event, when ? [" ", when] : null, ", ", side, "."].flat();
}

function gateRow(gate) {
  return h("div", { class: "gate" },
    h("b", { class: "name" }, gate.System),
    h("p", {}, gateSentence(gate)), cynoCredit(gate.Evidence?.Attribution));
}

const routeControls = status => [status?.RouteControl, ...(status?.OtherRouteControls ?? [])].filter(Boolean);

function stopButton({ PilotId, Pilot, Destination, StopRouteId }) {
  const retry = stopError === StopRouteId;
  const button = h("button", { class: retry ? "stop retry" : "stop", type: "button", disabled: Boolean(stopping),
    "aria-label": join(retry ? "Retry stopping reroutes" : "Stop reroutes", Pilot, Destination) },
    retry ? "Retry stop" : "Stop reroutes");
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
    $("#pair-msg").textContent = error instanceof Unauthorized ? "Invalid or expired PIN" : "Computer unreachable";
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
