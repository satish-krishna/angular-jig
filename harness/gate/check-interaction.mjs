#!/usr/bin/env node
// Interaction check: does the page WORK, not merely render.
//
// WHY THIS EXISTS. The capstone's finding #1 was that every fatal defect it
// measured was a dependency-injection or composition failure, that no AST rule
// reaches any of them, and that "a browser sees all three instantly". The
// remedy adopted was check-boot.mjs. That remedy is narrower than the finding:
// check-boot RENDERS each route and never INTERACTS with it, and every defect
// in that class lives behind a trigger by definition.
//
// The Hero Ops Console build then demonstrated the gap twice, in one run:
//
//   Task 6  Three hlm-select overlays were written without *hlmSelectPortal.
//           BrnOverlayContent registers its template only under `*` syntax, so
//           BrnOverlay._content stayed undefined and open() returned early --
//           the popover could never open, and the un-templated content rendered
//           as permanently-visible inline DOM. Four counters read zero, 42
//           tests passed, and `check-boot --route settings` was green.
//
//   Final   Six form dialogs had no close path at all. Save wrote the record
//           and left the dialog open with the form still populated, so a second
//           click created a duplicate. Same clean board, same green boot check.
//
// Neither is reachable from jsdom either: the unit suite cannot drive a CDK
// overlay, because jsdom provides neither ResizeObserver nor scrollIntoView.
// A real browser is the only instrument that sees this class, which is what
// this check is.
//
// WHAT IT DOES. For each route, it clicks every element carrying a known
// overlay trigger attribute, and asserts three things: an overlay becomes
// visible, dismissing it makes the overlay go away, and the console stays
// clean throughout. That triad is exactly the shape of both defects above.
//
// The app no longer fakes a user, so the check runs against the real stack (DevIdp, AppApi on a
// throwaway seeded database, BffHost serving the build): it signs in through DevIdp and checks every
// routed page, then repeats the pages a guest may open as a guest. Routes come from the router config,
// with a parameterized route filled in by following the first link to it. It does not build; run
// `npm run build` first.
//
// Usage:
//   node harness/gate/check-interaction.mjs
//   node harness/gate/check-interaction.mjs --route missions --route settings
//   node harness/gate/check-interaction.mjs --json

import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';
import { launchChromium, openContext } from '../playwright/serve-and-visit.mjs';
import { withStack, discoverRoutes, passesFor, assertOnRoute } from '../../bff/scripts/lib/stack.mjs';

const ROOT = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const DIST = join(ROOT, 'dist', 'angular-jig', 'browser');

// Elements that are supposed to open an overlay. Each entry is a CSS selector
// and the selector for the surface it should produce.
const TRIGGERS = [
  { name: 'dialog', trigger: '[hlmDialogTrigger]', surface: 'hlm-dialog-content' },
  // Only the button HlmSelectTrigger renders. An earlier draft also matched
  // `button[id][aria-haspopup]`, which catches dialog triggers too -- they
  // carry aria-haspopup="dialog" -- so the check clicked a dialog and then
  // reported that no select had opened. A checker with a false positive gets
  // switched off, so the selector is exact.
  { name: 'select', trigger: 'hlm-select-trigger button', surface: 'hlm-select-content' },
];

const argv = process.argv.slice(2);
const asJson = argv.includes('--json');
const only = [];
for (let i = 0; i < argv.length; i++) if (argv[i] === '--route') only.push(argv[++i]);

const findings = [];
const checks = [];

