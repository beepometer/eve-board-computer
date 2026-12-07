// Run with node --test tests/WebUi/app.test.cjs.
const assert = require("node:assert/strict");
const { readFileSync } = require("node:fs");
const { test } = require("node:test");
const { runInNewContext } = require("node:vm");
const { join } = require("node:path");

const app = readFileSync(join(__dirname, "../../src/EveBoardComputer/WebUi/wwwroot/app.js"), "utf8");
const id = "36aacdca8a364867a0a1b76d8d5cae97";
const at = "2026-11-30T12:00:00Z";
const flight = { Active: true, Enabled: true, At: at, Position: "space", System: "Tama" };
const event = { Title: "Demo event", Text: "Gate camp", At: at };

class Element {
  constructor(tag) {
    this.tag = tag;
    this.children = [];
    this.dataset = {};
    this.attributes = {};
    this.listeners = {};
    this.classList = { toggle() {} };
  }

  append(...children) { this.children.push(...children); }
  replaceChildren(...children) { this.children = children; }
  setAttribute(key, value) { this.attributes[key] = value; }
  addEventListener(name, listener) { this.listeners[name] = listener; }
  get id() { return this.attributes.id; }
  get textContent() { return this.children.map(child => child instanceof Element ? child.textContent : child).join(""); }
  set textContent(text) { this.children = [text]; }
}

function board(...responses) { return browserBoard({}, ...responses); }

function browserBoard(browser, ...responses) {
  const elements = new Map();
  const requests = [];
  const posts = [];
  const timers = new Map();
  let timerId = 0;
  let connections = 0;
  let stream;
  let tick;
  let elapsed = 0;
  const location = { protocol: browser.protocol, search: "", hash: "#event=" + id, pathname: "/" };
  const element = selector => {
    if (!elements.has(selector)) elements.set(selector, new Element(selector));
    return elements.get(selector);
  };
  class EventSource {
    static OPEN = 1;
    static CLOSED = 2;
    constructor() { stream = this; connections++; }
    addEventListener(kind, listener) { this[kind] = listener; }
    close() { this.readyState = EventSource.CLOSED; }
  }

  runInNewContext(app, {
    document: {
      querySelector: element, querySelectorAll: () => [], addEventListener() {},
      createElement: tag => new Element(tag), createElementNS: (_, tag) => new Element(tag)
    },
    Node: Element, location, URLSearchParams, EventSource,
    performance: { now: () => elapsed }, window: Object.assign(new Element("window"), browser.window),
    navigator: browser.navigator, Notification: browser.window?.Notification,
    matchMedia: () => ({ matches: false }), atob,
    history: { replaceState() { location.hash = ""; } },
    setInterval: callback => { tick = callback; },
    setTimeout: (callback, delay) => {
      timers.set(++timerId, { callback, due: elapsed + delay });
      return timerId;
    },
    clearTimeout: id => timers.delete(id),
    fetch: async (path, options) => {
      requests.push(path);
      if (options.method === "POST") posts.push(JSON.parse(options.body));
      assert.ok(responses.length, "Unexpected fetch " + path);
      const body = responses.shift();
      return { ok: typeof body !== "number", status: typeof body === "number" ? body : 200, json: async () => body };
    }
  });

  function find(selector, predicate) {
    const visit = node => node instanceof Element
      ? predicate(node) ? node : node.children.map(visit).find(Boolean)
      : null;
    return visit(element(selector));
  }

  return {
    element, requests, posts, find,
    connections: () => connections,
    streamRejected: () => { stream.close(); return stream.onerror(); },
    status: snapshot => stream.status({ data: JSON.stringify(snapshot) }),
    advance: ms => {
      elapsed += ms;
      for (const [id, { callback, due }] of timers) {
        if (due > elapsed) continue;
        timers.delete(id);
        callback();
      }
      tick();
    },
    click: (label, selector = "#event") => {
      const button = find(selector, node => node.tag === "button" && node.textContent === label);
      assert.ok(button, label);
      return button.listeners.click();
    }
  };
}

const settled = () => new Promise(resolve => setImmediate(resolve));

