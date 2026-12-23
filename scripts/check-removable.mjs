// check:removable. The sample entities must be deletable without breaking auth wiring,
// the gates or the build. This copies the repo to a scratch directory, deletes every sample there, proves
// nothing left names one, and then runs the build, the tests, the lint, the BFF tests, the UI gates and the
// e2e against what remains.
//
//   node scripts/check-removable.mjs [--keep] [--no-run]
//
// --no-run stops after the deletion and the leftover search, which is the cheap half of the check.
//
// The deletion list is computed, never hard-coded: samples.json names the hand-written parts of a sample,
// and the schematic's own generateFiles(spec) names the generated ones, so a new entity needs no edit here.
// The pure steps (planDeletion, applyPlan, findReferences) are exported for scripts/check-removable.test.mjs.

import { spawnSync } from 'node:child_process';
import {
  copyFileSync,
  existsSync,
  mkdirSync,
  mkdtempSync,
  readdirSync,
  readFileSync,
  rmSync,
  rmdirSync,
  statSync,
  symlinkSync,
  writeFileSync,
} from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, relative, resolve, sep } from 'node:path';
import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';

const require = createRequire(import.meta.url);
const ROOT = resolve(dirname(fileURLToPath(import.meta.url)), '..');

const { generateFiles } = require('../schematics/slice/index.cjs');
const { parseSpec } = require('../schematics/slice/spec-schema.cjs');
const { buildContext } = require('../schematics/slice/lib/naming.cjs');
const { removeApiRoutes } = require('../schematics/slice/lib/app-settings.cjs');
const { renderRegistry, findModules, withEol, ENTITIES_DIR, REGISTRY_PATH } = require('../schematics/slice/lib/registry.cjs');
const ts = require('typescript');

const ROUTES_FILE = 'src/app/app.routes.ts';
const NAV_FILE = 'src/app/app-shell.view-model.ts';
const SETTINGS_FILE = 'bff/src/BffHost/appsettings.json';

