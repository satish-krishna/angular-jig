// Exports every entity contract in src/app/**/*.schema.ts as JSON Schema into
// bff/src/AppApi/Contracts/<entity-kebab>.schema.json, which AppApi's source generator compiles into C# records.
//
//   node scripts/contracts.mjs           write the contracts (and remove ones whose schema is gone)
//   node scripts/contracts.mjs --check   write nothing; exit 1 listing every differing, missing or orphaned contract
//   --root <dir>                         workspace root, defaults to this repository
//
// An entity is found by its marker export, an object with `entity`, `plural`, `schema` and `write`
// (what the slice schematic emits as `<entity>Contract`), never by file name.
import { createRequire } from 'node:module';
import { existsSync, mkdirSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join, relative, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { z } from 'zod';

const require = createRequire(import.meta.url);
const { contractJson } = require('./contract-json.cjs');
const { kebab } = require('../schematics/slice/lib/naming.cjs');
const { formatSource } = require('../schematics/slice/lib/format.cjs');

const CONTRACTS_DIR = 'bff/src/AppApi/Contracts';
const normalize = (text) => text.replace(/\r\n/g, '\n');
const posix = (path) => path.replace(/\\/g, '/');

const isContract = (value) =>
  value !== null &&
  typeof value === 'object' &&
  typeof value.entity === 'string' &&
  typeof value.plural === 'string' &&
  value.schema?._zod !== undefined &&
  value.write?._zod !== undefined;

/** Every src/app/**\/*.schema.ts under root, in a fixed order. */
function schemaFiles(root) {
  const base = join(root, 'src', 'app');
  if (!existsSync(base)) return [];
  return readdirSync(base, { recursive: true })
    .map(String)
    .filter((p) => p.endsWith('.schema.ts'))
    .map((p) => join(base, p))
    .sort();
}

/**
 * The contract file each entity should have, as relative path -> text.
 * @returns {Promise<{ expected: Map<string, string>, problems: string[] }>}
 */
async function expectedContracts(root) {
  const expected = new Map();
  const problems = [];
  for (const file of schemaFiles(root)) {
    let mod;
    try {
      mod = await import(pathToFileURL(file).href);
    } catch (error) {
      problems.push(`${posix(relative(root, file))}: cannot be imported: ${error.message}`);
      continue;
    }
    for (const value of Object.values(mod).filter(isContract)) {
      const path = `${CONTRACTS_DIR}/${kebab(value.entity)}.schema.json`;
      if (expected.has(path)) {
        problems.push(`${posix(relative(root, file))}: a second contract for ${value.entity}`);
        continue;
      }
      try {
        const json = JSON.stringify(contractJson(z, value), null, 2);
        expected.set(path, await formatSource(path, `${json}\n`));
      } catch (error) {
        problems.push(...String(error.message).split('\n'));
      }
    }
  }
  return { expected, problems };
}

/** Contract files on disk, as relative paths. */
function committedContracts(root) {
  const dir = join(root, CONTRACTS_DIR);
  if (!existsSync(dir)) return [];
  return readdirSync(dir)
    .filter((n) => n.endsWith('.schema.json'))
    .sort()
    .map((n) => `${CONTRACTS_DIR}/${n}`);
}

/** @returns {Promise<number>} the exit code */
export async function main(argv) {
  const check = argv.includes('--check');
  const rootAt = argv.indexOf('--root');
  const root = rootAt >= 0 ? resolve(argv[rootAt + 1]) : resolve(dirname(fileURLToPath(import.meta.url)), '..');

  const { expected, problems } = await expectedContracts(root);
  if (problems.length) {
    for (const p of problems) console.error(p);
    return 1;
  }
  const committed = committedContracts(root);
  const orphans = committed.filter((p) => !expected.has(p));

  if (!check) {
    for (const [path, text] of expected) {
      const target = join(root, path);
      if (existsSync(target) && normalize(readFileSync(target, 'utf8')) === text) continue;
      mkdirSync(dirname(target), { recursive: true });
      writeFileSync(target, text);
      console.log(`wrote ${path}`);
    }
    for (const path of orphans) {
      rmSync(join(root, path));
      console.log(`removed ${path} (no schema exports it any more)`);
    }
    return 0;
  }

  const failures = [];
  for (const [path, text] of expected) {
    const target = join(root, path);
    if (!existsSync(target)) failures.push(`missing: ${path} (run npm run contracts)`);
    else if (normalize(readFileSync(target, 'utf8')) !== text) failures.push(`differs: ${path} (run npm run contracts)`);
  }
  for (const path of orphans) failures.push(`orphaned: ${path} (no schema exports a contract for it)`);
  if (failures.length) {
    console.error('Contracts are out of date:');
    for (const f of failures) console.error(`  ${f}`);
    return 1;
  }
  console.log(`contracts: ${expected.size} up to date`);
  return 0;
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  process.exitCode = await main(process.argv.slice(2));
}
