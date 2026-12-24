#!/usr/bin/env node
// Proves the schematic's output arrives green. On a throwaway basis it generates the three
// fixtures into this worktree's own src/app with the real Angular CLI, compares every file to the
// golden exemplars, then runs the build, lint, stylelint, the unit tests and the five structural
// counters, the app-css gate hook on every generated stylesheet and template, a boot check
// of the generated routes, the routing gate's shell check, and `dotnet test` on the BFF solution with the generated
// modules and tests in it. It always restores what it wrote afterwards: src/app, and the BFF files the entity kind
// emits (git checkout + git clean on exactly those paths).
//
//   node schematics/verify-arrives-green.mjs [--counters-ref <git ref>]
//
// It refuses to start when src/app or one of the BFF files it writes has uncommitted changes, because the
// restore step would destroy them.
//
// The counters are read from a git ref (default: HEAD, the committed harness/counter) into a temporary
// folder inside the worktree, so Node resolves their packages from node_modules and a substrate that
// strips harness/ can still name a ref that has them; the folder is deleted again at the end. They
// judge only the files the generator wrote: this script proves the generator's output, not the app
// around it, and a hand-written app that predates a rule would otherwise fail it.

import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { dirname, join, relative } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const FIXTURES = ['book', 'member', 'loan']; // referenced entities first; these have golden exemplars
// Novel specs with no golden file. They exist to prove that output for specs nobody has seen before
// type-checks, not just that it parses: optional fields of every type, an entity-only spec, a boolean
// filter, an enum filter, single and many refs, numbers without bounds, dates.
const NOVEL = ['gadget', 'ticket', 'shipment', 'status-note'];
// Shared files every entity edits: a golden holds one entity's edit, the tree holds all of them.
const ACCUMULATING = ['src/app/app.routes.ts', 'bff/src/BffHost/appsettings.json', 'bff/src/AppApi/Entities/EntityRegistry.g.cs'];
const COUNTERS = [
  ['seal', 'counter.mjs'],
  ['component-shape', 'component-shape-counter.mjs'],
  ['freeloader', 'freeloader-counter.mjs'],
  ['layout', 'layout-counter.mjs'],
  ['bem', 'bem-counter.mjs'],
];
const tmp = join(root, '.verify-tmp');
const args = process.argv.slice(2);
const refIndex = args.indexOf('--counters-ref');
const countersRef = refIndex >= 0 ? args[refIndex + 1] : 'HEAD';