/** Directory names skipped at any depth when looking for leftovers. */
const SKIP_DIRS = new Set(['node_modules', 'bin', 'obj', 'dist', '.git', '.angular']);
// What the leftover search does not read is chosen by content type, never by directory, so executable gate and hook
// source (where sample coupling was last found) is always read:
//  - prose and teaching text that uses a sample as its running example: markdown (except the root README.md and
//    CLAUDE.md, which every clone starts from and so are read like code), the harness's rule texts and fixtures, the skills, any *.test.* file, and the design docs, specs and the schematic's golden and fixture entities;
//  - files generated from that prose, listed one by one so a new one is a decision.
const SKIP_PREFIXES = [
  'docs/',
  'specs/',
  'schematics/slice/golden/',
  'schematics/slice/fixtures/',
  '.superpowers/',
  '.claude/skills/',
  '.agents/',
  'harness/rules/',
];
const SKIP_FILES = new Set([
  'harness/gate/pinned-shape-guidance.mjs', // generated from harness/rules/*.md
]);
const SEARCHED_DOCS = new Set(['README.md', 'CLAUDE.md']);
const SKIP_PATTERNS = [/\.md$/i, /\.test\.[^/]+$/, /(^|\/)fixtures\//];
const isSkipped = (rel) => !SEARCHED_DOCS.has(rel) && (SKIP_FILES.has(rel) || SKIP_PREFIXES.some((p) => rel.startsWith(p)) || SKIP_PATTERNS.some((re) => re.test(rel)));
const BINARY_EXT = /\.(png|jpe?g|gif|webp|ico|woff2?|ttf|eot|pdf|zip|dll|exe|pdb|db|sqlite3?)$/i;

const posix = (p) => p.split(sep).join('/');

/** The words an entity can be found by: its name, its plural and its labels, lower-cased and unique. */
export function wordsFor(spec) {
  return [...new Set([spec.entity, spec.plural, spec.labels?.singular, spec.labels?.plural].filter(Boolean).map((w) => w.toLowerCase()))];
}

/** Last segment of a path or route, before its first dot; route parameters (:id) name nothing. */
const baseWord = (path) => {
  const last = path.split('/').filter(Boolean).pop() ?? '';
  return last.startsWith(':') ? '' : last.split('.')[0].toLowerCase();
};

/**
 * One plan per sample: what to delete and which shared entries to edit.
 * @returns {{ name: string, remove: string[], missing: string[], plurals: string[], words: string[], routes: string[], navLabels: string[] }[]}
 */
export function planDeletion(root, samplesJson) {
  return samplesJson.samples.map((sample) => {
    const wanted = new Set([...sample.paths, ...sample.specs]);
    const plurals = [];
    // The words a sample is found by: its specs' entity names, plus what its screens and components are called.
    const words = new Set([...sample.paths, ...(sample.routes ?? [])].map(baseWord).filter(Boolean));
    for (const specPath of sample.specs) {
      const file = join(root, specPath);
      if (!existsSync(file)) continue;
      const parsed = parseSpec(JSON.parse(readFileSync(file, 'utf8')));
      if (!parsed.ok) throw new Error(`${specPath} is not a valid spec:\n${parsed.errors.join('\n')}`);
      const spec = parsed.spec;
      const shared = buildContext(spec).paths.entityChanges; // one file every entity feeds; the app keeps it
      for (const path of generateFiles(spec).keys()) if (path !== shared) wanted.add(path);
      plurals.push(spec.plural);
      for (const w of wordsFor(spec)) words.add(w);
    }
    const remove = [];
    const missing = [];
    for (const path of wanted) (existsSync(join(root, path)) ? remove : missing).push(path);
    // A spec that is already gone still generates paths nothing holds; only a listed path that is absent is a finding.
    const listedMissing = missing.filter((p) => sample.paths.includes(p) || sample.specs.includes(p));
    return {
      name: sample.name,
      remove,
      missing: listedMissing,
      plurals,
      words: [...words],
      routes: sample.routes ?? [],
      navLabels: sample.navLabels ?? [],
    };
  });
}

/** Remove the route objects whose `path` is in `paths`, with their line and trailing comma. */
export function removeRoutes(source, paths) {
  const sf = ts.createSourceFile(ROUTES_FILE, source, ts.ScriptTarget.Latest, true, ts.ScriptKind.TS);
  const spans = [];
  const visit = (node) => {
    if (ts.isVariableDeclaration(node) && ts.isIdentifier(node.name) && node.name.text === 'routes' && node.initializer && ts.isArrayLiteralExpression(node.initializer)) {
      for (const el of node.initializer.elements) {
        if (!ts.isObjectLiteralExpression(el)) continue;
        const path = el.properties.find((p) => ts.isPropertyAssignment(p) && p.name.getText(sf) === 'path');
        if (!path || !ts.isStringLiteralLike(path.initializer) || !paths.includes(path.initializer.text)) continue;
        const start = source.lastIndexOf('\n', el.getStart(sf)) + 1;
        let end = el.getEnd();
        if (source[end] === ',') end++;
        if (source[end] === '\r') end++;
        if (source[end] === '\n') end++;
        spans.push([start, end]);
      }
    }
    ts.forEachChild(node, visit);
  };
  visit(sf);
  let out = source;
  for (const [start, end] of spans.sort((a, b) => b[0] - a[0])) out = out.slice(0, start) + out.slice(end);
  return out;
}

/** Remove the nav entry lines whose label is in `labels`. */
export function removeNavItems(source, labels) {
  return source
    .split(/(?<=\n)/)
    .filter((line) => !labels.some((l) => line.includes(`label: '${l}'`)))
    .join('');
}

/** Remove empty parent directories of a deleted path, up to (not including) root. */
function pruneEmptyParents(root, path) {
  let dir = dirname(join(root, path));
  while (dir.length > root.length && existsSync(dir) && readdirSync(dir).length === 0) {
    rmdirSync(dir);
    dir = dirname(dir);
  }
}

/** Apply every plan to the tree at `root`. */
export function applyPlan(root, plans) {
  const read = (rel) => readFileSync(join(root, rel), 'utf8');
  const write = (rel, text) => writeFileSync(join(root, rel), text);
  for (const plan of plans) {
    for (const path of plan.remove) {
      rmSync(join(root, path), { recursive: true, force: true });
      pruneEmptyParents(root, path);
    }
    if (existsSync(join(root, ROUTES_FILE))) write(ROUTES_FILE, removeRoutes(read(ROUTES_FILE), plan.routes));
    if (existsSync(join(root, NAV_FILE))) write(NAV_FILE, removeNavItems(read(NAV_FILE), plan.navLabels));
    if (existsSync(join(root, SETTINGS_FILE))) {
      let text = read(SETTINGS_FILE);
      for (const plural of plan.plurals) text = removeApiRoutes(text, plural).text;
      write(SETTINGS_FILE, text);
    }
  }
  rebuildRegistry(root);
  // The samples are gone, so the list that names them is empty too.
  if (existsSync(join(root, 'samples.json'))) write('samples.json', JSON.stringify({ samples: [] }, null, 2) + '\n');
}

function rebuildRegistry(root) {
  const dir = join(root, ENTITIES_DIR);
  if (!existsSync(dir)) return;
  const folders = readdirSync(dir).filter((n) => statSync(join(dir, n)).isDirectory());
  const modules = findModules({
    folders,
    list: (folder) => readdirSync(join(dir, folder)),
    read: (folder, name) => readFileSync(join(dir, folder, name), 'utf8'),
  });
  const file = join(root, REGISTRY_PATH);
  const existing = existsSync(file) ? readFileSync(file, 'utf8') : undefined;
  writeFileSync(file, withEol(renderRegistry(modules), existing));
}

function* walk(root, dir = root) {
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    const full = join(dir, entry.name);
    const rel = posix(relative(root, full));
    if (entry.isDirectory()) {
      if (SKIP_DIRS.has(entry.name) || isSkipped(`${rel}/`)) continue;
      yield* walk(root, full);
    } else if (entry.isFile()) {
      if (!isSkipped(rel)) yield { full, rel };
    }
  }
}

