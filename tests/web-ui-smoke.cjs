const assert = require('node:assert/strict');
const { readFile } = require('node:fs/promises');
const { createServer } = require('node:http');
const { join } = require('node:path');
const { test } = require('node:test');
const { chromium } = require('playwright');

const web = join(__dirname, '../src/EveBoardComputer/WebUi');
const contentTypes = {
  '.html': 'text/html',
  '.css': 'text/css',
  '.js': 'text/javascript',
  '.svg': 'image/svg+xml',
  '.webmanifest': 'application/manifest+json',
};

test('phone pairing, live stream recovery after 429, and reroute stop', { timeout: 120_000 }, async () => {
  const demo = JSON.parse(await readFile(join(web, 'Demo/demo.json'), 'utf8'));
  const reroute = { ...demo.phone, ...demo['phone-states']['detour-set'] };
  reroute.Route = demo['phone-routes'][reroute.Route];
  const expectedStop = { pilotId: reroute.RouteControl.PilotId, routeId: reroute.RouteControl.StopRouteId };
  assert.equal(expectedStop.pilotId, reroute.CharacterId);
  assert.match(expectedStop.routeId, /^[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/i);
  assert.notEqual(expectedStop.routeId, '00000000-0000-0000-0000-000000000000');
  const qrSecret = 'a'.repeat(43);
  const pairedWith = [];
  const streams = new Set();
  let eventAttempts = 0;
  let routeStopped = false;
  const status = () => routeStopped ? { ...reroute, ...demo['phone-states'].stopped } : reroute;
  const writeStatus = (res, next = status()) => res.write(`event: status\ndata: ${JSON.stringify(next)}\n\n`);
  const server = createServer(async (req, res) => {
    const { pathname } = new URL(req.url, 'http://localhost');
    const json = (status, body) => res.writeHead(status, { 'Content-Type': 'application/json' }).end(JSON.stringify(body));
    const body = async () => {
      let json = '';
      for await (const chunk of req) json += chunk;
      return JSON.parse(json);
    };
    try {
      if (req.method === 'POST' && pathname === '/api/pair') {
        const { pin } = await body();
        pairedWith.push(pin);
        if (pin !== '0427' && pin !== qrSecret) return json(401, {});
        res.setHeader('Set-Cookie', 'demo=paired; HttpOnly; SameSite=Strict; Path=/');
        return json(200, { ok: true });
      }
      if (pathname.startsWith('/api/')) {
        if (req.headers.cookie !== 'demo=paired') return json(401, {});
        if (pathname === '/api/status') return json(200, status());
        if (pathname === '/api/events') {
          if (++eventAttempts === 1) return json(429, {});
          streams.add(res);
          res.on('close', () => streams.delete(res));
          res.writeHead(200, { 'Content-Type': 'text/event-stream' });
          writeStatus(res, eventAttempts === 2 ? { ...status(), Cue: { Title: 'Tackled', Text: 'Scram · Hostile Pilot' } } : status());
          return;
        }
        if (req.method === 'POST' && pathname === '/api/route/stop') {
          const { pilotId, routeId } = await body();
          if (pilotId !== expectedStop.pilotId || routeId !== expectedStop.routeId) return json(409, {});
          routeStopped = true;
          streams.forEach(res => writeStatus(res));
          return json(200, status());
        }
        return json(404, {});
      }
      const file = pathname === '/' ? 'index.html' : pathname.slice(1);
      if (!/^[a-z.-]+$/.test(file)) return res.writeHead(404).end();
      const type = contentTypes[file.slice(file.lastIndexOf('.'))];
      if (!type) return res.writeHead(404).end();
      const data = await readFile(join(web, 'wwwroot', file));
      res.writeHead(200, { 'Content-Type': type }).end(data);
    } catch (error) {
      res.writeHead(error.code === 'ENOENT' ? 404 : 500).end();
    }
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const url = `http://127.0.0.1:${server.address().port}/`;
  let browser;
  try {
    browser = await chromium.launch({
      ...(process.env.EVEBC_BROWSER ? { executablePath: process.env.EVEBC_BROWSER } : {}),
    });
    const page = await browser.newPage({ viewport: { width: 400, height: 860 } });
    page.setDefaultTimeout(10_000);
    const errors = [];
    const subscribed = () => page.waitForResponse(res => res.url().endsWith('/api/events') && res.ok());
    page.on('pageerror', error => errors.push(error.message));
    await page.goto(url, { waitUntil: 'domcontentloaded' });
    await page.getByRole('heading', { name: 'Pair device' }).waitFor();
    await page.getByRole('textbox', { name: 'PIN' }).fill('0427');
    await Promise.all([
      page.waitForResponse(res => res.url().endsWith('/api/events') && res.status() === 429),
      subscribed(),
      page.getByRole('button', { name: 'Pair', exact: true }).click(),
    ]);
    await page.getByRole('heading', { name: 'Tackled', exact: true }).waitFor();
    assert.equal(eventAttempts, 2);
    const gateCase = demo['phone-states']['tackled-gate-kill'];
    const gateRoute = demo['phone-routes'][gateCase.Route];
    const gates = gateRoute.Gates.map(gate => gate.Evidence?.At ? { ...gate, Evidence: {
      ...gate.Evidence, At: new Date(Date.parse(reroute.At) + Number(gate.Evidence.At.slice(1)) * 1000).toISOString()
    } } : gate);
    streams.forEach(res => writeStatus(res, { ...status(), ...gateCase, Route: { ...gateRoute, Gates: gates } }));
    const kill = page.getByRole('button', { name: 'Jump 4, gate kill' });
    await kill.waitFor();
    for (const width of [400, 320]) {
      await page.setViewportSize({ width, height: 860 });
      await kill.click();
      const note = page.locator('#gate-popover');
      const firstGate = page.locator('#route .gate').first();
      const noteBox = await note.boundingBox();
      const gateBox = await firstGate.boundingBox();
      assert.ok(noteBox.y + noteBox.height <= gateBox.y);
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth), width);
      await page.keyboard.press('Escape');
      await note.waitFor({ state: 'hidden' });
    }
    await page.setViewportSize({ width: 400, height: 860 });
    streams.forEach(res => writeStatus(res));
    const cue = page.locator('#flight .cue.detour');
    await cue.getByRole('heading', { name: 'Detour set', exact: true }).waitFor();
    const [response] = await Promise.all([
      page.waitForResponse(res => res.url().endsWith('/api/route/stop') && res.request().method() === 'POST'),
      cue.getByRole('button', { name: /^Stop reroutes/ }).click(),
    ]);
    assert.deepEqual(response.request().postDataJSON(), expectedStop);
    assert.equal(response.status(), 200);
    await cue.waitFor({ state: 'hidden' });
    await page.getByRole('heading', { name: 'Hek', exact: true }).waitFor();
    await page.getByRole('button', { name: /^Stop reroutes/ }).waitFor({ state: 'hidden' });

    await page.context().clearCookies();
    await page.goto('about:blank');
    routeStopped = false;
    await Promise.all([subscribed(), page.goto(`${url}#pair=${qrSecret}`, { waitUntil: 'domcontentloaded' })]);
    await page.getByRole('heading', { name: 'Detour set' }).waitFor();
    assert.equal(new URL(page.url()).hash, '');
    assert.deepEqual(pairedWith, ['0427', qrSecret]);
    assert.deepEqual(errors, []);
  } finally {
    try { await browser?.close(); } finally {
      await new Promise(resolve => {
        server.close(resolve);
        server.closeAllConnections();
      });
    }
  }
});
