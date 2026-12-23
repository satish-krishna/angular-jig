#!/usr/bin/env node
// Runs the whole application locally for real, with one command and no Docker:
//   DevIdp               http://localhost:5100   OpenID Connect provider (OpenIddict, test users)
//   SampleDownstreamApi  http://localhost:5002   the downstream API the BFF proxies to
//   BffHost              https://localhost:5001  the BFF; open this one in the browser
//   ng serve             http://localhost:4200   the SPA, reached through the BFF, never directly
//
// Sign in as commander / hero123 or operator / hero123. Ctrl+C stops everything.
// The BFF needs a trusted HTTPS dev certificate once per machine: dotnet dev-certs https --trust

import { spawn, spawnSync } from 'node:child_process';
import { get as httpsGet } from 'node:https';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = resolve(fileURLToPath(new URL('../..', import.meta.url)));
const IDP = 'http://localhost:5100';
const API = 'http://localhost:5002';
const BFF = 'https://localhost:5001';
const SPA = 'http://localhost:4200';

const procs = [];

function start(name, command, args, options) {
  const proc = spawn(command, args, {
    stdio: ['ignore', 'pipe', 'pipe'],
    shell: process.platform === 'win32',
    ...options,
  });
  const prefix = `[${name}]`.padEnd(8);
  const relay = (stream) => (chunk) => {
    for (const line of chunk.toString('utf8').split(/\r?\n/)) {
      if (line.trim()) stream.write(`${prefix} ${line}\n`);
    }
  };
  proc.stdout.on('data', relay(process.stdout));
  proc.stderr.on('data', relay(process.stderr));
  proc.on('exit', (code) => {
    console.log(`${prefix} exited with code ${code}`);
    if (!stopping) stopAll(1);
  });
  procs.push(proc);
  return proc;
}

// The BFF uses the ASP.NET Core dev certificate, which Node does not trust; this probe only asks
// whether the port answers, so it skips certificate validation for that one request.
function httpsOk(url) {
  return new Promise((resolve) => {
    const req = httpsGet(url, { rejectUnauthorized: false }, (res) => {
      res.resume();
      resolve(res.statusCode !== undefined && res.statusCode < 500);
    });
    req.on('error', () => resolve(false));
  });
}

// A first run restores and builds every project, so allow several minutes.
async function waitFor(url, label) {
  for (let i = 0; i < 600; i++) {
    try {
      if (url.startsWith('https:')) {
        if (await httpsOk(url)) return;
      } else {
        const res = await fetch(url);
        if (res.ok) return;
      }
    } catch {
      // Not up yet.
    }
    await new Promise((r) => setTimeout(r, 500));
  }
  throw new Error(`${label} did not start at ${url}`);
}

// On Windows the children run under a cmd.exe shell, and killing the shell leaves dotnet and ng
// running; taskkill /T stops the whole tree. Elsewhere a signal to the child is enough.
function killTree(proc) {
  if (proc.exitCode !== null || proc.pid === undefined) return;
  if (process.platform === 'win32') {
    spawnSync('taskkill', ['/PID', String(proc.pid), '/T', '/F'], { stdio: 'ignore' });
  } else {
    proc.kill('SIGTERM');
  }
}

let stopping = false;
function stopAll(code = 0) {
  if (stopping) return;
  stopping = true;
  for (const proc of procs) killTree(proc);
  process.exit(code);
}
process.on('SIGINT', () => stopAll(0));
process.on('SIGTERM', () => stopAll(0));
process.on('SIGHUP', () => stopAll(0));

const devEnv = { ...process.env, ASPNETCORE_ENVIRONMENT: 'Development' };

try {
  start(
    'idp',
    'dotnet',
    ['run', '--project', join(ROOT, 'bff', 'src', 'DevIdp'), '--', '--urls', IDP],
    {
      env: { ...devEnv, DevIdp__Issuer: `${IDP}/` },
    },
  );
  await waitFor(`${IDP}/.well-known/openid-configuration`, 'DevIdp');

  start(
    'api',
    'dotnet',
    ['run', '--project', join(ROOT, 'bff', 'src', 'SampleDownstreamApi'), '--', '--urls', API],
    {
      env: { ...devEnv, Auth__IdpAuthority: IDP, Auth__RequireHttpsMetadata: 'false' },
    },
  );

  start('spa', 'npx', ['ng', 'serve', '--port', '4200'], { cwd: ROOT, env: process.env });

  start(
    'bff',
    'dotnet',
    ['run', '--project', join(ROOT, 'bff', 'src', 'BffHost'), '--', '--urls', BFF],
    {
      env: {
        ...devEnv,
        Bff__Oidc__Authority: IDP,
        Bff__DownstreamApiBaseUrl: API,
        Bff__SpaDevServerUrl: SPA,
      },
    },
  );

  await waitFor(`${API}/api/public/ping`, 'SampleDownstreamApi');
  await waitFor(SPA, 'ng serve');
  await waitFor(`${BFF}/bff/session`, 'BffHost');
  console.log(`\nReady. Open ${BFF} and sign in as commander / hero123 (or operator / hero123).\n`);
} catch (err) {
  // Without this, a startup timeout exits Node and leaves dotnet and ng holding the ports.
  console.error(`\n${err.message}. Stopping everything.`);
  stopAll(1);
}