test("arrival in space uses the calm banner and clears on the next status", async () => {
  const ui = board(flight, event);
  await settled();
  ui.click("Close");
  ui.status({ ...flight, Cue: { Title: "Arrived", Text: "In space." } });
  const cue = ui.find("#flight", node => node.attributes.class === "cue detour");
  assert.equal(cue?.textContent, "ArrivedIn space.");
  ui.status({ ...flight, Position: "docked" });
  assert.equal(ui.element("#flight").hidden, true);
});

test("a linked event survives offline startup and can retry a failed fetch on reconnect", async () => {
  const ui = board(503, 503, event);
  await settled();
  assert.deepEqual(ui.requests, ["/api/status"]);
  assert.match(ui.element("#flight").textContent, /Not watchingComputer unreachable/);
  ui.status(flight);
  await settled();
  assert.match(ui.element("#event").textContent, /Event unavailable/);
  ui.click("Retry");
  await settled();
  assert.deepEqual(ui.requests, ["/api/status", "/api/event/" + id, "/api/event/" + id]);
  assert.match(ui.element("#event").textContent, /Demo event/);
});

test("combat and its hull countdown remain visible above event detail and after Close", async () => {
  const ui = board(flight, event);
  await settled();
  assert.equal(ui.element("#flight").hidden, true);
  ui.status({ ...flight, Cue: { Title: "Tackled", Text: "Scram · Hostile Pilot · Svipul", HullSeconds: 8 } });
  assert.equal(ui.element("#flight").hidden, false);
  assert.equal(ui.element("#event").hidden, false);
  assert.match(ui.element("#flight").textContent, /Tackled.*Hull gone in 8 s/);
  ui.click("Close");
  assert.equal(ui.element("#board").hidden, false);
  assert.equal(ui.element("#event").hidden, true);
  assert.equal(ui.element("#flight").hidden, false);
  assert.match(ui.element("#flight").textContent, /Tackled.*Hull gone in 8 s/);
});

test("a closed live stream reconnects after backoff and accepts fresh updates", async () => {
  const ui = board(flight, event, flight, flight);
  await settled();
  ui.click("Close");
  await ui.streamRejected();
  ui.advance(999);
  assert.equal(ui.connections(), 1);
  ui.advance(1);
  assert.equal(ui.connections(), 2);
  await ui.streamRejected();
  ui.advance(1999);
  assert.equal(ui.connections(), 2);
  ui.advance(1);
  assert.equal(ui.connections(), 3);
  ui.status({ ...flight, Cue: { Title: "Tackled", Text: "Scram · Hostile Pilot" } });
  assert.match(ui.element("#flight").textContent, /Tackled/);
});

test("mute expiry is visible and clears without a headline", async () => {
  const ui = board(flight, event);
  await settled();
  ui.click("Close");
  ui.status({ ...flight, MutedUntil: "2026-11-30T12:00:05Z" });
  assert.equal(ui.element("#alert-mute").textContent, "Muted until 12:00 UTC");
  assert.equal(ui.element("#flight").hidden, true);
  ui.advance(5000);
  assert.equal(ui.element("#alert-mute").hidden, true);
});

test("the detour action stays under combat and retries without undoing the waypoints", async () => {
  const routeId = "16700000-0000-0000-0000-000000000011";
  const route = { Destination: "Kedama", JumpsLeft: 1, Gates: [] };
  const combat = {
    ...flight, CharacterId: 1, Character: "Demo Pilot", Cue: { Title: "Tackled", Text: "Scram · Hostile" },
    OtherCues: [{ Title: "Detour set", Text: "Around Tama, +2 jumps." }],
    Route: route,
    RouteControl: { PilotId: 1, Pilot: "Demo Pilot", Destination: "Kedama", StopRouteId: routeId }
  };
  const stopped = { ...combat, OtherCues: [], RouteControl: { ...combat.RouteControl, StopRouteId: null, Stopped: true } };
  const ui = board(flight, event, 503, stopped);
  await settled();
  ui.status(combat);
  assert.equal(ui.element("#board").hidden, true);
  assert.match(ui.element("#flight").textContent, /Tackled.*Detour set.*Stop reroutes/);
  await ui.click("Stop reroutes", "#flight");
  ui.status(combat);
  assert.ok(ui.find("#flight", node => node.attributes["aria-label"] === "Retry stopping reroutes · Demo Pilot · Kedama"));
  await ui.click("Retry stop", "#flight");
  assert.deepEqual(ui.posts, [{ pilotId: 1, routeId }, { pilotId: 1, routeId }]);
  assert.equal(ui.element("#flight").textContent, "TackledScram · Hostile");
  assert.match(ui.element("#event").textContent, /Demo event/);
  ui.click("Close");
  assert.match(ui.element("#route").textContent, /Kedama1jump left/);
});

