#!/usr/bin/env node
// End-to-end authentication test for StrictBff.AspNetCore + @angular-jig/bff-auth against a real
// identity provider. E2E_IDP selects it:
//   devidp   (default) the OpenIddict DevIdp in bff/src/DevIdp, started by this script. No Docker.
//   keycloak a running Keycloak (docker compose -f bff/docker-compose.yml up -d keycloak).
// Exercises a genuinely cross-site OIDC redirect (http://localhost -> https://127.0.0.1:5001)
// with 100% SameSite=Strict __Host-Http- cookies, PKCE S256, Guest -> User upgrade, downstream
// user-claim forwarding via YARP, deep-link reload, zero-token browser isolation, and logout
// without id_token_hint.

import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { chromium } from 'playwright';
import { startStack, appRoutes, ROOT, DEFAULT_USER, DEFAULT_PASSWORD } from './lib/stack.mjs';

const IDP_KIND = process.env.E2E_IDP ?? 'devidp';
const PROVIDERS = {
  devidp: {
    label: 'DevIdp',
    authorizePath: '/connect/authorize?',
    endSessionPath: '/connect/endsession',
    submitSelector: '#devidp-login',
    logoutConfirmSelector: null,
  },
  keycloak: {
    label: 'Keycloak',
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
const E2E_USER = DEFAULT_USER;
const E2E_PASSWORD = DEFAULT_PASSWORD;

function assert(condition, message) {
  if (!condition) {
    throw new Error(`E2E Assertion Failed: ${message}`);
  }
}

// The stack launcher builds nothing. A throwaway database keeps the run from touching the developer's own.
// Production on purpose: the e2e proves the app against a database that starts empty.
const stack = await startStack({ idp: IDP_KIND }).catch((err) => {
  console.error(err.message);
  process.exit(1);
});
const BFF_ORIGIN = stack.bffOrigin;
const API_ORIGIN = stack.apiOrigin;
console.log(`${IDP.label} discovery ready at ${stack.idpOrigin}`);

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

// Browser steps use only routes that survive deleting the samples: home, sign-in and signed-out are
// permanent. The route that needs a signed-in user is read from the router config; none is not an error.
const HOME = '/home';
const authRoute = appRoutes().find((r) => r.guard === 'auth' && !r.path.includes(':'));
const AUTH_ROUTE = authRoute ? '/' + authRoute.path : null;
const LANDING = AUTH_ROUTE ?? HOME;
const ENCODED_HOME = encodeURIComponent(HOME);
const ENCODED_LANDING = encodeURIComponent(LANDING);

// Entity data through the BFF. Everything is driven by specs/*.json, so it runs for whatever entities
// exist and does nothing when there are none.
const loadSpecs = () => {
  const dir = join(ROOT, 'specs');
  let names = [];
  try {
    names = readdirSync(dir).filter((n) => n.endsWith('.json')).sort();
  } catch {
    // No specs directory: nothing to exercise.
  }
  return names.map((n) => JSON.parse(readFileSync(join(dir, n), 'utf8')));
};
const SPECS = loadSpecs();
const isRef = (f) => f.type === 'ref';
const writable = (spec) => spec.fields.filter((f) => f.inForm !== false);
// The first example's writable, non-reference fields: server-owned fields are rejected by the contract,
// and a reference to an id that only exists in the example would be a 422.
const plainBody = (spec) =>
  Object.fromEntries(writable(spec).filter((f) => !isRef(f) && spec.examples?.[0]?.[f.name] !== undefined).map((f) => [f.name, spec.examples[0][f.name]]));
const dataSpec = SPECS.find((s) => !s.fields.some(isRef));
// A reference the API lets a client write, to an entity that also has a spec. A many-reference is
// preferred; single ones prove the same pruning rule.
const refCandidates = SPECS.flatMap((spec) =>
  writable(spec).filter(isRef).flatMap((field) => {
    const target = SPECS.find((t) => t.plural === field.ref.plural);
    return target ? [{ spec, field, target }] : [];
  }),
);
const pruneCase = refCandidates.find((c) => c.field.many) ?? refCandidates[0];

/** One fetch the way the SPA makes it. Returns { status, body } with body null when there is none. */
const callApi = (page, method, path, body) =>
  page.evaluate(
    async ({ method, path, body }) => {
      const res = await fetch(path, {
        method,
        headers: { 'X-CSRF': '1', ...(body === undefined ? {} : { 'Content-Type': 'application/json' }) },
        body: body === undefined ? undefined : JSON.stringify(body),
      });
      const text = await res.text();
      let parsed = null;
      try {
        parsed = text ? JSON.parse(text) : null;
      } catch {
        // Not JSON (a problem page, say); the status says enough.
      }
      return { status: res.status, body: parsed };
    },
    { method, path, body },
  );

async function guestDataChecks(page) {
  if (!dataSpec) return;
  const list = await callApi(page, 'GET', `/api/${dataSpec.plural}`);
  assert(list.status === 200 && Array.isArray(list.body), `Guest GET /api/${dataSpec.plural} expected 200 and an array, got ${JSON.stringify(list)}`);
  const post = await callApi(page, 'POST', `/api/${dataSpec.plural}`, plainBody(dataSpec));
  assert(post.status === 401, `Guest POST /api/${dataSpec.plural} expected 401, got ${post.status}`);
}

async function signedInDataChecks(page) {
  if (SPECS.length === 0) {
    console.log('No entity specs: data checks skipped.');
    return;
  }
  if (dataSpec) {
    const base = `/api/${dataSpec.plural}`;
    const created = await callApi(page, 'POST', base, plainBody(dataSpec));
    assert(created.status === 201 && typeof created.body?.id === 'string', `POST ${base} expected 201 with an id, got ${JSON.stringify(created)}`);
    const id = created.body.id;
    const text = writable(dataSpec).find((f) => f.type === 'string' && typeof dataSpec.examples?.[0]?.[f.name] === 'string');
    let updateBody = plainBody(dataSpec);
    if (text) updateBody = { ...updateBody, [text.name]: `${updateBody[text.name]} (edited)` };
    const updated = await callApi(page, 'PUT', `${base}/${id}`, updateBody);
    assert(updated.status === 200, `PUT ${base}/${id} expected 200, got ${JSON.stringify(updated)}`);
    if (text) assert(updated.body[text.name] === updateBody[text.name], `PUT must echo the changed field '${text.name}', got ${JSON.stringify(updated.body)}`);
    const removed = await callApi(page, 'DELETE', `${base}/${id}`);
    assert(removed.status === 204, `DELETE ${base}/${id} expected 204, got ${removed.status}`);
    const gone = await callApi(page, 'GET', `${base}/${id}`);
    assert(gone.status === 404, `GET ${base}/${id} after delete expected 404, got ${gone.status}`);
    console.log(`Data: ${dataSpec.plural} create, update, delete and 404 after delete verified through the BFF.`);
  } else {
    console.log('Data: every spec references another entity, so the plain create/update/delete block was skipped.');
  }

  if (!pruneCase) {
    console.log('Data: no spec has a client-writable reference to another spec, so the reference pruning check was skipped.');
    return;
  }
  const { spec, field, target } = pruneCase;
  const targetBase = `/api/${target.plural}`;
  const ownerBase = `/api/${spec.plural}`;
  const targetRecord = await callApi(page, 'POST', targetBase, plainBody(target));
  assert(targetRecord.status === 201, `POST ${targetBase} expected 201, got ${JSON.stringify(targetRecord)}`);
  const targetId = targetRecord.body.id;
  const owner = await callApi(page, 'POST', ownerBase, { ...plainBody(spec), [field.name]: field.many ? [targetId] : targetId });
  assert(owner.status === 201, `POST ${ownerBase} referencing ${target.plural}/${targetId} expected 201, got ${JSON.stringify(owner)}`);
  const ownerId = owner.body.id;
  const bad = await callApi(page, 'POST', ownerBase, { ...plainBody(spec), [field.name]: field.many ? ['999999999'] : '999999999' });
  assert(bad.status === 422, `POST ${ownerBase} with a dangling ${field.name} expected 422, got ${bad.status}`);
  const dropped = await callApi(page, 'DELETE', `${targetBase}/${targetId}`);
  assert(dropped.status === 204, `DELETE ${targetBase}/${targetId} expected 204, got ${dropped.status}`);
  const after = await callApi(page, 'GET', `${ownerBase}/${ownerId}`);
  const value = after.body?.[field.name];
  const pruned = field.many ? Array.isArray(value) && !value.includes(targetId) : !value;
  assert(after.status === 200 && pruned, `Deleting ${target.plural}/${targetId} must prune it from ${spec.plural}/${ownerId}.${field.name}, got ${JSON.stringify(after)}`);
  const cleaned = await callApi(page, 'DELETE', `${ownerBase}/${ownerId}`);
  assert(cleaned.status === 204, `DELETE ${ownerBase}/${ownerId} expected 204, got ${cleaned.status}`);
  console.log(`Data: deleting ${target.plural} pruned ${spec.plural}.${field.name} (${field.many ? 'many' : 'single'} reference, 422 on a dangling one).`);
}

let browser = null;

try {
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
  const initialRes = await page.goto(`${BFF_ORIGIN}${HOME}`, { waitUntil: 'networkidle' });
  assert(initialRes && initialRes.ok(), `Initial ${HOME} load failed`);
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

  // Phase 2: a signed-in-only route redirects to /sign-in?returnUrl=<route> (guest option hidden),
  // then Lazy Guest session creation via /sign-in?allowGuest=1&returnUrl=/home
  if (AUTH_ROUTE) {
    await page.goto(`${BFF_ORIGIN}${AUTH_ROUTE}`, { waitUntil: 'networkidle' });
    await page.waitForURL((u) => u.pathname === '/sign-in' && u.searchParams.get('returnUrl') === AUTH_ROUTE);
    assert(
      (await page.getByRole('button', { name: 'Continue as Guest' }).count()) === 0,
      'Auth-only redirect must not show Continue as Guest button',
    );
  } else {
    console.log('No signed-in-only route in the router: the auth redirect check was skipped.');
  }

  await page.goto(`${BFF_ORIGIN}/sign-in?allowGuest=1&returnUrl=${ENCODED_HOME}`, { waitUntil: 'networkidle' });
  await page.getByRole('button', { name: 'Continue as Guest' }).click();
  await page.waitForURL((u) => u.pathname === HOME);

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

  await guestDataChecks(page);

  // Phase 3: Cross-site OIDC PKCE login & Guest -> Authenticated upgrade
  await page.goto(`${BFF_ORIGIN}/sign-in?returnUrl=${ENCODED_LANDING}`, { waitUntil: 'networkidle' });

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
  // The SameSite=Strict trampoline completes POST /bff/callback/complete and returns to the landing route.
  await page.waitForURL((u) => u.origin === BFF_ORIGIN && u.pathname === LANDING, { timeout: 20_000 });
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

  await signedInDataChecks(page);

  // Deep-link reload persists strict session
  await page.goto(`${BFF_ORIGIN}${LANDING}`, { waitUntil: 'networkidle' });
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
    `${IDP.label} E2E auth test PASSED: anonymous -> lazy guest (app token, session drafts) -> cross-site SameSite=Strict PKCE login (${meRes.body.subject}) -> rotated session with guest drafts -> /api/me as the user -> entity data through the BFF -> zero-token isolation -> zero-id_token_hint logout.`,
  );
} catch (err) {
  console.error(`${IDP.label} E2E auth test FAILED:`, err);
  console.error('\n--- stack logs ---\n' + stack.logs().slice(-120).join('\n'));
  process.exitCode = 1;
} finally {
  if (browser) {
    await browser.close().catch(() => {});
  }
  await stack.stop();
}