/** Exercises every overlay trigger on one route. `page` is already signed in (or a guest). */
async function checkRoute(page, origin, route, pass) {
  const url = `${origin}/${route}`;
  let consoleErrors = [];
  const onConsole = (m) => m.type() === 'error' && consoleErrors.push(m.text());
  const onPageError = (e) => consoleErrors.push(String(e));
  page.on('console', onConsole);
  page.on('pageerror', onPageError);
  try {
    await page.goto(url, { waitUntil: 'networkidle' });
    await page.waitForTimeout(250);
    try {
      assertOnRoute(page, route);
    } catch (e) {
      findings.push({ pass, route, kind: 'route', detail: e.message });
      return;
    }

    for (const kind of TRIGGERS) {
      const triggers = page.locator(kind.trigger);
      const count = await triggers.count();

      for (let i = 0; i < count; i++) {
        const label = `${pass} ${route} :: ${kind.name}[${i}]`;
        consoleErrors = [];

        // An overlay content element visible BEFORE anything is clicked means the
        // content was never portalled -- it rendered inline. That is the Task 6
        // defect, and it is visible without clicking anything.
        const leakedBefore = await page.locator(`${kind.surface}:visible`).count();
        if (leakedBefore > 0) {
          findings.push({
            pass,
            route,
            kind: kind.name,
            detail: `${kind.surface} is visible before any trigger was clicked (${leakedBefore} of them) -- the content is not on its portal, so it renders inline and the overlay can never open`,
          });
          break;
        }

        try {
          await triggers.nth(i).click({ timeout: 5000 });
        } catch {
          // A trigger that cannot be clicked (offscreen, covered) is not a
          // defect this check is designed to judge; skip it rather than
          // manufacture a finding.
          continue;
        }
        await page.waitForTimeout(350);

        const opened = await page.locator(`${kind.surface}:visible`).count();
        checks.push({ label, opened: opened > 0 });

        if (opened === 0) {
          findings.push({
            pass,
            route,
            kind: kind.name,
            detail: `clicking ${kind.trigger} #${i} produced no visible ${kind.surface} -- the overlay does not open`,
          });
          continue;
        }

        await page.keyboard.press('Escape');
        await page.waitForTimeout(350);
        const stillOpen = await page.locator(`${kind.surface}:visible`).count();
        if (stillOpen > 0) {
          findings.push({
            pass,
            route,
            kind: kind.name,
            detail: `${kind.surface} opened by ${kind.trigger} #${i} did not close on Escape -- it has no dismissal path`,
          });
          // Reload rather than leave a modal trapping subsequent clicks.
          await page.goto(url, { waitUntil: 'networkidle' });
          await page.waitForTimeout(250);
        }

        if (consoleErrors.length) {
          findings.push({
            pass,
            route,
            kind: kind.name,
            detail: `console error while operating ${kind.trigger} #${i}: ${consoleErrors[0]}`,
          });
        }
      }
    }
  } finally {
    page.off('console', onConsole);
    page.off('pageerror', onPageError);
  }
}

const browser = await launchChromium();
let routeCount = 0;
try {
  await withStack({ dist: DIST, seed: true }, async (stack) => {
    const routes = await discoverRoutes(browser, stack, { only, log: (m) => console.error(m) });
    if (routes.length === 0) throw new Error('No routes to check: the router config lists no pages.');
    for (const pass of passesFor(stack, routes)) {
      if (pass.routes.length === 0) continue;
      const { context, page } = await openContext(browser, { width: 1600, height: 1200, authenticate: pass.authenticate });
      try {
        for (const route of pass.routes) {
          await checkRoute(page, stack.bffOrigin, route.path, pass.label);
          routeCount++;
        }
      } finally {
        await context.close();
      }
    }
  });
} finally {
  await browser.close();
}

if (checks.length === 0) {
  findings.push({ pass: 'all', route: '*', kind: 'coverage', detail: 'no overlay was exercised on any route, so this run proved nothing; the pages rendered without a dialog or select trigger (or never rendered the real screen)' });
}

const tally = { totals: { overlaysExercised: checks.length, failures: findings.length }, findings };

if (asJson) {
  console.log(JSON.stringify(tally, null, 2));
} else if (findings.length === 0) {
  console.log(
    `interaction check passed: ${checks.length} overlay(s) across ${routeCount} route visit(s) (signed in, then as a guest) opened, closed, and logged no errors`,
  );
} else {
  for (const f of findings) console.log(`FAIL  [${f.pass}] ${f.route}  [${f.kind}]  ${f.detail}`);
  console.log(`\ninteraction check FAILED: ${findings.length} finding(s) across ${checks.length} overlay(s)`);
}

process.exit(findings.length === 0 ? 0 : 1);