test("only problem gates have rows and kill details expand between the strip and rows", async () => {
  const ui = board(flight, event);
  await settled();
  ui.click("Close");
  ui.status({
    ...flight, Cue: { Title: "Tackled", Text: "Scram · Hostile Pilot" },
    Route: { Destination: "Kedama", JumpsLeft: 4, Gates: [
      { System: "Nisuwa", State: "camp",
        Evidence: { Kind: "intel_report", Source: "Demo Intel", Side: "arrival", At: at } },
      { System: "Nourvukaiken", State: "no_kills", Checked: true },
      { System: "Onatoh", State: "unreported" },
      { System: "Kedama", State: "kill",
        Evidence: { Kind: "gate_kill", System: "Kedama", Gate: "the Tama gate", Side: "departure", At: at, Kills: 2, SpanMinutes: 6 } }
    ]}
  });
  const route = ui.element("#route");
  assert.match(route.textContent, /NisuwaReported in Demo Intel/);
  assert.doesNotMatch(route.textContent, /Nourvukaiken|Onatoh|REPORTED|NO KILLS/);
  const strip = ui.find("#route", node => node.attributes.role === "group");
  assert.equal(strip.attributes["aria-label"],
    "0 jumps completed, 4 remaining, 1 checked, 1 camp or hostile warnings, 1 crossings with gate kills");
  const button = ui.find("#route", node => node.attributes["aria-label"] === "Jump 4, gate kill");
  const popover = ui.find("#route", node => node.id === "gate-popover");
  assert.equal(button.attributes["aria-expanded"], "false");
  button.listeners.click();
  assert.equal(button.attributes["aria-expanded"], "true");
  assert.equal(popover.hidden, false);
  assert.match(popover.textContent, /Kedama · the Tama gate.*this side of the gate/);
  assert.match(popover.textContent, /2 observed kills in 6 min/);
  assert.equal(route.children[1].children[1], popover);
  assert.equal(route.children[2].attributes.class, "gate");
  button.listeners.click();
  assert.equal(popover.hidden, true);
});

test("a single smartbomb pod camp shows what happened, when and on which side", async () => {
  const ui = board(flight, event);
  await settled();
  ui.click("Close");
  ui.status({ ...flight, Route: { Destination: "Sakht", JumpsLeft: 1, Gates: [
    { System: "Van", State: "camp", Evidence: { Kind: "likely_camp", At: at, Side: "arrival", Kills: 1,
      KillDetail: "Smartbombed pod" } }
  ] } });
  const row = ui.find("#route", node => node.attributes.class === "gate");
  assert.match(row.textContent, /Smartbombed pod, .*, far side of the gate\./);
  assert.ok(ui.find("#route", node => node.attributes.datetime === at));
});

