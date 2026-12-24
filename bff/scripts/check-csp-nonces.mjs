#!/usr/bin/env node
// Real-browser CSP nonce verification: boots the real stack (DevIdp, AppApi on a throwaway seeded
// database, BffHost serving the built angular-jig SPA), signs in through DevIdp, and asserts under the
// strict nonced CSP, for every routed page: a distinct nonce per load, no unsafe-inline or
// unsafe-eval, ngCspNonce matching the header, zero securitypolicyviolation events and no console
// errors. Routes come from the router config; a parameterized route is filled in by following the
// first link to it. Run `npm run build` and `dotnet build bff/BffHost.sln -c Release` first.

import { chromium } from 'playwright';
import { withStack, discoverRoutes, signIn, assertOnRoute, DIST_DIR } from './lib/stack.mjs';

const browser = await chromium.launch();
try {
  await withStack({ dist: DIST_DIR, seed: true }, async (stack) => {
    const routes = (await discoverRoutes(browser, stack, { log: (m) => console.error(m) })).map((r) => `/${r.path}`);
    if (routes.length === 0) throw new Error('No routes to check: the router config lists no pages.');

    const context = await browser.newContext({ ignoreHTTPSErrors: true });
    const page = await context.newPage();
    await signIn(page, { bffOrigin: stack.bffOrigin });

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

    const seenNonces = new Set();

    for (const route of routes) {
      const response = await page.goto(`${stack.bffOrigin}${route}`, { waitUntil: 'networkidle' });
      await page.waitForTimeout(300);
      assertOnRoute(page, route.slice(1));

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

    await context.close();

    if (seenNonces.size < routes.length) {
      throw new Error(`Expected distinct per-request CSP nonces across ${routes.length} loads, got ${seenNonces.size}`);
    }

    if (cspViolations.length > 0) {
      console.error('CSP violations detected under strict nonced CSP:', JSON.stringify(cspViolations, null, 2));
      process.exitCode = 1;
      return;
    }

    const realErrors = consoleErrors.filter((e) => !/favicon\.ico/i.test(e));
    if (realErrors.length > 0) {
      console.error('Console errors detected under strict nonced CSP:', realErrors);
      process.exitCode = 1;
      return;
    }

    console.log(`CSP nonce browser check passed: ${routes.length} routes rendered signed in with ${seenNonces.size} distinct nonces, zero unsafe-inline, zero CSP violations.`);
  });
} catch (err) {
  console.error(err.message ?? err);
  process.exitCode = 1;
} finally {
  await browser.close();
}
