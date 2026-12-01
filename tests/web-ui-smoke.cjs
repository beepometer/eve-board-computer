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

test('phone startup, PIN and QR pairing, route cue, and reroute stop', { timeout: 120_000 }, async () => {
  const demo = JSON.parse(await readFile(join(web, 'Demo/demo.json'), 'utf8'));
  const reroute = { ...demo.phone, ...demo['phone-states'].reroute };
  const qrSecret = 'a'.repeat(43);
  const pairedWith = [];
  const stopped = [];
  const streams = new Set();
  const status = () => stopped.length === 0 ? reroute : { ...reroute, ...demo['phone-states'].stopped };
  const writeStatus = res => res.write(`event: status\ndata: ${JSON.stringify(status())}\n\n`);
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
          streams.add(res);
          res.on('close', () => streams.delete(res));
          res.writeHead(200, { 'Content-Type': 'text/event-stream' });
          writeStatus(res);
          return;
        }
        if (req.method === 'POST' && pathname === '/api/route/stop') {
          stopped.push(await body());
          streams.forEach(writeStatus);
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
    await Promise.all([subscribed(), page.getByRole('button', { name: 'Pair', exact: true }).click()]);
    await page.getByRole('heading', { name: 'Rerouted' }).waitFor();
    await page.getByRole('button', { name: 'Stop auto rerouting' }).click();
    await page.getByRole('button', { name: 'Stop auto rerouting' }).waitFor({ state: 'hidden' });
    assert.deepEqual(stopped, [{ pilotId: reroute.CharacterId, routeId: reroute.StopRouteId }]);

    await page.context().clearCookies();
    await page.goto('about:blank');
    stopped.length = 0;
    await Promise.all([subscribed(), page.goto(`${url}#pair=${qrSecret}`, { waitUntil: 'domcontentloaded' })]);
    await page.getByRole('heading', { name: 'Rerouted' }).waitFor();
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
