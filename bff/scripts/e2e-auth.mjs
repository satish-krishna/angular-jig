#!/usr/bin/env node
// End-to-end authentication test for StrictBff.AspNetCore + @angular-jig/bff-auth against a real
// identity provider. E2E_IDP selects it:
//   devidp   (default) the OpenIddict DevIdp in bff/src/DevIdp, started by this script. No Docker.
//   keycloak a running Keycloak (docker compose -f bff/docker-compose.yml up -d keycloak).
// Exercises a genuinely cross-site OIDC redirect (http://localhost -> https://127.0.0.1:5001)
// with 100% SameSite=Strict __Host-Http- cookies, PKCE S256, Guest -> User upgrade, downstream
// user-claim forwarding via YARP, deep-link reload, zero-token browser isolation, and logout
// without id_token_hint.

import { spawn } from 'node:child_process';
import { existsSync, mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { chromium } from 'playwright';

const ROOT = resolve(fileURLToPath(new URL('../..', import.meta.url)));
const DIST = join(ROOT, 'dist', 'angular-jig', 'browser');
const BFF_DLL = join(ROOT, 'bff', 'src', 'BffHost', 'bin', 'Release', 'net10.0', 'BffHost.dll');
const API_DLL = join(ROOT, 'bff', 'src', 'AppApi', 'bin', 'Release', 'net10.0', 'AppApi.dll');

const DEVIDP_DLL = join(ROOT, 'bff', 'src', 'DevIdp', 'bin', 'Release', 'net10.0', 'DevIdp.dll');

const IDP_KIND = process.env.E2E_IDP ?? 'devidp';
const PROVIDERS = {
  devidp: {
    label: 'DevIdp',
    authority: process.env.DEVIDP_AUTHORITY ?? 'http://localhost:5100',
    authorizePath: '/connect/authorize?',
    endSessionPath: '/connect/endsession',
    submitSelector: '#devidp-login',
    logoutConfirmSelector: null,
  },
  keycloak: {
    label: 'Keycloak',
    authority: process.env.KEYCLOAK_AUTHORITY ?? 'http://localhost:8080/realms/bff-dev',
    authorizePath: '/protocol/openid-connect/auth?',
    endSessionPath: '/protocol/openid-connect/logout',
    submitSelector: '#kc-login',
    // Keycloak 26 shows a confirmation button when id_token_hint is omitted.
    logoutConfirmSelector: '#kc-logout',
  },
};
const IDP = PROVIDERS[IDP_KIND];
if (!IDP) {
  console.error(`Unknown E2E_IDP '${IDP_KIND}'. Use one of: ${Object.keys(PROVIDERS).join(', ')}.`);
  process.exit(1);
}
const IDP_AUTHORITY = IDP.authority;
const BFF_ORIGIN = process.env.BFF_ORIGIN ?? 'https://127.0.0.1:5001';
const API_ORIGIN = process.env.API_ORIGIN ?? 'http://127.0.0.1:5002';
const E2E_USER = process.env.E2E_USER ?? 'commander';
const E2E_PASSWORD = process.env.E2E_PASSWORD ?? 'hero123';

function assert(condition, message) {
  if (!condition) {
    throw new Error(`E2E Assertion Failed: ${message}`);
  }
}

for (const [label, path] of [
  ['built SPA', join(DIST, 'index.html')],
  ['BffHost.dll', BFF_DLL],
  ['AppApi.dll', API_DLL],
  ...(IDP_KIND === 'devidp' ? [['DevIdp.dll', DEVIDP_DLL]] : []),
]) {
  if (!existsSync(path)) {
    console.error(`Missing ${label} at ${path}. Build the Angular app and BFF Release artifacts first.`);
    process.exit(1);
  }
}

async function waitForHttp(url, label, attempts = 90, delayMs = 1000) {
  for (let i = 0; i < attempts; i++) {
    try {
      const res = await fetch(url);
      if (res.ok) return;
    } catch {
      // Service still starting.
    }
    await new Promise((r) => setTimeout(r, delayMs));
  }
  throw new Error(`Timed out waiting for ${label} at ${url}`);
}

async function waitForHttps(url, label, attempts = 40, delayMs = 250) {
  // Node fetch rejects self-signed dev certs unless TLS check is bypassed for local probe.
  const prevTls = process.env.NODE_TLS_REJECT_UNAUTHORIZED;
  process.env.NODE_TLS_REJECT_UNAUTHORIZED = '0';
  try {
    await waitForHttp(url, label, attempts, delayMs);
  } finally {
    if (prevTls === undefined) {
      delete process.env.NODE_TLS_REJECT_UNAUTHORIZED;
    } else {
      process.env.NODE_TLS_REJECT_UNAUTHORIZED = prevTls;
    }
  }
}

function collectLogs(proc, prefix) {
  const lines = [];
  const onData = (chunk) => {
    const text = chunk.toString('utf8').trim();
    if (text) lines.push(`[${prefix}] ${text}`);
  };
  proc.stdout?.on('data', onData);
  proc.stderr?.on('data', onData);
  return lines;
}

let idpProc = null;
let idpLogs = [];
if (IDP_KIND === 'devidp') {
  idpProc = spawn('dotnet', [DEVIDP_DLL, '--urls', IDP_AUTHORITY], {
    cwd: join(ROOT, 'bff', 'src', 'DevIdp'),
    env: {
      ...process.env,
      ASPNETCORE_ENVIRONMENT: 'Development',
      DevIdp__Issuer: `${IDP_AUTHORITY}/`,
    },
    stdio: ['ignore', 'pipe', 'pipe'],
  });
  idpLogs = collectLogs(idpProc, 'devidp');
}

try {
  await waitForHttp(`${IDP_AUTHORITY}/.well-known/openid-configuration`, `${IDP.label} OIDC discovery`);
} catch (err) {
  // The main try/finally below has not started yet, so stop DevIdp here rather than leak it.
  idpProc?.kill('SIGTERM');
  throw err;
}
console.log(`${IDP.label} discovery ready at ${IDP_AUTHORITY}`);

// AppApi keeps its data in SQLite. A throwaway file keeps the run from touching the developer's own database.
const apiDataDir = mkdtempSync(join(tmpdir(), 'jig-e2e-'));
const apiProc = spawn('dotnet', [API_DLL, '--urls', API_ORIGIN], {
  cwd: join(ROOT, 'bff', 'src', 'AppApi'),
  env: {
    ...process.env,
    ASPNETCORE_ENVIRONMENT: 'Production',
    Auth__IdpAuthority: IDP_AUTHORITY,
    Auth__RequireHttpsMetadata: 'false',
    ConnectionStrings__App: `Data Source=${join(apiDataDir, 'e2e.db')}`,
  },
  stdio: ['ignore', 'pipe', 'pipe'],
});
const apiLogs = collectLogs(apiProc, 'api');

const bffProc = spawn('dotnet', [BFF_DLL, '--urls', BFF_ORIGIN, '--webroot', DIST], {
  cwd: join(ROOT, 'bff', 'src', 'BffHost'),
  env: {
    ...process.env,
    ASPNETCORE_ENVIRONMENT: 'Development', // The IdP is plain HTTP here; RequireHttpsMetadata=false is Development-only.
    Bff__SpaDevServerUrl: '',
    Bff__DownstreamApiBaseUrl: API_ORIGIN,
    Bff__Oidc__Authority: IDP_AUTHORITY,
    Bff__Oidc__ClientSecret: process.env.E2E_CLIENT_SECRET ?? 'bff-dev-secret-change-in-prod',
    Bff__Oidc__RequireHttpsMetadata: 'false',
    Bff__Guest__Mode: 'Lazy',
  },
  stdio: ['ignore', 'pipe', 'pipe'],
});
const bffLogs = collectLogs(bffProc, 'bff');

async function assertNoBrowserTokens(page, stage) {
  const inspection = await page.evaluate(() => {
    const dumpStorage = (storage) => {
      const entries = [];
      for (let i = 0; i < storage.length; i++) {
        const key = storage.key(i);
        if (key !== null) entries.push(`${key}=${storage.getItem(key) ?? ''}`);
      }
      return entries.join('\n');
    };
    return {
      cookie: document.cookie,
      local: dumpStorage(window.localStorage),
      session: dumpStorage(window.sessionStorage),
      href: window.location.href,
    };
  });

  assert(inspection.cookie === '', `[${stage}] document.cookie must stay empty (HttpOnly), got: ${inspection.cookie}`);
  for (const [name, blob] of [
    ['localStorage', inspection.local],
    ['sessionStorage', inspection.session],
    ['location.href', inspection.href],
  ]) {
    assert(
      !/(eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}|access_token|refresh_token|id_token)/i.test(blob),
      `[${stage}] Found token-like secret in ${name}: ${blob}`,
    );
  }
}

