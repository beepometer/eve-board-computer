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
  get textContent() { return this.children.map(child => child instanceof Element ? child.textContent : child).join(""); }
  set textContent(text) { this.children = [text]; }
}

function board(...responses) {
  const elements = new Map();
  const requests = [];
  let stream;
  let tick;
  let elapsed = 0;
  const location = { search: "", hash: "#event=" + id, pathname: "/" };
  const element = selector => {
    if (!elements.has(selector)) elements.set(selector, new Element(selector));
    return elements.get(selector);
  };
  class EventSource {
    constructor() { stream = this; }
    addEventListener(kind, listener) { this[kind] = listener; }
    close() {}
  }

  runInNewContext(app, {
    document: {
      querySelector: element, querySelectorAll: () => [],
      createElement: tag => new Element(tag), createElementNS: (_, tag) => new Element(tag)
    },
    Node: Element, location, URLSearchParams, EventSource,
    performance: { now: () => elapsed }, window: new Element("window"),
    history: { replaceState() { location.hash = ""; } },
    setInterval: callback => { tick = callback; },
    fetch: async path => {
      requests.push(path);
      assert.ok(responses.length, "Unexpected fetch " + path);
      const body = responses.shift();
      return { ok: typeof body !== "number", status: typeof body === "number" ? body : 200, json: async () => body };
    }
  });

  return {
    element, requests,
    status: snapshot => stream.status({ data: JSON.stringify(snapshot) }),
    advance: ms => { elapsed += ms; tick(); },
    click: label => {
      const find = node => node instanceof Element
        ? node.tag === "button" && node.textContent === label ? node : node.children.map(find).find(Boolean)
        : null;
      const button = find(element("#event"));
      assert.ok(button, label);
      button.listeners.click();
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

test("combat remains visible above event detail and after Close, with a labeled hull estimate", async () => {
  const ui = board(flight, event);
  await settled();
  assert.equal(ui.element("#flight").hidden, true);
  ui.status({ ...flight, Cue: { Tone: "scram", Title: "Scrambled", HullSeconds: 8 } });
  assert.equal(ui.element("#flight").hidden, false);
  assert.equal(ui.element("#event").hidden, false);
  assert.match(ui.element("#flight").textContent, /ScrambledHULL~8s/);
  const countdown = ui.element("#flight").children[0].children[0].children.at(-1);
  assert.equal(countdown.attributes["aria-label"], "About 8 seconds to hull");
  ui.click("Close");
  assert.equal(ui.element("#board").hidden, false);
  assert.equal(ui.element("#event").hidden, true);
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
