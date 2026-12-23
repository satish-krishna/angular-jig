#!/usr/bin/env node
// Real-browser CSP nonce verification: boots BffHost serving the built angular-jig SPA
// and asserts zero securitypolicyviolation events under strict nonced CSP (no unsafe-inline).

import { spawn } from 'node:child_process';
import { existsSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { createServer } from 'node:net';
import { chromium } from 'playwright';

const ROOT = resolve(fileURLToPath(new URL('../..', import.meta.url)));
const DIST = join(ROOT, 'dist', 'angular-jig', 'browser');
const BFF_DLL = join(ROOT, 'bff', 'src', 'BffHost', 'bin', 'Release', 'net10.0', 'BffHost.dll');

if (!existsSync(join(DIST, 'index.html'))) {
  console.error(`Missing built SPA at ${DIST}. Run 'npm run build' first.`);
  process.exit(1);
}
if (!existsSync(BFF_DLL)) {
  console.error(`Missing built BffHost at ${BFF_DLL}. Run 'dotnet build bff/BffHost.sln -c Release' first.`);
  process.exit(1);
}

const PORT = await new Promise((res, rej) => {
  const srv = createServer();
  srv.listen(0, '127.0.0.1', () => {
    const addr = srv.address();
    srv.close(() => res(addr.port));
  });
  srv.on('error', rej);
});
const ORIGIN = `http://127.0.0.1:${PORT}`;

const bff = spawn(
  'dotnet',
  [BFF_DLL, '--urls', ORIGIN, '--webroot', DIST],
  {
    cwd: join(ROOT, 'bff', 'src', 'BffHost'),
    env: {
      ...process.env,
      ASPNETCORE_ENVIRONMENT: 'Production',
      // The BFF refuses to start without a confidential-client credential. This check never
      // reaches the identity provider, so any non-placeholder value satisfies startup validation.
      Bff__Oidc__ClientSecret: 'csp-nonce-check-secret',
      Bff__SpaDevServerUrl: '',
      Bff__Guest__Mode: 'Eager',
    },
    stdio: ['ignore', 'pipe', 'pipe'],
  },
);

async function waitUntilReady() {
  for (let i = 0; i < 40; i++) {
    try {
      const res = await fetch(`${ORIGIN}/sign-in`);
      if (res.ok) return;
    } catch {
      // Server still starting.
    }
    await new Promise((r) => setTimeout(r, 250));
  }
  throw new Error('BffHost did not become ready in time.');
}

try {
  await waitUntilReady();
  const browser = await chromium.launch();
  const context = await browser.newContext();
  const page = await context.newPage();

  const cspViolations = [];
  const consoleErrors = [];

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

  page.on('console', (msg) => {
    if (msg.type() === 'error') consoleErrors.push(msg.text());
  });
  page.on('pageerror', (err) => consoleErrors.push(String(err)));

  const routes = ['/sign-in', '/dashboard', '/roster', '/missions', '/threats'];
  const seenNonces = new Set();

  for (const route of routes) {
    const response = await page.goto(`${ORIGIN}${route}`, { waitUntil: 'networkidle' });
    await page.waitForTimeout(300);

    const csp = response.headers()['content-security-policy'] ?? '';
    if (/(default-src|script-src|script-src-elem|script-src-attr|style-src-elem)[^;]*unsafe-inline|unsafe-eval/i.test(csp)) {
      throw new Error(`Route ${route} emitted unsafe CSP: ${csp}`);
    }
    if (!csp.includes("script-src-attr 'none'")) {
      throw new Error(`Route ${route} missing script-src-attr 'none': ${csp}`);
    }
    const nonceMatch = csp.match(/'nonce-([^']+)'/);
    if (!nonceMatch) {
      throw new Error(`Route ${route} missing CSP nonce in header: ${csp}`);
    }
    seenNonces.add(nonceMatch[1]);

    const appRootNonce = await page.locator('app-root').getAttribute('ngcspnonce');
    if (appRootNonce !== nonceMatch[1]) {
      throw new Error(`Route ${route} ngCspNonce mismatch: header=${nonceMatch[1]} dom=${appRootNonce}`);
    }

    const pageViolations = await page.evaluate(() => window.__cspViolations);
    for (const v of pageViolations) {
      cspViolations.push({ route, ...v });
    }
  }

  await browser.close();

  if (seenNonces.size < routes.length) {
    throw new Error(`Expected distinct per-request CSP nonces across ${routes.length} loads, got ${seenNonces.size}`);
  }

  if (cspViolations.length > 0) {
    console.error('CSP violations detected under strict nonced CSP:', JSON.stringify(cspViolations, null, 2));
    process.exit(1);
  }

  const realErrors = consoleErrors.filter((e) => !/favicon\.ico/i.test(e));
  if (realErrors.length > 0) {
    console.error('Console errors detected under strict nonced CSP:', realErrors);
    process.exit(1);
  }

  console.log(`CSP nonce browser check passed: ${routes.length} routes rendered with ${seenNonces.size} distinct nonces, zero unsafe-inline, zero CSP violations.`);
} finally {
  bff.kill('SIGTERM');
}