/**
 * Every line that names one of `words` as a whole word, case-insensitively.
 * @returns {{ file: string, line: number, text: string, word: string }[]}
 */
export function findReferences(root, words) {
  if (words.length === 0) return [];
  const pattern = new RegExp(`\\b(${words.map((w) => w.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')).join('|')})\\b`, 'i');
  const hits = [];
  for (const { full, rel } of walk(root)) {
    if (BINARY_EXT.test(rel) || statSync(full).size > 2_000_000) continue;
    const buffer = readFileSync(full);
    if (buffer.subarray(0, 8000).includes(0)) continue;
    buffer
      .toString('utf8')
      .split(/\r?\n/)
      .forEach((text, i) => {
        const m = pattern.exec(text);
        if (m) hits.push({ file: rel, line: i + 1, text: text.trim().slice(0, 160), word: m[1] });
      });
  }
  return hits;
}

/** git-tracked files plus untracked, non-ignored ones: the tree a clone plus the working edits would have. */
function copyTree(from, to) {
  const listed = spawnSync('git', ['ls-files', '-z', '--cached', '--others', '--exclude-standard'], { cwd: from, encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 });
  if (listed.status !== 0) throw new Error(`git ls-files failed: ${listed.stderr}`);
  let count = 0;
  for (const rel of listed.stdout.split('\0').filter(Boolean)) {
    const source = join(from, rel);
    if (!existsSync(source) || !statSync(source).isFile()) continue; // deleted in the working tree
    mkdirSync(dirname(join(to, rel)), { recursive: true });
    copyFileSync(source, join(to, rel));
    count++;
  }
  return count;
}

