// Run with: node --test bff/scripts/lib/stack.test.mjs
// startStack needs the Release builds (npm run build; dotnet build bff/BffHost.sln -c Release).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { connect } from 'node:net';
import { existsSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { chromium } from 'playwright';
import { appRoutes, resolveRoutes, startStack, httpStatus, assertOnRoute, UI_XHR, STACK_PORTS, DIST_DIR } from './stack.mjs';

const fixture = fileURLToPath(new URL('./fixtures/app.routes.fixture.ts', import.meta.url));

function listening(port) {
  return new Promise((resolve) => {
    const socket = connect({ port, host: '127.0.0.1' });
    socket.once('connect', () => { socket.destroy(); resolve(true); });
    socket.once('error', () => resolve(false));
  });
}

test('appRoutes lists routed pages with their guard and skips redirects and the wildcard', () => {
  assert.deepEqual(appRoutes(fixture), [
    { path: 'sign-in', guard: 'none' },
    { path: 'home', guard: 'guest' },
    { path: 'ledger/:id', guard: 'guest' },
    { path: 'vault', guard: 'auth' },
  ]);
});

test('appRoutes reads the app routes file by default', () => {
  const routes = appRoutes();
  assert.ok(routes.length > 0);
  assert.ok(routes.every((r) => ['guest', 'auth', 'none'].includes(r.guard)));
});

test('resolveRoutes follows the first link on a visited page to fill a parameterized path', async () => {
  const server = createServer((req, res) => {
    res.writeHead(200, { 'content-type': 'text/html' });
    res.end(req.url === '/list' ? '<a href="/elsewhere/1">x</a><a href="/ledger/42">a</a><a href="/ledger/43">b</a>' : '<p>page</p>');
  });
  await new Promise((r) => server.listen(0, '127.0.0.1', r));
  const origin = `http://127.0.0.1:${server.address().port}`;
  const browser = await chromium.launch();
  try {
    const page = await browser.newPage();
    const resolved = await resolveRoutes(page, origin, [
      { path: 'list', guard: 'none' },
      { path: 'ledger/:id', guard: 'guest' },
      { path: 'orphan/:id', guard: 'auth' },
    ], { allowUnresolved: true });
    assert.deepEqual(resolved, [
      { path: 'list', pattern: 'list', guard: 'none', parameterized: false },
      { path: 'ledger/42', pattern: 'ledger/:id', guard: 'guest', parameterized: true },
    ]);
  } finally {
    await browser.close();
    await new Promise((r) => server.close(r));
  }
});

test('resolveRoutes fails by default when a parameterized route resolves to nothing', async () => {
  const browser = await chromium.launch();
  try {
    const page = await browser.newPage();
    await page.setContent('<p>no links</p>');
    await assert.rejects(
      resolveRoutes(page, 'about:blank', [{ path: 'orphan/:id', guard: 'auth' }]),
      /No page leads to orphan\/:id/,
    );
  } finally {
    await browser.close();
  }
});

test('assertOnRoute names a lost sign-in when a guard bounced the page', () => {
  const page = (url) => ({ url: () => url });
  assertOnRoute(page('https://x/roster'), 'roster');
  assert.throws(() => assertOnRoute(page('https://x/sign-in?returnUrl=%2Froster'), 'roster'), /session was lost/);
  assert.throws(() => assertOnRoute(page('https://x/home'), 'roster'), /browser is on \/home/);
});

test('resolveRoutes clicks a control that opens a record when the row carries no link', async () => {
  const server = createServer((req, res) => {
    res.writeHead(200, { 'content-type': 'text/html' });
    res.end(req.url === '/roster' ? '<button onclick="location.href=\'/hero/7\'" aria-label="Edit Bob">e</button>' : '<p>page</p>');
  });
  await new Promise((r) => server.listen(0, '127.0.0.1', r));
  const origin = `http://127.0.0.1:${server.address().port}`;
  const browser = await chromium.launch();
  try {
    const resolved = await resolveRoutes(await browser.newPage(), origin, [
      { path: 'roster', guard: 'none' },
      { path: 'hero/:id', guard: 'none' },
    ]);
    assert.deepEqual(resolved.map((r) => r.path), ['roster', 'hero/7']);
  } finally {
    await browser.close();
    await new Promise((r) => server.close(r));
  }
});

test('startStack serves the app, the API and the session endpoint, and stop leaves nothing listening', { timeout: 180_000 }, async () => {
  const dbFile = join(tmpdir(), `jig-stack-test-${process.pid}.db`);
  const stack = await startStack({ dist: DIST_DIR, dbFile, seed: true });
  try {
    assert.equal(await httpStatus(`${stack.apiOrigin}/api/public/ping`), 200);
    assert.equal(await httpStatus(`${stack.bffOrigin}/bff/session`, UI_XHR), 200);
    assert.ok(await listening(STACK_PORTS.bff));
    assert.ok(await listening(STACK_PORTS.api));
    assert.ok(await listening(STACK_PORTS.idp));
  } finally {
    await stack.stop();
  }
  for (const [name, port] of Object.entries(STACK_PORTS)) {
    assert.equal(await listening(port), false, `${name} port ${port} still has a listener after stop()`);
  }
  assert.equal(existsSync(dbFile), false, 'stop() must delete the throwaway database');
});