test("clear and unchecked routes have no headline, even when autopilot needs re-engaging", async () => {
  const ui = board(flight, event);
  await settled();
  ui.click("Close");
  const route = { Destination: "Kedama", JumpsLeft: 3, Gates: [
    { System: "Nisuwa", State: "no_kills", Checked: true },
    { System: "Nourvukaiken", State: "no_kills", Checked: true },
    { System: "Kedama", State: "unreported" }
  ] };
  ui.status({ ...flight, Route: route });
  const strip = ui.find("#route", node => node.attributes.role === "group");
  assert.deepEqual(strip.children.map(cell => cell.attributes.class.trim()), ["checked here", "checked", "unreported"]);
  assert.equal(ui.element("#route").textContent, "Kedama3jumps left");
  assert.equal(ui.element("#flight").hidden, true);
  ui.status({ ...flight, Route: { ...route, AutopilotOff: true,
    Gates: route.Gates.map(gate => ({ ...gate, State: "no_kills", Checked: true })) } });
  assert.equal(ui.element("#flight").hidden, true);
  assert.equal(ui.element("#route").textContent, "Kedama3jumps leftAutopilot off. Re-engage.");

  const waypoint = "Autopilot off at Tierijev. Board waypoint. Re-engage. Uncheck Disable Autopilot at each Waypoint in EVE.";
  ui.status({ ...flight, Route: { ...route, AutopilotOff: true, WaypointStop: waypoint } });
  assert.equal(ui.element("#flight").hidden, true);
  assert.equal(ui.element("#route").textContent, "Kedama3jumps left" + waypoint);

  ui.status({ ...flight, Route: { Destination: "Dodixie", State: "approaching", Gates: [] } });
  assert.equal(ui.element("#flight").hidden, true);
  assert.equal(ui.element("#route").textContent, "DodixieApproaching destination");

  ui.status({ ...flight, Position: "docked" });
  assert.equal(ui.element("#flight").hidden, true);
  assert.equal(ui.element("#position").textContent, "DockedTama");
  ui.status(flight);
  assert.equal(ui.element("#position").textContent, "UndockedTama");
});

test("all six headings render in server priority order, with alt pilot names in the second line", async () => {
  const ui = board(flight, event);
  await settled();
  ui.click("Close");
  const cues = [
    { Title: "Tackled", Text: "Point · Hostile Pilot", Pilot: "Demo Hauler", PilotId: 2, CapSeconds: 36 },
    { Title: "Under fire", Text: "Other Hostile", HullSeconds: 8 },
    { Title: "Camp ahead", Text: "Kronsur, next gate", Instruction: "Autopilot stopped. Hold." },
    { Title: "Detour set", Text: "Around Amamake, +2 jumps.", Pilot: "Demo Scout", PilotId: 3 },
    { Title: "No charges", Text: "Small Capacitor Booster II" }
  ];
  ui.status({ ...flight, Cue: cues[0], OtherCues: cues.slice(1), Character: "Demo Pilot",
    Route: { Destination: "Kedama", JumpsLeft: 1, Gates: [] } });
  assert.deepEqual(ui.element("#flight").children.map(cue => cue.children[0].textContent), cues.map(cue => cue.Title));
  assert.match(ui.element("#flight").textContent, /TackledDemo Hauler · Point · Hostile PilotCap empty in 36 s/);
  assert.match(ui.element("#flight").textContent, /Under fireDemo Pilot · Other HostileHull gone in 8 s/);
  assert.match(ui.element("#flight").textContent, /Detour setDemo Scout · Around Amamake/);
  assert.match(ui.element("#route").textContent, /^Demo Pilot/);

  ui.status({ ...flight, Cue: cues[0], Enabled: false });
  assert.equal(ui.element("#flight").textContent, "Not watchingBoard paused");
  ui.status({ ...flight, Cue: cues[0], Active: false });
  assert.equal(ui.element("#flight").textContent, "Not watchingComputer unreachable");
  for (const [position, text] of [["offline", "Pilot offline"], ["unknown", "Position unknown"], ["no_pilot", "No pilot"]]) {
    ui.status({ ...flight, Position: position, Cue: { Title: "Not watching", Text: text } });
    assert.equal(ui.element("#flight").textContent, "Not watching" + text);
  }
  ui.status({ ...flight, Cue: { Title: "In space" } });
  assert.equal(ui.element("#flight").hidden, true);
});

test("autopilot waiting shows the confirmation cue until the server clears it", async () => {
  const ui = board(flight, event);
  await settled();
  ui.click("Close");
  const waiting = { Title: "Autopilot waiting", Text: "Confirm in EVE." };
  ui.status({ ...flight, Cue: waiting });
  assert.equal(ui.element("#flight").textContent, "Autopilot waitingConfirm in EVE.");
  ui.status({ ...flight, Cue: null });
  assert.equal(ui.element("#flight").hidden, true);
});

