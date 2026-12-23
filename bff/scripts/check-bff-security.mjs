#!/usr/bin/env node
// Mechanical BFF security guardrail gate (v2 hardened).
// Fails CI if a change weakens strict cookies, disables CORS/JWT checks,
// introduces unsafe-inline/unsafe-eval, leaks id_token_hint or unsigned guest headers,
// adds an unannotated BFF endpoint, or stores tokens in Angular auth code.

import { readdirSync, readFileSync, statSync } from 'node:fs';
import { join, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = resolve(fileURLToPath(new URL('../..', import.meta.url)));
const BFF_SRC = join(ROOT, 'bff', 'src');
const ANGULAR_AUTH_LIB = join(ROOT, 'libs', 'bff-auth', 'src');
const ANGULAR_APP = join(ROOT, 'src', 'app');

function walk(dir, ext) {
  const results = [];
  for (const entry of readdirSync(dir)) {
    if (entry === 'bin' || entry === 'obj' || entry === 'node_modules') continue;
    const full = join(dir, entry);
    const st = statSync(full);
    if (st.isDirectory()) {
      results.push(...walk(full, ext));
    } else if (full.endsWith(ext)) {
      results.push(full);
    }
  }
  return results;
}

const failures = [];

function checkPattern(file, content, regex, rule, reason) {
  const lines = content.split('\n');
  for (let i = 0; i < lines.length; i++) {
    if (/^\s*\/\//.test(lines[i])) continue;
    if (regex.test(lines[i])) {
      failures.push({
        file: relative(ROOT, file),
        line: i + 1,
        rule,
        reason,
        snippet: lines[i].trim(),
      });
    }
  }
}

// 1. Backend BFF library, host, and Downstream API invariants
const csFiles = walk(BFF_SRC, '.cs');
for (const file of csFiles) {
  // Forward slashes on every OS: the startsWith checks below never matched Windows paths before.
  const rel = relative(ROOT, file).replaceAll('\\', '/');
  const content = readFileSync(file, 'utf8');

  checkPattern(file, content, /SameSiteMode\.(Lax|None)/, 'strict-cookies-only', 'All BFF cookies must use SameSiteMode.Strict (ADR-0002).');
  checkPattern(file, content, /HttpOnly\s*=\s*false/, 'httponly-cookies-only', 'All BFF cookies must be HttpOnly (ADR-0001).');
  checkPattern(file, content, /Secure\s*=\s*false|CookieSecurePolicy\.None/, 'secure-cookies-only', 'All BFF cookies must be Secure (ADR-0002).');
  checkPattern(file, content, /\b(AllowAnyOrigin|UseCors|AddCors|WithOrigins)\b/, 'no-cors-on-bff', 'Cross-origin CORS must remain disabled on BFF endpoints (ADR-0003).');
  checkPattern(file, content, /ValidateIssuerSigningKey\s*=\s*false|ValidateLifetime\s*=\s*false|ValidateIssuer\s*=\s*false|ValidateAudience\s*=\s*false/, 'strict-jwt-validation', 'JWT signature, issuer, audience, and lifetime validation must remain enabled.');
  checkPattern(file, content, /(default-src|script-src|script-src-elem|script-src-attr|style-src-elem)[^;]*unsafe-inline|unsafe-eval/i, 'strict-nonced-csp', 'CSP must never allow unsafe-inline in script-src/style-src-elem/default-src or unsafe-eval anywhere (ADR-0001).');
  checkPattern(file, content, /["']id_token_hint["']/, 'no-id-token-hint-on-logout', 'Logout must never send id_token_hint through the browser (ADR-0001).');
  checkPattern(file, content, /["']X-Bff-Guest-Id["']/, 'no-guest-identity-downstream', 'Guests belong to the BFF: downstream calls carry only the BFF client-credentials token and never identify the guest, so no X-Bff-Guest-Id header (ADR-0004).');

  if (!rel.endsWith('BffCookieService.cs')) {
    checkPattern(file, content, /Cookies\.(Append|Delete)\s*\(/, 'single-cookie-choke-point', 'All cookies must be issued/cleared exclusively through BffCookieService.');
  }

  // 2. Every mapped endpoint in StrictBff.AspNetCore or BffHost must declare RequireUiXhr() or AllowProtocolException(...)
  const isBffEndpointFile =
    rel.startsWith('bff/src/StrictBff.AspNetCore/Endpoints/') ||
    rel.startsWith('bff/src/StrictBff.AspNetCore/Proxy/') ||
    rel === 'bff/src/StrictBff.AspNetCore/StrictBffExtensions.cs' ||
    rel.startsWith('bff/src/BffHost/Endpoints/') ||
    rel === 'bff/src/BffHost/Program.cs';

  if (isBffEndpointFile) {
    const mapMatches = [...content.matchAll(/app\.(Map|MapGet|MapPost|MapPut|MapDelete|MapPatch|MapMethods|MapFallback)\s*\(/g)];
    for (const match of mapMatches) {
      const start = match.index;
      const rest = content.slice(start);
      const nextMapIdx = rest.slice(1).search(/\n\s*app\.(Map|MapGet|MapPost|MapPut|MapDelete|MapPatch|MapMethods|MapFallback)\s*\(/);
      const statementSlice = nextMapIdx === -1 ? rest : rest.slice(0, nextMapIdx + 1);
      if (!/\.RequireUiXhr\s*\(|\.AllowProtocolException\s*\(/.test(statementSlice)) {
        const lineNum = content.slice(0, start).split('\n').length;
        failures.push({
          file: rel,
          line: lineNum,
          rule: 'explicit-endpoint-access-policy',
          reason: 'Every BFF endpoint must declare .RequireUiXhr() or .AllowProtocolException(...) (ADR-0003).',
          snippet: content.split('\n')[lineNum - 1].trim(),
        });
      }
    }
  }
}

// 3. Frontend Angular auth library (@angular-jig/bff-auth) token-isolation invariants
const authLibTsFiles = walk(ANGULAR_AUTH_LIB, '.ts').filter((f) => !f.endsWith('.spec.ts'));
for (const file of authLibTsFiles) {
  const content = readFileSync(file, 'utf8');
  checkPattern(file, content, /\b(localStorage|sessionStorage)\b/, 'no-browser-token-storage', 'Auth library must never touch localStorage or sessionStorage (ADR-0001).');
  checkPattern(file, content, /document\.cookie/, 'no-js-cookie-access', 'Auth library must never read or write cookies from JS (ADR-0001).');
  checkPattern(file, content, /['"]Authorization['"]\s*:/i, 'no-browser-bearer-headers', 'Angular must never attach Authorization headers; BffHost owns all tokens (ADR-0001).');
}

// 4. App-wide JS cookie and Bearer-header isolation invariants
const appTsFiles = walk(ANGULAR_APP, '.ts').filter((f) => !f.endsWith('.spec.ts'));
for (const file of appTsFiles) {
  const content = readFileSync(file, 'utf8');
  checkPattern(file, content, /document\.cookie/, 'no-js-cookie-access', 'Angular app must never read or write cookies from JS (ADR-0001).');
  checkPattern(file, content, /['"]Authorization['"]\s*:/i, 'no-browser-bearer-headers', 'Angular app must never attach Authorization headers; BffHost owns all tokens (ADR-0001).');
}

if (failures.length > 0) {
  console.error(`BFF security guardrail check FAILED with ${failures.length} violation(s):\n`);
  for (const f of failures) {
    console.error(`  [${f.rule}] ${f.file}:${f.line}`);
    console.error(`    ${f.reason}`);
    console.error(`    > ${f.snippet}\n`);
  }
  process.exit(1);
}

console.log(
  `BFF security guardrail check passed (${csFiles.length} C# files, ${authLibTsFiles.length} @angular-jig/bff-auth files, ${appTsFiles.length} app files).`
);
