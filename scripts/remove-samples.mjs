// remove-samples. Deletes the sample entities that samples.json lists from this working tree: the deletion check:removable proves in a scratch copy, applied for real.
// from this working tree: the deletion check:removable proves in a scratch copy, applied for real.
//
//   node scripts/remove-samples.mjs
//
// It refuses to run on a dirty git tree, so `git checkout . && git clean -fd` always undoes it. It does not touch
// the dev database; the tables of the removed entities stay in it, unused.

import { spawnSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { applyPlan, planDeletion } from './check-removable.mjs';

const ROOT = resolve(dirname(fileURLToPath(import.meta.url)), '..');

/** Throws, naming the files, unless `git status` shows nothing to lose. */
export function assertCleanTree(root) {
  const status = spawnSync('git', ['status', '--porcelain'], { cwd: root, encoding: 'utf8' });
  if (status.status !== 0) throw new Error(`git status failed in ${root}: ${status.stderr.trim()}`);
  const dirty = status.stdout.split('\n').filter(Boolean);
  if (dirty.length > 0) {
    throw new Error(`Refusing to delete from a dirty working tree. Commit or stash first, so the removal can be undone with git:\n  ${dirty.join('\n  ')}`);
  }
}

/** Plans and applies the deletion at `root`, reporting each step through `log`. Returns the plans it applied. */
export function removeSamples(root, log = console.log) {
  const samples = JSON.parse(readFileSync(join(root, 'samples.json'), 'utf8'));
  if (samples.samples.length === 0) {
    log('No samples are listed in samples.json; nothing to remove.');
    return [];
  }
  const plans = planDeletion(root, samples);
  const missing = plans.flatMap((p) => p.missing.map((m) => `${p.name}: ${m}`));
  if (missing.length) throw new Error(`samples.json lists paths that do not exist:\n  ${missing.join('\n  ')}`);

  applyPlan(root, plans);
  for (const plan of plans) {
    log(`Removed sample "${plan.name}":`);
    for (const path of plan.remove) log(`  deleted  ${path}`);
    for (const route of plan.routes) log(`  route    ${route}`);
    for (const label of plan.navLabels) log(`  nav      ${label}`);
    for (const plural of plan.plurals) log(`  BFF      Bff:ApiRoutes for /api/${plural}`);
  }
  log('Regenerated the entity registry and emptied samples.json.');
  return plans;
}

function main() {
  try {
    assertCleanTree(ROOT);
    removeSamples(ROOT);
    console.log('\nNext: npm run build && npm test. To undo: git checkout . && git clean -fd');
  } catch (e) {
    console.error(`remove-samples: ${e.message}`);
    process.exitCode = 1;
  }
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) main();