let browser = null;

try {
  await waitForHttp(`${API_ORIGIN}/api/public/ping`, 'AppApi', 40, 250);
  await waitForHttps(`${BFF_ORIGIN}/sign-in`, 'BffHost', 40, 250);
  console.log(`AppApi (${API_ORIGIN}) and BffHost (${BFF_ORIGIN}) are ready.`);

  browser = await chromium.launch();
  const context = await browser.newContext({ ignoreHTTPSErrors: true });
  const page = await context.newPage();

  const cspViolations = [];
  let capturedAuthorizeUrl = null;
  let capturedLogoutPayload = null;

  await page.addInitScript(() => {
    window.__cspViolations = [];
    document.addEventListener('securitypolicyviolation', (e) => {
      window.__cspViolations.push({
        directive: e.violatedDirective,
        blockedUri: e.blockedURI,
        sourceFile: e.sourceFile,
      });
    });
  });

  let capturedLogoutNavigationUrl = null;

  page.on('request', (req) => {
    const url = req.url();
    if (url.includes(IDP.authorizePath)) {
      capturedAuthorizeUrl = url;
    }
    if (url.includes(IDP.endSessionPath)) {
      capturedLogoutNavigationUrl = url;
    }
  });

  // Phase 1: Anonymous landing (Lazy guest mode issues zero cookies on read)
  const initialRes = await page.goto(`${BFF_ORIGIN}/dashboard`, { waitUntil: 'networkidle' });
  assert(initialRes && initialRes.ok(), 'Initial /dashboard load failed');
  const initialCsp = initialRes.headers()['content-security-policy'] ?? '';
  assert(initialCsp.includes("'nonce-"), `Missing CSP nonce header: ${initialCsp}`);

  let cookies = await context.cookies(BFF_ORIGIN);
  assert(cookies.length === 0, `Lazy guest mode must issue zero cookies on read, found ${cookies.length}`);

  const anonPing = await page.evaluate(async () => {
    const res = await fetch('/api/public/ping', { headers: { 'X-CSRF': '1' } });
    return { status: res.status, body: await res.json() };
  });
  assert(anonPing.status === 200 && anonPing.body.status === 'ok', `Public ping failed: ${JSON.stringify(anonPing)}`);

  const anonMe = await page.evaluate(async () => {
    const res = await fetch('/api/me', { headers: { 'X-CSRF': '1' } });
    return res.status;
  });
  assert(anonMe === 401, `Anonymous call to /api/me expected 401, got ${anonMe}`);

  // Phase 2: Protected route redirects to /sign-in?returnUrl=%2Frecruit (guest option hidden),
  // then Lazy Guest session creation via /sign-in?allowGuest=1&returnUrl=%2Fdashboard
  await page.goto(`${BFF_ORIGIN}/recruit`, { waitUntil: 'networkidle' });
  await page.waitForURL((u) => u.pathname === '/sign-in' && u.searchParams.get('returnUrl') === '/recruit');
  assert(
    (await page.getByRole('button', { name: 'Continue as Guest' }).count()) === 0,
    'Auth-only redirect must not show Continue as Guest button',
  );

  await page.goto(`${BFF_ORIGIN}/sign-in?allowGuest=1&returnUrl=%2Fdashboard`, { waitUntil: 'networkidle' });
  await page.getByRole('button', { name: 'Continue as Guest' }).click();
  await page.waitForURL((u) => u.pathname === '/dashboard');

  cookies = await context.cookies(BFF_ORIGIN);
  const guestCookie = cookies.find((c) => c.name === '__Host-Http-bff_session');
  assert(guestCookie, 'Expected __Host-Http-bff_session cookie after clicking Continue as Guest');
  assert(guestCookie.httpOnly === true, 'Guest cookie must be HttpOnly');
  assert(guestCookie.secure === true, 'Guest cookie must be Secure');
  assert(guestCookie.sameSite === 'Strict', `Guest cookie must be SameSite=Strict, got ${guestCookie.sameSite}`);
  await assertNoBrowserTokens(page, 'guest-session');

  // RFC 10017 section 6.1: page script cannot plant or overwrite a __Host-Http- cookie.
  // Control: a plain __Host- cookie IS settable from script, so the check below tests the Http prefix.
  await page.evaluate(() => {
    document.cookie = '__Host-script_probe=1; Path=/; Secure; SameSite=Strict';
    document.cookie = '__Host-Http-bff_session=planted_by_script; Path=/; Secure; SameSite=Strict';
  });
  const probe = (await context.cookies(BFF_ORIGIN)).find((c) => c.name === '__Host-script_probe');
  assert(probe?.value === '1', 'Control failed: script could not set a plain __Host- cookie, so the next check proves nothing');
  await context.clearCookies({ name: '__Host-script_probe' });
  const afterScriptWrite = (await context.cookies(BFF_ORIGIN)).find((c) => c.name === '__Host-Http-bff_session');
  assert(
    afterScriptWrite?.value === guestCookie.value,
    `document.cookie must not be able to set __Host-Http-bff_session, found ${afterScriptWrite?.value}`,
  );

  // Guests belong to the BFF (ADR-0004): the API sees the BFF's client-credentials token, so the caller is
  // the application and has no subject. The guest's own data lives in its BFF session.
  const guestMe = await page.evaluate(async () => {
    const res = await fetch('/api/me', { headers: { 'X-CSRF': '1' } });
    return { status: res.status, body: await res.json() };
  });
  assert(
    guestMe.status === 200 && guestMe.body.actorType === 'application' && guestMe.body.subject === null,
    `Guest /api/me expected the application actor without a subject, got ${JSON.stringify(guestMe)}`,
  );

  const guestDrafts = JSON.stringify(['saved as a guest']);
  const draftsWrite = await page.evaluate(async (value) => {
    const res = await fetch('/bff/session/items/guest-drafts', {
      method: 'PUT',
      headers: { 'X-CSRF': '1', 'Content-Type': 'application/json' },
      body: JSON.stringify({ value }),
    });
    return res.status;
  }, guestDrafts);
  assert(draftsWrite === 201, `Guest drafts write expected 201, got ${draftsWrite}`);

  // Phase 3: Cross-site OIDC PKCE login & Guest -> Authenticated upgrade
  await page.goto(`${BFF_ORIGIN}/recruit`, { waitUntil: 'networkidle' });
  await page.waitForURL((u) => u.pathname === '/sign-in' && u.searchParams.get('returnUrl') === '/recruit');

  await page.getByRole('button', { name: 'Sign in with OIDC (PKCE)' }).click();
  await page.waitForSelector('#username', { timeout: 15_000 });

  assert(capturedAuthorizeUrl !== null, `Did not observe OIDC authorization redirect to ${IDP.label}`);
  const authUrl = new URL(capturedAuthorizeUrl);
  assert(authUrl.searchParams.get('code_challenge_method') === 'S256', 'PKCE must use S256');
  assert((authUrl.searchParams.get('code_challenge') ?? '').length >= 43, 'PKCE code_challenge missing or too short');
  assert((authUrl.searchParams.get('state') ?? '').length >= 20, 'OIDC state missing');
  assert((authUrl.searchParams.get('nonce') ?? '').length >= 20, 'OIDC nonce missing');

  await page.fill('#username', E2E_USER);
  await page.fill('#password', E2E_PASSWORD);
  await page.click(IDP.submitSelector);

  // The IdP redirects cross-site (http://localhost -> https://127.0.0.1:5001/bff/callback).
  // The SameSite=Strict trampoline completes POST /bff/callback/complete and returns to /recruit.
  await page.waitForURL((u) => u.origin === BFF_ORIGIN && u.pathname === '/recruit', { timeout: 20_000 });
  await page.waitForLoadState('networkidle');

  cookies = await context.cookies(BFF_ORIGIN);
  const authCookie = cookies.find((c) => c.name === '__Host-Http-bff_session');
  assert(authCookie, 'Expected __Host-Http-bff_session cookie after OIDC login');
  assert(authCookie.value !== guestCookie.value, 'Session ID MUST rotate on Guest -> Authenticated upgrade');
  assert(authCookie.httpOnly === true, 'Auth cookie must be HttpOnly');
  assert(authCookie.secure === true, 'Auth cookie must be Secure');
  assert(authCookie.sameSite === 'Strict', `Auth cookie must be SameSite=Strict, got ${authCookie.sameSite}`);
  assert(!cookies.some((c) => c.name.startsWith('__Host-Http-bff_tx_')), 'Per-transaction cookie must be cleared after callback');

  await page.getByText('Hero Commander').waitFor({ timeout: 10_000 });
  await page.getByText('commander@heroops.local').waitFor({ timeout: 10_000 });
  await assertNoBrowserTokens(page, 'authenticated-session');

  // The guest upgrade carried the guest's drafts into the signed-in session.
  const draftsAfterSignIn = await page.evaluate(async () => {
    const res = await fetch('/bff/session/items/guest-drafts', { headers: { 'X-CSRF': '1' } });
    return { status: res.status, body: res.status === 200 ? await res.json() : null };
  });
  assert(
    draftsAfterSignIn.status === 200 && draftsAfterSignIn.body.value === guestDrafts,
    `Guest drafts must survive sign-in, got ${JSON.stringify(draftsAfterSignIn)}`,
  );

  // Phase 4: the signed-in call carries the user's own token, so the API sees the user and their roles
  const meRes = await page.evaluate(async () => {
    const res = await fetch('/api/me', { headers: { 'X-CSRF': '1' } });
    return { status: res.status, body: await res.json() };
  });
  assert(meRes.status === 200, `/api/me expected 200, got ${meRes.status}`);
  assert(meRes.body.actorType === 'user', `Expected user actorType, got ${JSON.stringify(meRes.body)}`);
  assert(typeof meRes.body.subject === 'string' && meRes.body.subject.length > 0, `Missing verified ${IDP.label} sub claim`);
  assert(meRes.body.roles.includes('commander'), `Expected the commander role, got ${JSON.stringify(meRes.body)}`);

  // Deep-link reload persists strict session
  await page.goto(`${BFF_ORIGIN}/settings`, { waitUntil: 'networkidle' });
  await page.getByText('Hero Commander').waitFor({ timeout: 10_000 });

  const preLogoutViolations = await page.evaluate(() => window.__cspViolations ?? []);
  cspViolations.push(...preLogoutViolations);

  // Phase 5: Logout (zero id_token_hint, session & cookie cleared)
  const logoutResponsePromise = page.waitForResponse(
    (res) => res.url() === `${BFF_ORIGIN}/bff/logout` && res.request().method() === 'POST',
    { timeout: 15_000 },
  );
  await page.getByRole('button', { name: 'Sign out' }).click();
  const logoutRes = await logoutResponsePromise;
  assert(logoutRes.status() === 200, `POST /bff/logout expected 200, got ${logoutRes.status()}`);
  try {
    capturedLogoutPayload = await logoutRes.json();
  } catch {
    // Immediate cross-origin window.location.assign() can evict Chromium's response body buffer;
    // capturedLogoutNavigationUrl below captures the exact endSessionUrl navigated to by the browser.
  }

  // Keycloak 26 either redirects straight to /signed-out (with refresh token revoked + logout_hint)
  // or shows a #kc-logout confirmation button when id_token_hint is omitted.
  const signedOutUrl = (u) => u.origin === BFF_ORIGIN && u.pathname === '/signed-out';
  const signedOutPromise = page.waitForURL(signedOutUrl, { timeout: 15_000 }).then(() => 'signed-out');
  signedOutPromise.catch(() => {});
  if (IDP.logoutConfirmSelector) {
    const confirmButton = page.locator(IDP.logoutConfirmSelector);
    const confirmPromise = confirmButton.waitFor({ state: 'visible', timeout: 15_000 }).then(() => 'confirm');
    confirmPromise.catch(() => {});
    const outcome = await Promise.race([signedOutPromise, confirmPromise]);
    if (outcome === 'confirm') {
      await confirmButton.click();
      await page.waitForURL(signedOutUrl, { timeout: 15_000 });
    }
  } else {
    await signedOutPromise;
  }
  await page.waitForLoadState('networkidle');

  const endSessionUrl = capturedLogoutPayload?.endSessionUrl ?? capturedLogoutNavigationUrl;
  assert(typeof endSessionUrl === 'string' && endSessionUrl.length > 0, 'Expected endSessionUrl on logout');
  assert(!endSessionUrl.includes('id_token_hint'), `Logout URL leaked id_token_hint: ${endSessionUrl}`);
  assert(endSessionUrl.includes('client_id=angular-jig-bff'), `Logout URL missing client_id: ${endSessionUrl}`);

  cookies = await context.cookies(BFF_ORIGIN);
  assert(!cookies.some((c) => c.name === '__Host-Http-bff_session'), '__Host-Http-bff_session cookie must be cleared after logout');

  const postLogoutSession = await page.evaluate(async () => {
    const res = await fetch('/bff/session', { headers: { 'X-CSRF': '1' } });
    return { status: res.status, body: await res.json() };
  });
  assert(postLogoutSession.status === 200 && postLogoutSession.body.kind === 'anonymous', `Expected anonymous session after logout, got ${JSON.stringify(postLogoutSession)}`);

  const postLogoutMe = await page.evaluate(async () => {
    const res = await fetch('/api/me', { headers: { 'X-CSRF': '1' } });
    return res.status;
  });
  assert(postLogoutMe === 401, `Post-logout /api/me expected 401, got ${postLogoutMe}`);

  const postLogoutViolations = await page.evaluate(() => window.__cspViolations ?? []);
  cspViolations.push(...postLogoutViolations);
  assert(cspViolations.length === 0, `CSP violations detected during ${IDP.label} E2E flow: ${JSON.stringify(cspViolations)}`);

  console.log(
    `${IDP.label} E2E auth test PASSED: anonymous -> lazy guest (app token, session drafts) -> cross-site SameSite=Strict PKCE login (${meRes.body.subject}) -> rotated session with guest drafts -> /api/me as the user -> zero-token isolation -> zero-id_token_hint logout.`,
  );
} catch (err) {
  console.error(`${IDP.label} E2E auth test FAILED:`, err);
  if (idpLogs.length > 0) console.error('\n--- DevIdp logs ---\n' + idpLogs.slice(-40).join('\n'));
  if (bffLogs.length > 0) console.error('\n--- BffHost logs ---\n' + bffLogs.slice(-40).join('\n'));
  if (apiLogs.length > 0) console.error('\n--- AppApi logs ---\n' + apiLogs.slice(-40).join('\n'));
  process.exitCode = 1;
} finally {
  if (browser) {
    await browser.close().catch(() => {});
  }
  bffProc.kill('SIGTERM');
  const apiExited = apiProc.exitCode === null ? new Promise((done) => apiProc.once('exit', done)) : Promise.resolve();
  apiProc.kill('SIGTERM');
  idpProc?.kill('SIGTERM');
  // SQLite holds the file until AppApi is gone.
  await apiExited;
  rmSync(apiDataDir, { recursive: true, force: true, maxRetries: 5 });
}
