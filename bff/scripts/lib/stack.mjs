// One launcher for the whole stack, shared by the e2e, the UI gates and the CSP nonce check, so they
// cannot drift apart:
//   DevIdp   http://localhost:5100      OpenID Connect provider with test users (no Docker)
//   AppApi   http://127.0.0.1:5002      the permanent API, on a throwaway SQLite database
//   BffHost  https://127.0.0.1:5001     the BFF, serving the production build of the SPA
//
// It builds nothing. Callers build first: `npm run build` and `dotnet build bff/BffHost.sln -c Release`.
// `stop()` kills every child by process tree and deletes the throwaway database. It never touches
// bff/src/AppApi/App_Data, which belongs to the developer.

import { spawn, spawnSync } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { get as httpsGet } from 'node:https';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

export const ROOT = resolve(fileURLToPath(new URL('../../..', import.meta.url)));
export const DIST_DIR = join(ROOT, 'dist', 'angular-jig', 'browser');
export const ROUTES_FILE = join(ROOT, 'src', 'app', 'app.routes.ts');

const bin = (project, dll) => join(ROOT, 'bff', 'src', project, 'bin', 'Release', 'net10.0', dll);
const BFF_DLL = bin('BffHost', 'BffHost.dll');
const API_DLL = bin('AppApi', 'AppApi.dll');
const DEVIDP_DLL = bin('DevIdp', 'DevIdp.dll');

const KEYCLOAK_AUTHORITY = process.env.KEYCLOAK_AUTHORITY ?? 'http://localhost:8080/realms/bff-dev';
const DEVIDP_AUTHORITY = process.env.DEVIDP_AUTHORITY ?? 'http://localhost:5100';
export const BFF_ORIGIN = process.env.BFF_ORIGIN ?? 'https://127.0.0.1:5001';
export const API_ORIGIN = process.env.API_ORIGIN ?? 'http://127.0.0.1:5002';
export const STACK_PORTS = {
  idp: Number(new URL(DEVIDP_AUTHORITY).port),
  api: Number(new URL(API_ORIGIN).port),
  bff: Number(new URL(BFF_ORIGIN).port),
};

export const DEFAULT_USER = process.env.E2E_USER ?? 'commander';
export const DEFAULT_PASSWORD = process.env.E2E_PASSWORD ?? 'dev-password';

// What the SPA's own fetch sends. The BFF's UI guard on /bff and /api endpoints rejects a request without it.
export const UI_XHR = { 'X-CSRF': '1', 'Sec-Fetch-Site': 'same-origin', 'Sec-Fetch-Mode': 'cors', 'Sec-Fetch-Dest': 'empty' };

/** Status code of a GET, or null when nothing answers. Accepts the BFF's self-signed dev certificate. */
export function httpStatus(url, headers = {}) {
  if (url.startsWith('https:')) {
    return new Promise((done) => {
      const req = httpsGet(url, { rejectUnauthorized: false, headers }, (res) => {
        res.resume();
        done(res.statusCode ?? null);
      });
      req.on('error', () => done(null));
    });
  }
  return fetch(url, { headers }).then((res) => res.status, () => null);
}

async function waitForOk(url, label, proc, { headers, attempts = 180, delayMs = 500 } = {}) {
  for (let i = 0; i < attempts; i++) {
    if (proc && proc.exitCode !== null) throw new Error(`${label} exited with code ${proc.exitCode} before it answered at ${url}`);
    if ((await httpStatus(url, headers)) === 200) return;
    await new Promise((r) => setTimeout(r, delayMs));
  }
  throw new Error(`Timed out waiting for ${label} at ${url}`);
}

function portIsFree(port) {
  return new Promise((done) => {
    const srv = createServer();
    srv.once('error', () => done(false));
    srv.listen(port, '127.0.0.1', () => srv.close(() => done(true)));
  });
}

/**
 * On Windows `taskkill /T` stops the whole tree; killing only the child can leave grandchildren
 * holding the ports. Elsewhere a signal to the child is enough.
 */