test("an HTTPS phone opts in and out explicitly and restores the confirmed subscription", async () => {
  const key = "BA"; // Test push manager accepts a sample byte.
  const endpoint = "https://fcm.googleapis.com/fcm/send/demo";
  const push = { endpoint, options: { applicationServerKey: Uint8Array.of(4).buffer },
    toJSON: () => ({ endpoint, keys: { p256dh: "demo", auth: "auth" } }),
    unsubscribe: async () => { current = null; return true; } };
  let current = null, registrations = 0, prompts = 0;
  const pushManager = {
    getSubscription: async () => current,
    subscribe: async options => {
      assert.equal(options.userVisibleOnly, true);
      assert.deepEqual([...options.applicationServerKey], [4]);
      return current = push;
    }
  };
  const browser = { protocol: "https:",
    window: { isSecureContext: true, PushManager: {}, Notification: {
      permission: "granted", requestPermission: async () => { prompts++; return "granted"; }
    } },
    navigator: { userAgent: "Chrome", serviceWorker: {
      register: async path => { assert.equal(path, "/sw.js"); registrations++; },
      ready: Promise.resolve({ pushManager })
    } } };
  const ui = browserBoard(browser, flight, event, { key, endpoint: null }, {}, {});
  await settled();
  const bell = ui.element("#push-bell");
  assert.equal(registrations, 1);
  assert.equal(prompts, 0);
  assert.equal(bell.dataset.state, "off");
  await bell.onclick();
  assert.equal(bell.dataset.state, "on");
  assert.deepEqual(ui.posts[0], push.toJSON());
  const reopened = browserBoard(browser, flight, event, { key, endpoint });
  await settled();
  assert.equal(reopened.element("#push-bell").dataset.state, "on");
  await bell.onclick();
  assert.equal(bell.dataset.state, "off");
  assert.equal(current, null);
  assert.equal(prompts, 1);
  assert.deepEqual(ui.requests.slice(-2), ["/api/push/subscribe", "/api/push/unsubscribe"]);
});

test("iOS requires Home Screen before registration, and LAN has no bell", async () => {
  for (const protocol of ["http:", "https:"]) {
    const ui = browserBoard({ protocol, window: { isSecureContext: protocol === "https:" },
      navigator: { userAgent: "iPhone" } }, flight, event);
    await settled();
    const bell = ui.element("#push-bell");
    assert.deepEqual(ui.requests, ["/api/status", "/api/event/" + id]);
    if (protocol === "https:") {
      assert.equal(bell.disabled, true);
      assert.equal(ui.element("#push-hint").textContent, "Add to Home Screen");
    } else assert.equal(bell.dataset.state, undefined);
  }
});

test("notification clicks reuse the board, restrict event links and open a closed board", async () => {
  const sw = readFileSync(join(__dirname, "../../src/EveBoardComputer/WebUi/wwwroot/sw.js"), "utf8");
  const handlers = {};
  const origin = "https://board.demo.ts.net";
  let shown, target, focused = false, windows = [];
  const self = {
    location: { origin }, addEventListener: (kind, callback) => { handlers[kind] = callback; },
    registration: { showNotification: async (title, options) => { shown = { title, ...options }; } },
    clients: { matchAll: async () => windows, openWindow: async url => { target = url; } }
  };
  runInNewContext(sw, { self, URL });
  let work;
  const waitUntil = promise => { work = promise; };
  const link = "/#event=" + id;
  for (const url of [link, "https://elsewhere.example"]) {
    handlers.push({ data: { json: () => ({ title: "Alert", body: "Demo Pilot", tag: "gate", link: url }) }, waitUntil });
    await work;
    assert.equal(shown.tag, "gate");
    assert.equal(shown.body, "Demo Pilot");
    handlers.notificationclick({ notification: { data: shown.data, close() {} }, waitUntil });
    await work;
    assert.equal(target, origin + (url === link ? link : "/"));
    windows = [{ url: origin + "/", navigate: async url => { target = url; return { focus: () => { focused = true; } }; } }];
  }
  assert.equal(focused, true);
});
