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

function board(...responses) {
  const elements = new Map();
  const requests = [];
  const posts = [];
  const timers = new Map();
  let timerId = 0;
  let connections = 0;
  let stream;
  let tick;
  let elapsed = 0;
  const location = { search: "", hash: "#event=" + id, pathname: "/" };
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
    performance: { now: () => elapsed }, window: new Element("window"),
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

test("a linked event survives offline startup and can retry a failed fetch on reconnect", async () => {
  const ui = board(503, 503, event);
  await settled();
  assert.deepEqual(ui.requests, ["/api/status"]);
  assert.match(ui.element("#flight").textContent, /PC offline/);
  ui.status(flight);
  await settled();
  assert.match(ui.element("#event").textContent, /Event unavailable/);
  ui.click("Retry");
  await settled();
  assert.deepEqual(ui.requests, ["/api/status", "/api/event/" + id, "/api/event/" + id]);
  assert.match(ui.element("#event").textContent, /Demo event/);
});

test("combat and the separate hull cue remain visible above event detail and after Close", async () => {
  const ui = board(flight, event);
  await settled();
  assert.equal(ui.element("#flight").hidden, true);
  ui.status({ ...flight, Cue: { Tone: "scram", Title: "Scrambled" },
    OtherCues: [{ Tone: "hull", Title: "Hull 8 s" }] });
  assert.equal(ui.element("#flight").hidden, false);
  assert.equal(ui.element("#event").hidden, false);
  assert.match(ui.element("#flight").textContent, /Scrambled.*Hull 8 s/);
  ui.click("Close");
  assert.equal(ui.element("#board").hidden, false);
  assert.equal(ui.element("#event").hidden, true);
  assert.equal(ui.element("#flight").hidden, false);
  assert.match(ui.element("#flight").textContent, /Scrambled.*Hull 8 s/);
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
  ui.status({ ...flight, Cue: { Tone: "scram", Title: "Scrambled" } });
  assert.match(ui.element("#flight").textContent, /Scrambled/);
});

test("mute expiry is visible alongside an armed watch and clears when the mute ends", async () => {
  const ui = board(flight, event);
  await settled();
  ui.click("Close");
  ui.status({ ...flight, Watch: { Actor: "Codex", MaxJumps: 2 }, MutedUntil: "2026-11-30T12:00:05Z" });
  assert.equal(ui.element("#alert-mute").textContent, "Muted until 12:00 UTC");
  assert.match(ui.element("#watch").textContent, /ARMED/);
  ui.advance(5000);
  assert.equal(ui.element("#alert-mute").hidden, true);
  assert.match(ui.element("#watch").textContent, /ARMED/);
});

test("STOP stays with live combat on an open event and keeps retry state across status updates", async () => {
  const routeId = "16700000-0000-0000-0000-000000000011";
  const combat = {
    ...flight, CharacterId: 1, Character: "Demo Pilot", Cue: { Tone: "scram", Title: "Scrambled" },
    Route: { Destination: "Kedama", JumpsLeft: 1, Gates: [] },
    RouteControl: { PilotId: 1, Pilot: "Demo Pilot", Destination: "Kedama", StopRouteId: routeId, ExtraJumps: 2 }
  };
  const stopped = { ...combat, RouteControl: { ...combat.RouteControl, StopRouteId: null, Stopped: true } };
  const ui = board(flight, event, 503, stopped);
  await settled();
  ui.status(combat);
  assert.equal(ui.element("#board").hidden, true);
  assert.match(ui.element("#flight").textContent, /Scrambled.*STOP/);
  await ui.click("STOP", "#flight");
  ui.status(combat);
  assert.ok(ui.find("#flight", node => node.attributes["aria-label"] === "Retry stop · Demo Pilot · Kedama"));
  await ui.click("STOP", "#flight");
  assert.deepEqual(ui.posts, [{ pilotId: 1, routeId }, { pilotId: 1, routeId }]);
  assert.doesNotMatch(ui.element("#flight").textContent, /STOP/);
  assert.match(ui.element("#event").textContent, /Demo event/);
  ui.click("Close");
  assert.match(ui.element("#route").textContent, /Auto reroute off/);
});

test("the combat route shows STOP and REPORTED, with gate-kill evidence on the strip", async () => {
  const ui = board(flight, event);
  await settled();
  ui.click("Close");
  ui.status({
    ...flight, CharacterId: 1, Character: "Demo Pilot", Cue: { Tone: "scram", Title: "Scrambled" },
    RouteControl: { PilotId: 1, Pilot: "Demo Pilot", Destination: "Kedama", StopRouteId: id },
    Route: { Destination: "Kedama", JumpsLeft: 3, Gates: [
      { System: "Nisuwa", State: "camp",
        Evidence: { Kind: "intel_report", Source: "Demo Intel", Side: "arrival", At: at } },
      { System: "Nourvukaiken", State: "no_kills", Checked: true },
      { System: "Kedama", State: "kill",
        Evidence: { Kind: "gate_kill", System: "Kedama", Gate: "the Tama gate", Side: "departure", At: at } }
    ]}
  });
  assert.match(ui.element("#flight").textContent, /Scrambled/);
  assert.match(ui.element("#route").textContent, /STOP.*REPORTED.*Demo Intel/);
  const button = ui.find("#route", node => node.attributes["aria-label"] === "Jump 3, gate kill");
  const popover = ui.find("#route", node => node.id === "gate-popover");
  assert.equal(button.attributes["aria-expanded"], "false");
  button.listeners.click();
  assert.equal(button.attributes["aria-expanded"], "true");
  assert.equal(popover.hidden, false);
  assert.match(popover.textContent, /Kedama · the Tama gate.*Before jump/);
});

test("an unreported gate suppresses the NO KILLS flight cue while covered rows keep their labels", async () => {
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
  assert.match(ui.element("#route").textContent, /NisuwaNO KILLS.*NourvukaikenNO KILLS/);
  assert.match(ui.element("#flight").textContent, /^In space/);
});

test("a nonempty route with every gate checked and clear shows the NO KILLS glyph in space", async () => {
  const ui = board(flight, event);
  await settled();
  ui.click("Close");
  const route = { Destination: "Kedama", JumpsLeft: 2, Gates: [
    { System: "Nisuwa", State: "no_kills", Checked: true },
    { System: "Kedama", State: "no_kills", Checked: true }
  ] };
  ui.status({ ...flight, Route: route });
  assert.equal(ui.element("#flight").textContent, "NO KILLSTama · In space");
  const glyph = ui.find("#flight", node => node.tag === "svg");
  assert.deepEqual(glyph.children.map(shape => shape.tag), ["circle", "path"]);

  ui.status({ ...flight, Position: "docked", Route: route });
  assert.match(ui.element("#flight").textContent, /^Docked/);
  ui.status({ ...flight, Route: { ...route, Gates: [route.Gates[0], { System: "Kedama", State: "kill" }] } });
  assert.match(ui.element("#flight").textContent, /^In space/);
  ui.status({ ...flight, Route: { ...route, Gates: [] } });
  assert.match(ui.element("#flight").textContent, /^In space/);
});