export function killTree(proc) {
  if (proc.exitCode !== null || proc.pid === undefined) return;
  if (process.platform === 'win32') {
    spawnSync('taskkill', ['/PID', String(proc.pid), '/T', '/F'], { stdio: 'ignore' });
  } else {
    proc.kill('SIGTERM');
  }
}

const exited = (proc) =>
  proc.exitCode !== null ? Promise.resolve() : new Promise((done) => proc.once('exit', () => done()));

/**
 * Starts DevIdp (or leaves Keycloak alone), AppApi and BffHost and waits until each answers.
 *
 * - `idp`: 'devidp' starts the bundled provider; 'keycloak' expects one already running.
 * - `dist`: the built SPA, handed to BffHost as its web root.
 * - `dbFile`: the throwaway SQLite file for AppApi. Defaults to a fresh file in the OS temp directory.
 * - `seed`: start AppApi in Development, which seeds sample rows. Production (the default) starts empty.
 * - `log(line)`: receives every line the children print. `logs()` returns the last lines kept.
 */
export async function startStack({ idp = 'devidp', dist = DIST_DIR, dbFile, seed = false, log = () => {} } = {}) {
  if (idp !== 'devidp' && idp !== 'keycloak') throw new Error(`Unknown identity provider '${idp}'. Use devidp or keycloak.`);
  const idpOrigin = idp === 'devidp' ? DEVIDP_AUTHORITY : KEYCLOAK_AUTHORITY;
  for (const [label, path] of [
    ['built SPA', join(dist, 'index.html')],
    ['BffHost.dll', BFF_DLL],
    ['AppApi.dll', API_DLL],
    ...(idp === 'devidp' ? [['DevIdp.dll', DEVIDP_DLL]] : []),
  ]) {
    if (!existsSync(path)) {
      throw new Error(`Missing ${label} at ${path}. Run 'npm run build' and 'dotnet build bff/BffHost.sln -c Release' first.`);
    }
  }
  for (const [name, port] of Object.entries(STACK_PORTS)) {
    if (name === 'idp' && idp !== 'devidp') continue;
    if (!(await portIsFree(port))) {
      throw new Error(`Port ${port} (${name}) is already in use. Stop the other stack (dev-stack, a gate or an e2e run) first.`);
    }
  }

  const ownedDir = dbFile ? null : mkdtempSync(join(tmpdir(), 'jig-stack-'));
  const db = dbFile ?? join(ownedDir, 'app.db');
  const children = [];
  const tail = [];

  const start = (name, args, cwd, env) => {
    const proc = spawn('dotnet', args, { cwd, env: { ...process.env, ...env }, stdio: ['ignore', 'pipe', 'pipe'] });
    const relay = (chunk) => {
      for (const line of chunk.toString('utf8').split(/\r?\n/)) {
        if (!line.trim()) continue;
        const text = `[${name}] ${line}`;
        tail.push(text);
        if (tail.length > 200) tail.shift();
        log(text);
      }
    };
    proc.stdout.on('data', relay);
    proc.stderr.on('data', relay);
    children.push(proc);
    return proc;
  };

  let stopped = null;
  const stop = () => {
    stopped ??= (async () => {
      for (const proc of children) killTree(proc);
      await Promise.all(children.map(exited));
      // SQLite holds the file until AppApi is gone.
      for (const suffix of ['', '-wal', '-shm', '-journal']) rmSync(db + suffix, { force: true, maxRetries: 5, retryDelay: 100 });
      if (ownedDir) rmSync(ownedDir, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
    })();
    return stopped;
  };

  try {
    let idpProc = null;
    if (idp === 'devidp') {
      idpProc = start('idp', [DEVIDP_DLL, '--urls', idpOrigin], join(ROOT, 'bff', 'src', 'DevIdp'), {
        ASPNETCORE_ENVIRONMENT: 'Development',
        DevIdp__Issuer: `${idpOrigin}/`,
      });
    }
    await waitForOk(`${idpOrigin}/.well-known/openid-configuration`, `${idp} OIDC discovery`, idpProc);

    const apiProc = start('api', [API_DLL, '--urls', API_ORIGIN], join(ROOT, 'bff', 'src', 'AppApi'), {
      ASPNETCORE_ENVIRONMENT: seed ? 'Development' : 'Production',
      Auth__IdpAuthority: idpOrigin,
      Auth__RequireHttpsMetadata: 'false',
      ConnectionStrings__App: `Data Source=${db}`,
    });
    const bffProc = start('bff', [BFF_DLL, '--urls', BFF_ORIGIN, '--webroot', dist], join(ROOT, 'bff', 'src', 'BffHost'), {
      ASPNETCORE_ENVIRONMENT: 'Development', // The IdP is plain HTTP here; RequireHttpsMetadata=false is Development-only.
      Bff__SpaDevServerUrl: '',
      Bff__DownstreamApiBaseUrl: API_ORIGIN,
      Bff__Oidc__Authority: idpOrigin,
      Bff__Oidc__ClientSecret: process.env.E2E_CLIENT_SECRET ?? 'bff-dev-secret-change-in-prod',
      Bff__Oidc__RequireHttpsMetadata: 'false',
      Bff__Guest__Mode: 'Lazy',
      // A gate opens a fresh session for every route from one address. The defaults (30 a minute) are
      // for the public internet; here they would turn a sweep into 429s.
      Bff__RateLimits__GuestPermitLimitPerMinute: '1000',
      Bff__RateLimits__LoginPermitLimitPerMinute: '1000',
    });
    await waitForOk(`${API_ORIGIN}/api/public/ping`, 'AppApi', apiProc);
    await waitForOk(`${BFF_ORIGIN}/bff/session`, 'BffHost', bffProc, { headers: UI_XHR });
  } catch (err) {
    const lines = tail.slice(-40).join('\n');
    await stop();
    throw new Error(`${err.message}${lines ? `\n--- last child output ---\n${lines}` : ''}`);
  }

  return { bffOrigin: BFF_ORIGIN, apiOrigin: API_ORIGIN, idpOrigin, idp, logs: () => [...tail], stop };
}

/** Runs `fn(stack)` and always stops the stack, including on Ctrl+C. */
export async function withStack(options, fn) {
  const stack = await startStack(options);
  const onSignal = () => { stack.stop().finally(() => process.exit(130)); };
  process.once('SIGINT', onSignal);
  process.once('SIGTERM', onSignal);
  try {
    return await fn(stack);
  } finally {
    process.off('SIGINT', onSignal);
    process.off('SIGTERM', onSignal);
    await stack.stop();
  }
}

/** The session kind the BFF reports for this page's cookies: 'anonymous', 'guest' or 'authenticated'. */
export async function sessionKind(page) {
  return page.evaluate(async () => {
    const res = await fetch('/bff/session', { headers: { 'X-CSRF': '1' } });
    return res.ok ? (await res.json()).kind : `http-${res.status}`;
  });
}

async function expectSession(page, expected, how) {
  const kind = await sessionKind(page);
  if (kind !== expected) throw new Error(`${how} finished but the BFF reports a '${kind}' session, not '${expected}'. Every route would bounce to /sign-in and render cleanly, so the gate stops here.`);
}

/**
 * Throws unless the page landed on `/${route}`. A guard that bounces to /sign-in renders a perfectly
 * clean page, so a gate that does not check where it is would pass on the wrong screen.
 */
export function assertOnRoute(page, route) {
  const here = new URL(page.url()).pathname;
  if (here === '/' + route) return;
  throw new Error(
    here === '/sign-in'
      ? `/${route} redirected to /sign-in: the signed-in or guest session was lost, so this gate rendered the sign-in page instead of the route.`
      : `Asked for /${route} but the browser is on ${here}.`,
  );
}

/** Drives the real identity provider's login form (DevIdp or Keycloak). */
export async function signIn(page, { bffOrigin, user = DEFAULT_USER, password = DEFAULT_PASSWORD, returnUrl = '/' }) {
  const origin = new URL(bffOrigin).origin;
  await page.goto(`${origin}/sign-in?returnUrl=${encodeURIComponent(returnUrl)}`, { waitUntil: 'networkidle' });
  await page.getByRole('button', { name: 'Sign in with OIDC (PKCE)' }).click();
  await page.waitForSelector('#username', { timeout: 15_000 });
  await page.fill('#username', user);
  await page.fill('#password', password);
  await page.click('#devidp-login, #kc-login');
  try {
    await page.waitForURL((u) => u.origin === origin && !u.pathname.startsWith('/bff/') && u.pathname !== '/sign-in', { timeout: 20_000 });
  } catch {
    throw new Error(`Sign-in as '${user}' did not complete: the browser is still on ${page.url()}. Check the user name and password (E2E_USER, E2E_PASSWORD).`);
  }
  await page.waitForLoadState('networkidle');
  await expectSession(page, 'authenticated', 'Sign-in');
}

/** Starts a guest session the way a visitor does: the sign-in page's Continue as Guest button. */
export async function continueAsGuest(page, { bffOrigin, returnUrl = '/' }) {
  const origin = new URL(bffOrigin).origin;
  await page.goto(`${origin}/sign-in?allowGuest=1&returnUrl=${encodeURIComponent(returnUrl)}`, { waitUntil: 'networkidle' });
  await page.getByRole('button', { name: 'Continue as Guest' }).click();
  await page.waitForURL((u) => u.origin === origin && u.pathname !== '/sign-in', { timeout: 15_000 });
  await page.waitForLoadState('networkidle');
  await expectSession(page, 'guest', 'Continue as Guest');
}

/**
 * The routed pages in the router config, each with who may open it:
 *   'guest' = a guest or a signed-in user, 'auth' = signed in only, 'none' = anyone.
 * Redirects and the wildcard are not pages. Parameterized paths keep their `:id` here; see resolveRoutes.
 * Reads the flat top-level route list only.
 */
export function appRoutes(routesFile = ROUTES_FILE) {
  const source = readFileSync(routesFile, 'utf8');
  const open = source.indexOf('[', source.indexOf('Routes'));
  const entries = [];
  let depth = 0;
  let start = -1;
  for (let i = open + 1; i < source.length; i++) {
    const ch = source[i];
    if (ch === '{') {
      if (depth === 0) start = i;
      depth++;
    } else if (ch === '}') {
      depth--;
      if (depth === 0) entries.push(source.slice(start, i + 1));
    } else if (ch === ']' && depth === 0) {
      break;
    }
  }
  const routes = [];
  for (const entry of entries) {
    const path = /\bpath:\s*'([^']*)'/.exec(entry)?.[1];
    if (path === undefined || path === '**' || /\bredirectTo\s*:/.test(entry)) continue;
    const guards = /\bcanActivate:\s*\[([^\]]*)\]/.exec(entry)?.[1];
    let guard = 'none';
    if (guards !== undefined) guard = /requireGuestOrAuthGuard/.test(guards) ? 'guest' : 'auth';
    routes.push({ path, guard });
  }
  return routes;
}

