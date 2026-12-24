// Tests for scripts/remove-samples.mjs: it deletes what check:removable proves deletable, in the real tree, but only
// from a clean git tree, so `git checkout .` undoes it. Same temp-tree method as check-removable.test.mjs.
import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { createRequire } from 'node:module';
import { assertCleanTree, removeSamples } from './remove-samples.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const require = createRequire(import.meta.url);
const { generateFiles } = require('../schematics/slice/index.cjs');
const { parseSpec } = require('../schematics/slice/spec-schema.cjs');

const BOOK = readFileSync(join(here, '..', 'schematics', 'slice', 'fixtures', 'book.json'), 'utf8');
const SAMPLES = { samples: [{ name: 'library', specs: ['specs/book.json'], paths: ['src/app/shelf'], routes: ['shelf'], navLabels: ['Shelf'] }] };
const ROUTES = `import { Routes } from '@angular/router';

export const routes: Routes = [
  { path: '', pathMatch: 'full', redirectTo: 'home' },
  {
    path: 'shelf',
    loadComponent: () => import('./shelf/shelf').then((m) => m.Shelf),
  },
];
`;
const NAV = `export class Vm {
  readonly navItems = [
    { route: '/home', label: 'Home', icon: 'a', exact: true },
    { route: '/shelf', label: 'Shelf', icon: 'b', exact: false },
  ];
}
`;
const SETTINGS = `{
  "Bff": {
    "ApiRoutes": [
      { "RouteId": "api-me", "Path": "/api/me", "Methods": ["GET"], "Policy": "AuthenticatedOnly" },
      { "RouteId": "api-books-list", "Path": "/api/books", "Methods": ["GET"], "Policy": "GuestOrAuthenticated" }
    ]
  }
}
`;

let root;
const put = (rel, text = 'x\n') => {
  mkdirSync(dirname(join(root, rel)), { recursive: true });
  writeFileSync(join(root, rel), text);
};
const git = (...args) => {
  const r = spawnSync('git', args, { cwd: root, encoding: 'utf8' });
  assert.equal(r.status, 0, r.stderr);
};

beforeEach(() => {
  root = mkdtempSync(join(tmpdir(), 'remove-samples-test-'));
  put('samples.json', JSON.stringify(SAMPLES));
  put('specs/book.json', BOOK);
  for (const path of generateFiles(parseSpec(JSON.parse(BOOK)).spec).keys()) if (path !== 'src/app/data/entity-changes.ts') put(path);
  put('src/app/data/entity-changes.ts');
  put('src/app/shelf/shelf.ts');
  put('src/app/app.routes.ts', ROUTES);
  put('src/app/app-shell.view-model.ts', NAV);
  put('bff/src/BffHost/appsettings.json', SETTINGS);
  put('bff/src/AppApi/Entities/EntityRegistry.g.cs', 'old\n');
  git('init', '-q');
  git('add', '-A');
  git('-c', 'user.name=t', '-c', 'user.email=t@t', 'commit', '-q', '-m', 'init');
});
afterEach(() => rmSync(root, { recursive: true, force: true }));

describe('assertCleanTree', () => {
  it('accepts a clean tree', () => {
    assertCleanTree(root);
  });

  it('refuses a modified file and names it', () => {
    put('src/app/shelf/shelf.ts', 'changed\n');
    assert.throws(() => assertCleanTree(root), /src\/app\/shelf\/shelf\.ts/);
  });

  it('refuses an untracked file', () => {
    put('src/app/new.ts');
    assert.throws(() => assertCleanTree(root), /src\/app\/new\.ts/);
  });
});

describe('removeSamples', () => {
  it('deletes the sample, its route, its nav entry and its ApiRoutes, and says what it removed', () => {
    const lines = [];
    removeSamples(root, (line) => lines.push(line));

    assert.ok(!existsSync(join(root, 'src/app/shelf')));
    assert.ok(!existsSync(join(root, 'specs/book.json')));
    assert.ok(!readFileSync(join(root, 'src/app/app.routes.ts'), 'utf8').includes('shelf'));
    assert.ok(!readFileSync(join(root, 'src/app/app-shell.view-model.ts'), 'utf8').includes('Shelf'));
    assert.deepEqual(JSON.parse(readFileSync(join(root, 'bff/src/BffHost/appsettings.json'), 'utf8')).Bff.ApiRoutes.map((r) => r.RouteId), ['api-me']);
    assert.ok(lines.some((l) => l.includes('"library"')) && lines.some((l) => l.includes('deleted  src/app/shelf')), lines.join('\n'));
  });

  it('stops with a message, and deletes nothing, when samples.json lists a path that is not there', () => {
    rmSync(join(root, 'src/app/shelf'), { recursive: true });
    assert.throws(() => removeSamples(root, () => {}), /samples\.json lists paths that do not exist/);
    assert.ok(existsSync(join(root, 'specs/book.json')));
  });

  it('says so and changes nothing when no sample is listed', () => {
    writeFileSync(join(root, 'samples.json'), JSON.stringify({ samples: [] }));
    const lines = [];
    removeSamples(root, (line) => lines.push(line));
    assert.ok(lines.join('\n').includes('No samples'));
    assert.ok(existsSync(join(root, 'specs/book.json')));
  });
});
