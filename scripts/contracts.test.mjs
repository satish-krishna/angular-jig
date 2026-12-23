// Tests for scripts/contracts.mjs on a throwaway workspace: a temp directory with a src/app tree, a
// bff/src/AppApi/Contracts folder, and a junction to the repo's node_modules so the schema files resolve zod.
import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const REPO = join(here, '..');
const SCRIPT = join(here, 'contracts.mjs');

const BOOK = `import { z } from 'zod';
import type { FormFieldMeta } from '../forms/form-field-meta';

export const bookSchema = z.object({
  id: z.string(),
  title: z.string().min(1, 'Title is required').meta({ label: 'Title', control: 'text' } satisfies FormFieldMeta),
  status: z.enum(['open', 'closed']).default('open'),
  stock: z.number().min(0).default(0),
});
export const bookWriteSchema = bookSchema.pick({ title: true, status: true });
export type Book = z.infer<typeof bookSchema>;
export const bookContract = { entity: 'Book', plural: 'books', schema: bookSchema, write: bookWriteSchema } as const;
`;

let dir;
const put = (rel, text) => {
  mkdirSync(dirname(join(dir, rel)), { recursive: true });
  writeFileSync(join(dir, rel), text);
};
const read = (rel) => readFileSync(join(dir, rel), 'utf8');
const run = (...args) => spawnSync(process.execPath, [SCRIPT, '--root', dir, ...args], { encoding: 'utf8' });
const CONTRACT = 'bff/src/AppApi/Contracts/book.schema.json';

beforeEach(() => {
  dir = mkdtempSync(join(tmpdir(), 'contracts-'));
  symlinkSync(join(REPO, 'node_modules'), join(dir, 'node_modules'), 'junction');
  put('src/app/book/book.schema.ts', BOOK);
});
afterEach(() => rmSync(dir, { recursive: true, force: true }));

describe('contracts export', () => {
  it('writes { entity, plural, schema, write } with stable key order', () => {
    const r = run();
    assert.equal(r.status, 0, r.stderr);
    const json = JSON.parse(read(CONTRACT));
    assert.deepEqual(Object.keys(json), ['entity', 'plural', 'schema', 'write']);
    assert.equal(json.entity, 'Book');
    assert.equal(json.plural, 'books');
    assert.deepEqual(Object.keys(json.schema.properties), ['id', 'title', 'status', 'stock']);
    assert.deepEqual(Object.keys(json.write.properties), ['title', 'status']);
    assert.equal(json.schema.additionalProperties, false);
    assert.equal(json.write.additionalProperties, false);
    assert.equal(json.schema.properties.title.minLength, 1);
    assert.equal(json.schema.properties.title.label, 'Title');
  });

  it('exports the write schema in input mode, so a defaulted field is optional for the client', () => {
    run();
    const json = JSON.parse(read(CONTRACT));
    assert.deepEqual(json.write.required, ['title']);
    assert.ok(json.schema.required.includes('status'), 'the record, a response shape, always carries it');
  });

  it('is byte-stable: a second run changes nothing', () => {
    run();
    const first = read(CONTRACT);
    run();
    assert.equal(read(CONTRACT), first);
  });

  it('ignores a schema file that has no contract export', () => {
    put('src/app/wizard/wizard.schema.ts', "import { z } from 'zod';\nexport const wizardSchema = z.object({ a: z.string() });\n");
    assert.equal(run().status, 0);
    assert.equal(existsSync(join(dir, 'bff/src/AppApi/Contracts/wizard.schema.json')), false);
  });
});

describe('contracts --check', () => {
  it('passes after an export and writes nothing', () => {
    run();
    const before = read(CONTRACT);
    const r = run('--check');
    assert.equal(r.status, 0, r.stdout + r.stderr);
    assert.equal(read(CONTRACT), before);
  });

  it('fails naming a hand-edited contract', () => {
    run();
    writeFileSync(join(dir, CONTRACT), read(CONTRACT).replace('"books"', '"tomes"'));
    const r = run('--check');
    assert.equal(r.status, 1);
    assert.match(r.stdout + r.stderr, /book\.schema\.json/);
    assert.match(read(CONTRACT), /tomes/, 'check must not repair the file');
  });

  it('fails naming a contract that was never exported', () => {
    const r = run('--check');
    assert.equal(r.status, 1);
    assert.match(r.stdout + r.stderr, /missing[^\n]*book\.schema\.json/);
    assert.equal(existsSync(join(dir, CONTRACT)), false);
  });

  it('fails naming a contract whose schema is gone (orphan)', () => {
    run();
    rmSync(join(dir, 'src/app/book/book.schema.ts'));
    const r = run('--check');
    assert.equal(r.status, 1);
    assert.match(r.stdout + r.stderr, /orphan[^\n]*book\.schema\.json/);
  });

  it('accepts CRLF line endings on a committed contract', () => {
    run();
    writeFileSync(join(dir, CONTRACT), read(CONTRACT).replace(/\n/g, '\r\n'));
    assert.equal(run('--check').status, 0);
  });
});

describe('constructs JSON Schema cannot express', () => {
  const cases = [
    ['refine', "z.string().refine((s) => s.length > 0)", 'refine'],
    ['superRefine', 'z.string().superRefine(() => {})', 'refine'],
    ['transform', 'z.string().transform((s) => s.trim())', 'transform'],
    ['pipe', 'z.string().pipe(z.string())', 'pipe'],
    ['custom', 'z.custom<string>(() => true)', 'custom'],
    ['lazy', 'z.lazy(() => z.string())', 'lazy'],
    ['refine inside an optional', 'z.string().refine(() => true).optional()', 'refine'],
  ];
  it.each = undefined;
  for (const [name, expr, construct] of cases) {
    it(`rejects ${name}, naming Book.title`, () => {
      put('src/app/book/book.schema.ts', BOOK.replace("title: z.string().min(1, 'Title is required').meta({ label: 'Title', control: 'text' } satisfies FormFieldMeta)", `title: ${expr}`));
      for (const args of [[], ['--check']]) {
        const r = run(...args);
        assert.equal(r.status, 1, r.stdout);
        assert.match(r.stdout + r.stderr, new RegExp(`Book\\.title: ${construct}[^\\n]* cannot be expressed in JSON Schema`));
      }
      assert.equal(existsSync(join(dir, CONTRACT)), false, 'nothing is written when a field is rejected');
    });
  }
});