const patternRegex = (pattern) =>
  new RegExp('^/' + pattern.split('/').map((s) => (s.startsWith(':') ? '[^/?#]+' : s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'))).join('/') + '$');

const OPENS_A_RECORD = /^(edit|open|view|details?)\b/i;

/**
 * Fills each parameterized path by visiting the plain routes and following the first link that
 * matches it (a list row linking to its detail page), or, when rows are buttons, by clicking the first
 * few controls named Edit, Open, View or Details and reading where the router lands. One that no page
 * leads to is an error (the data is seeded), unless `allowUnresolved`.
 * `page` must already be able to open every route (signed in).
 */
export async function resolveRoutes(page, origin, routes, { log = () => {}, allowUnresolved = false } = {}) {
  const concrete = new Map();
  const params = routes.filter((r) => r.path.includes(':'));
  const found = new Map();
  for (const route of routes.filter((r) => !r.path.includes(':'))) {
    if (found.size === params.length) break;
    await page.goto(`${origin}/${route.path}`, { waitUntil: 'networkidle' });
    await page.waitForTimeout(300);
    const paths = await page.$$eval('a[href]', (as) => as.map((a) => a.pathname));
    for (const param of params) {
      if (found.has(param.path)) continue;
      const hit = paths.find((p) => patternRegex(param.path).test(p));
      if (hit) found.set(param.path, hit.slice(1));
    }
    // A row that opens its record through router.navigate has no href to read. Click the controls
    // that say they open a record and see where the router goes.
    const openers = page.getByRole('button', { name: OPENS_A_RECORD });
    const openerCount = Math.min(await openers.count(), 5);
    for (let i = 0; i < openerCount && found.size < params.length; i++) {
      await openers.nth(i).click({ timeout: 2000 }).catch(() => {});
      await page.waitForTimeout(300);
      const here = new URL(page.url()).pathname;
      for (const param of params) {
        if (!found.has(param.path) && patternRegex(param.path).test(here)) found.set(param.path, here.slice(1));
      }
      if (new URL(page.url()).pathname !== '/' + route.path) {
        await page.goto(`${origin}/${route.path}`, { waitUntil: 'networkidle' });
        await page.waitForTimeout(300);
      }
    }
  }
  for (const param of params) {
    if (found.has(param.path)) concrete.set(param.path, found.get(param.path));
    else if (allowUnresolved) log(`No page leads to ${param.path}; skipping it.`);
    else {
      throw new Error(
        `No page leads to ${param.path}. The data is seeded, so a list row should open it by link or by a button named Edit, Open, View or Details. ` +
          `If the control was renamed, rename it back or extend OPENS_A_RECORD in bff/scripts/lib/stack.mjs; to skip the route on purpose, pass --route for the routes you want.`,
      );
    }
  }
  return routes.flatMap((r) => {
    if (!r.path.includes(':')) return [{ path: r.path, pattern: r.path, guard: r.guard, parameterized: false }];
    const path = concrete.get(r.path);
    return path ? [{ path, pattern: r.path, guard: r.guard, parameterized: true }] : [];
  });
}

/**
 * The routes a gate should exercise, with parameters filled in from the running app. `only` (the
 * CLI's --route arguments) replaces discovery; the guard is still looked up from the router config,
 * and a path it does not know is treated as sign-in only.
 */
export async function discoverRoutes(browser, stack, { only = [], log = () => {} } = {}) {
  const known = appRoutes();
  if (only.length > 0) {
    return only.map((raw) => {
      const path = raw.replace(/^\//, '');
      const match = known.find((r) => patternRegex(r.path).test('/' + path));
      return { path, pattern: match?.path ?? path, guard: match?.guard ?? 'auth', parameterized: match ? match.path.includes(':') : false };
    });
  }
  const context = await browser.newContext({ ignoreHTTPSErrors: true });
  try {
    const page = await context.newPage();
    await signIn(page, { bffOrigin: stack.bffOrigin });
    return await resolveRoutes(page, stack.bffOrigin, known, { log });
  } finally {
    await context.close();
  }
}

/** Passes for a gate: everything signed in, and every route a guest may open again as a guest. */
export function passesFor(stack, routes) {
  return [
    { label: 'signed-in', routes, authenticate: (page) => signIn(page, { bffOrigin: stack.bffOrigin }) },
    {
      label: 'guest',
      routes: routes.filter((r) => r.guard !== 'auth'),
      authenticate: (page) => continueAsGuest(page, { bffOrigin: stack.bffOrigin }),
    },
  ];
}