const NL = String.fromCharCode(10);
const stripAnsi = (s) => s.replace(/\u001b\[[0-9;]*m/g, '');
const run = (command, argv, options = {}) => {
  const r = spawnSync(command, argv, { cwd: root, encoding: 'utf8', shell: process.platform === 'win32', maxBuffer: 64 * 1024 * 1024, ...options });
  return { status: r.status ?? 1, out: stripAnsi(`${r.stdout ?? ''}${r.stderr ?? ''}`) };
};

const results = [];
const record = (name, ok, detail) => {
  results.push({ name, ok, detail });
  console.log(`${ok ? 'PASS' : 'FAIL'}  ${name}${detail ? `: ${detail}` : ''}`);
};

// Everything the generation writes and the restore step reverts.
const OWNED = [
  'src/app',
  'bff/src/AppApi/Contracts',
  'bff/src/AppApi/Entities',
  'bff/src/BffHost/appsettings.json',
  'bff/tests/BffHost.Tests/Entities',
];
const dirty = run('git', ['status', '--porcelain', '--', ...OWNED]).out.trim();
if (dirty) {
  console.error(`Refusing to run: files the generation writes have uncommitted changes that the restore step would destroy:\n${dirty}`);
  process.exit(2);
}

function walk(dir) {
  const out = [];
  for (const entry of readdirSync(dir).sort()) {
    const full = join(dir, entry);
    if (statSync(full).isDirectory()) out.push(...walk(full));
    else out.push(full);
  }
  return out;
}

const hadDist = existsSync(join(root, 'dist'));
let exitCode = 0;
const createdSpecs = []; // spec files step 6 adds under specs/, removed again in the restore
let createdSpecsDir = false;
let builtRelease = false;
try {
  // 1. Generate with the real CLI.
  let generated = 0;
  const touched = new Set(); // every file the generation created or updated
  const collect = (out) => {
    for (const m of out.matchAll(/^(?:CREATE|UPDATE) (\S+)/gm)) touched.add(m[1]);
  };
  for (const name of FIXTURES) {
    const r = run('npx', ['ng', 'generate', 'slice', '--spec', `schematics/slice/fixtures/${name}.json`, '--force']);
    collect(r.out);
    const created = (r.out.match(/^(CREATE|UPDATE) /gm) ?? []).length;
    generated += created;
    record(`ng generate slice --spec ${name}.json`, r.status === 0 && created > 0 && !/WARNING/.test(r.out), `${created} files written`);
    if (r.status !== 0) throw new Error(r.out);
  }

  for (const name of NOVEL) {
    const r = run('npx', ['ng', 'generate', 'slice', '--spec', `schematics/slice/fixtures/novel/${name}.json`, '--force']);
    collect(r.out);
    const created = (r.out.match(/^(CREATE|UPDATE) /gm) ?? []).length;
    record(`ng generate slice --spec novel/${name}.json`, r.status === 0 && created > 0 && !/WARNING/.test(r.out), `${created} files written`);
    if (r.status !== 0) throw new Error(r.out);
  }

  // Reruns (Decision G2): over unchanged output a rerun succeeds and writes nothing; over a file a
  // person changed it refuses without --force; --force puts the generator's bytes back.
  const unchanged = run('npx', ['ng', 'generate', 'slice', '--spec', 'schematics/slice/fixtures/book.json']);
  record('rerun over unchanged output writes nothing', unchanged.status === 0 && !/^(CREATE|UPDATE) /m.test(unchanged.out), `exit ${unchanged.status}`);
  const edited = join(root, 'src', 'app', 'book', 'book.schema.ts');
  const original = readFileSync(edited, 'utf8');
  writeFileSync(edited, `${original}// edited by hand${NL}`);
  const refused = run('npx', ['ng', 'generate', 'slice', '--spec', 'schematics/slice/fixtures/book.json']);
  record('rerun over a changed file refuses without --force', refused.status !== 0 && /already exists/.test(refused.out), `exit ${refused.status}`);
  const forced = run('npx', ['ng', 'generate', 'slice', '--spec', 'schematics/slice/fixtures/book.json', '--force']);
  record('rerun with --force restores the generator output', forced.status === 0 && readFileSync(edited, 'utf8') === original, `exit ${forced.status}`);
  collect(forced.out);

  // The contract JSON the generator wrote must be what the real export derives from the generated schema files:
  // fixtures and novel specs alike.
  const contracts = run('node', ['scripts/contracts.mjs', '--check']);
  record('check:contracts finds every generated contract up to date', contracts.status === 0, stripAnsi(contracts.out).slice(0, 600));

  // 2. What the CLI wrote is what the golden exemplars say it should write, byte for byte.
  let compared = 0;
  const mismatched = [];
  for (const name of FIXTURES) {
    const goldenRoot = join(root, 'schematics', 'slice', 'golden', name);
    for (const file of walk(goldenRoot)) {
      const rel = relative(goldenRoot, file).replace(/\\/g, '/');
      if (ACCUMULATING.includes(rel)) continue; // accumulate across fixtures, checked below
      compared++;
      if (readFileSync(file, 'utf8') !== readFileSync(join(root, rel), 'utf8')) mismatched.push(rel);
    }
  }
  const routes = readFileSync(join(root, 'src/app/app.routes.ts'), 'utf8');
  const routesOk = ["path: 'books'", "path: 'members'", "path: 'loans'"].every((p) => routes.includes(p));
  const settings = JSON.parse(readFileSync(join(root, 'bff/src/BffHost/appsettings.json'), 'utf8')).Bff.ApiRoutes.map((r) => r.RouteId);
  const routesBff = ['books', 'members', 'loans'].every((p) => ['list', 'get', 'create', 'update', 'delete'].every((v) => settings.includes(`api-${p}-${v}`)));
  const registry = readFileSync(join(root, 'bff/src/AppApi/Entities/EntityRegistry.g.cs'), 'utf8');
  const registryOk = ['Books.BookModule', 'Loans.LoanModule', 'Members.MemberModule'].every((m) => registry.includes(m));
  record('CLI output equals the golden exemplars', mismatched.length === 0 && routesOk && routesBff && registryOk, `${compared} files compared${mismatched.length ? `, differing: ${mismatched.join(', ')}` : ''}; routes added: ${routesOk}; BFF routes: ${routesBff}; registry: ${registryOk}`);

  // 3. The gates.
  // A real type check of the application and of the specs, which transpile-only checks never do.
  for (const project of ['tsconfig.app.json', 'tsconfig.spec.json']) {
    const tsc = run('npx', ['tsc', '-p', project, '--noEmit']);
    record(`tsc -p ${project} --noEmit`, tsc.status === 0, tsc.status === 0 ? '0 errors' : tsc.out.split('\n').slice(0, 30).join('\n'));
  }

  const build = run('npm', ['run', 'build']);
  const bundle = /Application bundle generation complete/.test(build.out);
  record('npm run build', build.status === 0 && bundle, bundle ? 'bundle generated' : build.out.split('\n').slice(-15).join('\n'));

  const lint = run('npm', ['run', 'lint']);
  record('npm run lint', lint.status === 0, lint.status === 0 ? '0 problems' : lint.out.split('\n').slice(-30).join('\n'));

  const style = run('npx', ['stylelint', 'src/**/*.css']);
  record('stylelint src/**/*.css', style.status === 0, style.status === 0 ? '0 problems' : style.out.split('\n').slice(-20).join('\n'));

  const test = run('npx', ['ng', 'test', '--watch=false']);
  const files = /Test Files\s+(?:(\d+) failed \| )?(\d+) passed \((\d+)\)/.exec(test.out);
  const tests = /Tests\s+(?:(\d+) failed \| )?(\d+) passed \((\d+)\)/.exec(test.out);
  record(
    'ng test --watch=false',
    test.status === 0 && !!tests && !tests[1],
    tests ? `${tests[2]} of ${tests[3]} tests passed in ${files ? files[2] : '?'} files` : test.out.split('\n').slice(-20).join('\n'),
  );

  // 3b. Boot the generated manage routes in a real browser (check-boot builds the development configuration itself).
  // The boot check starts the real stack from the Release binaries, so they must already contain the generated
  // modules: a stale AppApi answers 404 for /api/books and the page logs it.
  builtRelease = true;
  const release = run('dotnet', ['build', 'bff/BffHost.sln', '-c', 'Release', '--nologo', '-v', 'q']);
  record('dotnet build bff/BffHost.sln -c Release with the generated modules', release.status === 0, release.status === 0 ? '' : release.out.split(NL).filter((l) => l.trim()).slice(-25).join(NL));
  const boot = run('node', ['harness/gate/check-boot.mjs', '--route', 'books', '--route', 'members', '--route', 'loans']);
  record('boot check: books, members, loans render with no runtime errors', boot.status === 0 && /boot check passed/.test(boot.out), boot.status === 0 ? '3 routes' : boot.out.split(NL).filter((l) => l.trim()).slice(-25).join(NL));

  // 3c. The generated .NET side builds and its tests pass, with the BFF's own tests beside them.
  const dotnet = run('dotnet', ['test', 'bff/BffHost.sln', '--nologo']);
  const dotnetSummary = /^(?:Passed|Failed)!.*$/gm;
  const summaries = dotnet.out.match(dotnetSummary) ?? [];
  record('dotnet test bff/BffHost.sln with the generated modules', dotnet.status === 0 && summaries.length > 0 && summaries.every((s) => s.startsWith('Passed!')), summaries.join(' | ') || dotnet.out.split(NL).filter((l) => l.trim()).slice(-25).join(NL));
  const listed = run('dotnet', ['test', 'bff/tests/BffHost.Tests', '--no-build', '--list-tests', '--filter', 'FullyQualifiedName~BffHost.Tests.Entities']);
  const missingTests = ['BooksTests', 'LoansTests', 'MembersTests'].filter((c) => !listed.out.includes(`BffHost.Tests.Entities.${c}.`));
  record('the generated BooksTests, LoansTests and MembersTests ran', listed.status === 0 && missingTests.length === 0, missingTests.length ? `not found: ${missingTests.join(', ')}` : '');

  // 4. The counters, read from a git ref and run against the files the generation wrote.
  rmSync(tmp, { recursive: true, force: true });
  mkdirSync(tmp, { recursive: true });
  const archive = spawnSync('git', ['archive', '--format=tar', '-o', join(tmp, 'counters.tar'), countersRef, 'harness/counter'], { cwd: root, encoding: 'utf8' });
  if (archive.status !== 0) throw new Error(`Could not read harness/counter from git ref "${countersRef}": ${archive.stderr}`);
  const tar = spawnSync('tar', ['-xf', 'counters.tar'], { cwd: tmp, encoding: 'utf8' });
  if (tar.status !== 0) throw new Error(`Could not extract the counters: ${tar.stderr}`);
  const written = [...touched].filter((f) => f.startsWith('src/') && existsSync(join(root, f))).map((f) => join(root, f));
  for (const [label, script] of COUNTERS) {
    const r = spawnSync('node', [join('harness', 'counter', script), '--root', root, ...written], { cwd: tmp, encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 });
    let totals = null;
    try {
      const json = JSON.parse(r.stdout);
      // bem-counter prints { bem: { totals }, expanded: { seal, layout } }; the others print { totals }.
      totals = label === 'bem' ? json.bem.totals : json.totals;
    } catch {
      /* reported below */
    }
    record(`counter ${label}`, r.status === 0 && totals?.all === 0, totals ? `all = ${totals.all}` : stripAnsi(r.stderr).slice(0, 300));
  }

  // 5. The app-css gate hook on every stylesheet and template the generation wrote.
  const gated = [...touched].filter((f) => /\.(css|html)$/i.test(f) && f.startsWith('src/app/') && existsSync(join(root, f))).sort();
  let gatePass = 0;
  for (const rel of gated) {
    const payload = JSON.stringify({ tool_name: 'Write', tool_input: { file_path: join(root, rel) } });
    const r = spawnSync('node', [join('.claude', 'hooks', 'check-app-css.mjs')], { cwd: root, input: payload, encoding: 'utf8' });
    const ok = r.status === 0;
    if (ok) gatePass++;
    record(`gate hook check-app-css ${rel}`, ok, ok ? '' : stripAnsi(`${r.stdout ?? ''}${r.stderr ?? ''}`).slice(0, 600));
  }
  record('gate hook checked every generated css and html file', gated.length > 0 && gatePass === gated.length, `${gatePass} of ${gated.length} files`);

  // 6. The routing gate's shell check: every generator-owned TypeScript file the CLI wrote starts with the header.
  // The hook owns an entity's files only while specs/<entity>.json exists, so the fixtures are put there first;
  // without them it owns nothing and this check could not fail.
  if (!existsSync(join(root, 'specs'))) {
    mkdirSync(join(root, 'specs'));
    createdSpecsDir = true;
  }
  for (const [name, dir] of [...FIXTURES.map((n) => [n, '']), ...NOVEL.map((n) => [n, 'novel'])]) {
    const target = join(root, 'specs', `${name}.json`);
    if (existsSync(target)) continue;
    writeFileSync(target, readFileSync(join(root, 'schematics', 'slice', 'fixtures', dir, `${name}.json`)));
    createdSpecs.push(target);
  }
  const routeCheck = () =>
    spawnSync('node', [join('.claude', 'hooks', 'route-to-generator.mjs')], {
      cwd: root,
      input: JSON.stringify({ tool_name: 'Bash', tool_input: { command: 'ls' } }),
      encoding: 'utf8',
    });
  const routed = routeCheck();
  record('gate hook route-to-generator finds no headerless generator-owned file', routed.status === 0, stripAnsi(`${routed.stdout ?? ''}${routed.stderr ?? ''}`).slice(0, 600));
  // The negative control: the same check fails once one generated file loses its header.
  const probe = join(root, 'src', 'app', 'book', 'book.schema.ts');
  const header = readFileSync(probe, 'utf8');
  writeFileSync(probe, header.split('\n').slice(1).join('\n'));
  const stripped = routeCheck();
  writeFileSync(probe, header);
  record('gate hook route-to-generator reports a generated file without its header', stripped.status === 2 && /book\.schema\.ts/.test(stripped.stderr ?? ''), `exit ${stripped.status}`);
} catch (error) {
  record('verification could not complete', false, String(error.message ?? error).split('\n').slice(0, 20).join('\n'));
} finally {
  // 7. Restore. Always.
  rmSync(tmp, { recursive: true, force: true });
  for (const f of createdSpecs) rmSync(f, { force: true });
  if (createdSpecsDir) rmSync(join(root, 'specs'), { recursive: true, force: true });
  run('git', ['checkout', '--', 'src/app']);
  run('git', ['clean', '-fdq', '--', 'src/app']);
  // The entity kind also writes each entity's contract into the BFF's Contracts folder...
  run('git', ['clean', '-fq', '--', 'bff/src/AppApi/Contracts/*.schema.json']);
  // ...its server seed and module under AppApi/Entities/<Plural>/, and its tests under the BFF test project...
  run('git', ['clean', '-fq', '--', 'bff/src/AppApi/Entities/*/*.seed.json', 'bff/src/AppApi/Entities/*/*Module.cs', 'bff/tests/BffHost.Tests/Entities']);
  // ...and edits two shared BFF files: the route allowlist and the module registry.
  run('git', ['checkout', '--', 'bff/src/BffHost/appsettings.json', 'bff/src/AppApi/Entities/EntityRegistry.g.cs']);
  // Remove the entity folders the generation created, once empty.
  const entitiesDir = join(root, 'bff', 'src', 'AppApi', 'Entities');
  if (existsSync(entitiesDir)) {
    for (const entry of readdirSync(entitiesDir)) {
      const dir = join(entitiesDir, entry);
      if (statSync(dir).isDirectory() && readdirSync(dir).length === 0) rmSync(dir, { recursive: true, force: true });
    }
  }
  if (!hadDist) rmSync(join(root, 'dist'), { recursive: true, force: true });
  // The Release binaries now hold the generated modules; rebuild them from the restored sources so the next gate that
  // starts the real stack does not serve routes the committed tree does not have.
  if (builtRelease) run('dotnet', ['build', 'bff/BffHost.sln', '-c', 'Release', '--nologo', '-v', 'q']);
  const left = run('git', ['status', '--porcelain', '--', ...OWNED]).out.trim();
  record('src/app and the generated BFF files restored to the committed state', left === '', left);
}

const failed = results.filter((r) => !r.ok);
console.log(`\n${failed.length === 0 ? 'ARRIVES GREEN' : `NOT GREEN: ${failed.length} failing`} (${results.length} checks)`);
exitCode = failed.length === 0 ? 0 : 1;
process.exit(exitCode);