const STEPS = [
  ['npm run build', 'npm run build'],
  ['npm test', 'npm test'],
  ['npm run lint', 'npm run lint'],
  // The stack launcher starts the Release binaries; `dotnet test` builds Debug.
  ['dotnet build (Release)', 'dotnet build bff/BffHost.sln -c Release --nologo -v q'],
  ['dotnet test bff/BffHost.sln', 'dotnet test bff/BffHost.sln --nologo'],
  ['npm run check:boot', 'npm run check:boot'],
  ['npm run check:interaction', 'npm run check:interaction'],
  ['npm run check:responsive', 'npm run check:responsive'],
  ['e2e (DevIdp)', 'node bff/scripts/e2e-auth.mjs'],
];

class Failure extends Error {}

/** Remove the node_modules junction (not its target), so nothing that deletes the copy can follow it. */
function dropJunction(scratch) {
  const link = join(scratch, 'node_modules');
  if (existsSync(link)) rmSync(link, { recursive: true, force: true });
}

function main() {
  const keep = process.argv.includes('--keep');
  const noRun = process.argv.includes('--no-run');
  const samples = JSON.parse(readFileSync(join(ROOT, 'samples.json'), 'utf8'));
  const scratch = mkdtempSync(join(tmpdir(), 'jig-removable-'));
  const fail = (message) => {
    throw new Failure(message);
  };
  let ok = false;
  try {
    console.log(`Copying the tree to ${scratch}`);
    console.log(`  ${copyTree(ROOT, scratch)} files`);
    symlinkSync(join(ROOT, 'node_modules'), join(scratch, 'node_modules'), 'junction');

    const plans = planDeletion(scratch, samples);
    const missing = plans.flatMap((p) => p.missing.map((m) => `${p.name}: ${m}`));
    if (missing.length) fail(`samples.json lists paths that do not exist:\n  ${missing.join('\n  ')}`);
    for (const plan of plans) console.log(`Deleting sample "${plan.name}": ${plan.remove.length} paths, routes ${plan.plurals.join(', ')}`);
    applyPlan(scratch, plans);

    const words = [...new Set(plans.flatMap((p) => p.words))];
    const hits = findReferences(scratch, words);
    if (hits.length) {
      fail(`${hits.length} reference(s) to a deleted sample remain (${words.join(', ')}):\n${hits.map((h) => `  ${h.file}:${h.line}  [${h.word}]  ${h.text}`).join('\n')}`);
    }
    console.log(`No file outside a sample names ${words.join(', ')}.`);

    for (const [label, command] of noRun ? [] : STEPS) {
      console.log(`\n=== ${label} ===`);
      const started = Date.now();
      const result = spawnSync(command, { cwd: scratch, stdio: 'inherit', shell: true });
      if (result.status !== 0) fail(`"${command}" exited with ${result.status}`);
      console.log(`--- ${label}: ok (${Math.round((Date.now() - started) / 1000)}s)`);
    }
    ok = true;
  } catch (e) {
    console.error(`\ncheck:removable FAILED: ${e instanceof Failure ? e.message : (e?.stack ?? e)}`);
  } finally {
    if (ok && !keep) {
      dropJunction(scratch);
      rmSync(scratch, { recursive: true, force: true });
      console.log('\ncheck:removable passed. Scratch copy deleted.');
    } else {
      dropJunction(scratch);
      console.log(`\n${ok ? 'check:removable passed. ' : ''}The scratch copy is kept for inspection: ${scratch}`);
      console.log(`node_modules was unlinked from it so deleting the copy cannot reach the real one. To run things there: mklink /J "${join(scratch, 'node_modules')}" "${join(ROOT, 'node_modules')}"`);
      if (!ok) process.exitCode = 1;
    }
  }
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) main();
