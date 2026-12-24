'use strict';

/**
 * Kind `entity`: zod schemas (full record and write), contract JSON, HTTP-backed root service, server seed JSON, service spec.
 * Every function returns file content as a string. Spec text reaches the output only
 * through `lit()` (JSON.stringify) or `value()`.
 */

const {
  cap,
  camel,
  lit,
  value,
  file,
  blankValue,
  changeField,
  changedValue,
  candidateLines,
} = require('./naming.cjs');
const vm = require('node:vm');
const { contractJson } = require('../../../scripts/contract-json.cjs');

const requiredMessage = (f) => `${f.label} is required`;
const minMessage = (f) => `${f.label} must be at least ${f.min}`;
const maxMessage = (f) => `${f.label} must not exceed ${f.max}`;
const dateMessage = (f) => `${f.label} must be a date as YYYY-MM-DD`;
/** A required date is exactly YYYY-MM-DD; an optional one may also be empty. */
const dateRegex = (f) => (f.required ? '^\\d{4}-\\d{2}-\\d{2}$' : '^(\\d{4}-\\d{2}-\\d{2})?$');
/**
 * Every free-text field has a length limit, so a write cannot store a string the list endpoints must then
 * serve to every reader. The contract carries it to the server's body validation. AppApi's 256 KiB body
 * limit (ValidatedBody.MaxBodyBytes) is sized to hold a full record at these limits.
 */
const MAX_LENGTH = { string: 200, text: 2000 };
const maxLengthMessage = (f) => `${f.label} must be at most ${MAX_LENGTH[f.type]} characters`;

/** The zod method chain (without the leading `z.`) for one field's value, as source. */
function fieldChain(f) {
  switch (f.type) {
    case 'string':
    case 'text': {
      const max = `.max(${MAX_LENGTH[f.type]}, ${lit(maxLengthMessage(f))})`;
      return f.required ? `string().min(1, ${lit(requiredMessage(f))})${max}` : `string()${max}`;
    }
    case 'number': {
      let chain = 'number()';
      if (f.min !== undefined) chain += `.min(${f.min}, ${lit(minMessage(f))})`;
      if (f.max !== undefined) chain += `.max(${f.max}, ${lit(maxMessage(f))})`;
      return chain;
    }
    case 'boolean':
      return 'boolean()';
    case 'enum':
      return `enum([${f.options.map(lit).join(', ')}])`;
    case 'date':
      return `string().regex(/${dateRegex(f)}/, ${lit(dateMessage(f))})`;
    case 'ref':
      if (f.many) return 'array(z.string())';
      return f.required ? `string().min(1, ${lit(requiredMessage(f))})` : 'string().nullable()';
    default:
      throw new Error(`unknown field type ${f.type}`);
  }
}

const CONTROLS = { string: 'text', text: 'textarea', number: 'number', boolean: 'checkbox', enum: 'select', date: 'text', ref: 'select' };

/** What the form reads off a field: label, control, placeholder, help and, for a select, its options. */
function fieldMeta(f) {
  const meta = { label: f.label, control: CONTROLS[f.type] };
  const placeholder = f.placeholder ?? (f.type === 'date' ? 'YYYY-MM-DD' : undefined);
  if (placeholder !== undefined) meta.placeholder = placeholder;
  if (f.help !== undefined) meta.help = f.help;
  if (f.type === 'enum') meta.options = f.options.map((o) => ({ value: o, label: o }));
  return meta;
}

/**
 * One field of the full-record schema, as source lines. A form field carries the `.meta(...)` the form
 * reads; a server-owned field (inForm false) carries its spec default instead.
 */
function schemaField(f) {
  if (f.inForm === false) return [`  ${f.name}: z`, `    .${fieldChain(f)}`, `    .default(${value(f.default)}),`];
  const meta = fieldMeta(f);
  const head = Object.entries(meta)
    .filter(([key]) => key !== 'options')
    .map(([key, v]) => `${key}: ${lit(v)}`);
  if (f.type === 'enum') {
    return [
      `  ${f.name}: z`,
      `    .${fieldChain(f)}`,
      '    .meta({',
      ...head.map((h) => `      ${h},`),
      '      options: [',
      ...meta.options.map((o) => `        { value: ${lit(o.value)}, label: ${lit(o.label)} },`),
      '      ],',
      '    } satisfies FormFieldMeta),',
    ];
  }
  return [`  ${f.name}: z`, `    .${fieldChain(f)}`, `    .meta({ ${head.join(', ')} } satisfies FormFieldMeta),`];
}

/** @param {ReturnType<import('./naming.cjs').buildContext>} ctx */
function schema(ctx) {
  const { Entity, entity } = ctx;
  const out = [
    "import { z } from 'zod';",
    "import type { FormFieldMeta } from '../forms/form-field-meta';",
    '',
    `export const ${entity}Schema = z.object({`,
    '  id: z.string(),',
    ...ctx.fields.flatMap(schemaField),
    '});',
    '',
    `export const ${entity}WriteSchema = ${entity}Schema.pick({ ${ctx.formFields.map((f) => `${f.name}: true`).join(', ')} });`,
    '',
    `export type ${Entity} = z.infer<typeof ${entity}Schema>;`,
    `export type ${Entity}FormModel = z.infer<typeof ${entity}WriteSchema>;`,
  ];
  for (const f of ctx.fields.filter((x) => x.type === 'enum')) {
    out.push(`export type ${Entity}${cap(f.name)} = ${Entity}[${lit(f.name)}];`);
  }
  out.push(
    '',
    `export const ${entity}Contract = { entity: ${lit(Entity)}, plural: ${lit(ctx.plural)}, schema: ${entity}Schema, write: ${entity}WriteSchema } as const;`,
  );
  return file(out);
}

/**
 * The contract JSON the BFF compiles into C# records, produced by evaluating the schema source this
 * generator is about to emit, so the JSON cannot describe anything the schema file does not. (Evaluated
 * the way `npm run contracts` does it, with types erased; the source is the generator's own output,
 * built from JSON string literals of a spec that already passed the spec schema.)
 * @param {ReturnType<import('./naming.cjs').buildContext>} ctx
 */
function contract(ctx) {
  const ts = require('typescript');
  const { z } = require('zod');
  const js = ts.transpileModule(schema(ctx), { compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022 } }).outputText;
  const exported = {};
  vm.runInThisContext(`(function (require, exports) {\n${js}\n})`)(require, exported);
  const json = contractJson(z, exported[`${ctx.entity}Contract`]);
  return `${JSON.stringify(json, null, 2)}\n`;
}

/** Ref fields grouped by target entity, in order of first appearance. */
function refTargets(ctx) {
  const targets = new Map();
  for (const f of ctx.refs) {
    if (!targets.has(f.ref.entity)) targets.set(f.ref.entity, { ...f.ref, fields: [] });
    targets.get(f.ref.entity).fields.push(f);
  }
  return [...targets.values()];
}

/** @param {ReturnType<import('./naming.cjs').buildContext>} ctx */
function service(ctx) {
  const { Entity, entityKebab, list } = ctx;
  const targets = refTargets(ctx);
  const manyRefs = ctx.refs.filter((f) => f.many);
  const URL = `${ctx.upperPlural}_URL`;
  const plural = ctx.spec.labels.plural;
  const out = [
    "import { HttpClient, HttpErrorResponse, httpResource } from '@angular/common/http';",
    "import { Injectable, computed, inject, linkedSignal } from '@angular/core';",
    "import { firstValueFrom } from 'rxjs';",
    "import { EntityChanges } from '../data/entity-changes';",
    `import type { ${Entity}, ${Entity}FormModel } from './${entityKebab}.schema';`,
    '',
    `const ${URL} = ${lit(`/api/${ctx.plural}`)};`,
    '',
    '/**',
    ` * The ${plural} of the shared store, read and written through the BFF. The list is empty while it loads`,
    ' * and when the request fails; `loading` and `error` say which. A rejected write carries the',
    ' * HttpErrorResponse, so the caller decides what to tell the user.',
    ' */',
    "@Injectable({ providedIn: 'root' })",
    `export class ${Entity}Service {`,
    '  private readonly http = inject(HttpClient);',
    '  private readonly changes = inject(EntityChanges);',
    ...(targets.length
      ? [
          "  // Reading a target's version inside the request reloads this list whenever a referenced entity changes,",
          '  // because the server prunes references to a deleted record. Targets never name their referrers.',
          `  private readonly resource = httpResource<${Entity}[]>(() => {`,
          ...targets.map((t) => `    this.changes.version(${lit(t.entity)})();`),
          `    return ${URL};`,
          '  });',
        ]
      : [`  private readonly resource = httpResource<${Entity}[]>(() => ${URL});`]),
    '',
    '  // Writable so a write can show its result before the next reload; a fresh server list replaces it.',
    `  private readonly _${list} = linkedSignal<readonly ${Entity}[]>(() => (this.resource.hasValue() ? this.resource.value() : []));`,
    '',
    `  readonly ${list} = this._${list}.asReadonly();`,
    '  readonly loading = this.resource.isLoading;',
    '  readonly error = computed(() => {',
    '    const failure = this.resource.error();',
    '    if (!failure) return null;',
    "    const status = failure instanceof HttpErrorResponse && failure.status > 0 ? failure.status : 'no response';",
    `    return \`Could not load ${plural} (\${status}).\`;`,
    '  });',
    '',
    `  byId(id: string): ${Entity} | undefined {`,
    `    return this._${list}().find((item) => item.id === id);`,
    '  }',
    '',
    '  reload(): void {',
    '    this.resource.reload();',
    '  }',
    '',
  ];
  for (const f of manyRefs) {
    out.push(
      `  for${f.ref.entity}(${camel(f.ref.entity)}Id: string): ${Entity}[] {`,
      `    return this._${list}().filter((item) => item.${f.name}.includes(${camel(f.ref.entity)}Id));`,
      '  }',
      '',
    );
  }
  out.push(
    `  async create(candidate: ${Entity}FormModel): Promise<${Entity}> {`,
    `    const created = await firstValueFrom(this.http.post<${Entity}>(${URL}, candidate));`,
    `    this._${list}.update((items) => [...items, created]);`,
    `    this.changes.changed(${lit(Entity)});`,
    '    return created;',
    '  }',
    '',
    `  async update(id: string, patch: ${Entity}FormModel): Promise<${Entity}> {`,
    `    const updated = await firstValueFrom(this.http.put<${Entity}>(\`\${${URL}}/\${encodeURIComponent(id)}\`, patch));`,
    `    this._${list}.update((items) => items.map((item) => (item.id === id ? updated : item)));`,
    `    this.changes.changed(${lit(Entity)});`,
    '    return updated;',
    '  }',
    '',
    '  /** Deletes, then reloads this list and tells the entities that reference it to reload theirs, because the server clears those references. */',
    '  async remove(id: string): Promise<void> {',
    `    await firstValueFrom(this.http.delete<void>(\`\${${URL}}/\${encodeURIComponent(id)}\`));`,
    `    this._${list}.update((items) => items.filter((item) => item.id !== id));`,
    `    this.changes.changed(${lit(Entity)});`,
    '    this.reload();',
    '  }',
    '}',
  );
  return file(out);
}

/** The one shared file every entity's service uses to tell the others it changed. Identical for every entity. */
function entityChanges() {
  return file([
    "import { Injectable, signal, type Signal, type WritableSignal } from '@angular/core';",
    '',
    '/**',
    ' * A per-entity change counter. A service bumps its own entity after a successful write; a service that',
    " * references another entity reads that entity's version in its list request, so it reloads when the target",
    ' * changes (the server prunes references to a deleted record). The target never names its referrers.',
    ' */',
    "@Injectable({ providedIn: 'root' })",
    'export class EntityChanges {',
    '  private readonly counters = new Map<string, WritableSignal<number>>();',
    '',
    '  version(entity: string): Signal<number> {',
    '    return this.counter(entity).asReadonly();',
    '  }',
    '',
    '  changed(entity: string): void {',
    '    this.counter(entity).update((n) => n + 1);',
    '  }',
    '',
    '  private counter(entity: string): WritableSignal<number> {',
    '    let counter = this.counters.get(entity);',
    '    if (!counter) {',
    '      counter = signal(0);',
    '      this.counters.set(entity, counter);',
    '    }',
    '    return counter;',
    '  }',
    '}',
  ]);
}

/**
 * The server seed: the spec's examples as a JSON array, ids "1".."n" by row position. The API loads it
 * into an empty table in Development.
 * @param {ReturnType<import('./naming.cjs').buildContext>} ctx
 */
function seed(ctx) {
  const rows = (ctx.spec.examples ?? []).map((row, i) => {
    const record = { id: String(i + 1) };
    for (const f of ctx.fields) record[f.name] = row[f.name];
    return record;
  });
  return `${JSON.stringify(rows, null, 2)}\n`;
}

/** The spec's examples as TypeScript record literals, one per line, ids "1".."n". */
function exampleRows(ctx) {
  return (ctx.spec.examples ?? []).map((row, i) => {
    const props = [`id: ${lit(String(i + 1))}`, ...ctx.fields.map((f) => `${f.name}: ${value(row[f.name])}`)];
    return `  { ${props.join(', ')} },`;
  });
}

/** @param {ReturnType<import('./naming.cjs').buildContext>} ctx */
function serviceSpec(ctx) {
  const { Entity, list, entityKebab } = ctx;
  const URL = `/api/${ctx.plural}`;
  const plural = ctx.spec.labels.plural;
  const target = changeField(ctx);
  const rows = ctx.spec.examples ?? [];
  const manyRefs = ctx.refs.filter((f) => f.many && rows.some((r) => r[f.name].length > 0));
  const candidate = (indent) => candidateLines(ctx, indent).join('\n');
  const defaults = ctx.modelOnlyFields.map((f) => `${f.name}: ${value(f.default)}, `).join('');
  const out = [
    "import { provideHttpClient } from '@angular/common/http';",
    "import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';",
    "import { ApplicationRef } from '@angular/core';",
    "import { TestBed } from '@angular/core/testing';",
    "import { EntityChanges } from '../data/entity-changes';",
    `import { ${Entity}Service } from './${entityKebab}.service';`,
    `import type { ${Entity}, ${Entity}FormModel } from './${entityKebab}.schema';`,
    '',
    `const URL = ${lit(URL)};`,
    '',
    '/** A valid write model, and the record the server answers it with: its id and server-owned defaults added. */',
    `const CANDIDATE: ${Entity}FormModel = {`,
    candidate('  '),
    '};',
    `const CREATED: ${Entity} = { id: '9', ${defaults}...CANDIDATE };`,
    '',
    '/** The spec\'s examples, as the server would return them. */',
    `const EXAMPLES: ${Entity}[] = ${rows.length ? '[' : '[];'}`,
  ];
  if (rows.length) out.push(...exampleRows(ctx), '];');
  out.push(
    '',
    `describe('${Entity}Service', () => {`,
    '  let http: HttpTestingController;',
    '',
    '  beforeEach(() => {',
    '    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });',
    '    http = TestBed.inject(HttpTestingController);',
    '  });',
    '',
    '  afterEach(() => http.verify());',
    '',
    `  const version = () => TestBed.inject(EntityChanges).version(${lit(Entity)})();`,
    '',
    '  /** Lets the resource take in the response it was just flushed. */',
    '  async function settle(): Promise<void> {',
    '    TestBed.tick();',
    '    await TestBed.inject(ApplicationRef).whenStable();',
    '  }',
    '',
    '  /** Creates the service and answers its first list request. */',
    `  async function load(rows: ${Entity}[]): Promise<${Entity}Service> {`,
    `    const service = TestBed.inject(${Entity}Service);`,
    '    TestBed.tick();',
    "    http.expectOne({ method: 'GET', url: URL }).flush(rows);",
    '    await settle();',
    '    return service;',
    '  }',
    '',
    `  it('loads the list from GET ${URL}', async () => {`,
    `    const service = TestBed.inject(${Entity}Service);`,
    '    TestBed.tick();',
    '    expect(service.loading()).toBe(true);',
    `    expect(service.${list}()).toEqual([]);`,
    "    http.expectOne({ method: 'GET', url: URL }).flush(EXAMPLES);",
    '    await settle();',
    '    expect(service.loading()).toBe(false);',
    '    expect(service.error()).toBeNull();',
    `    expect(service.${list}()).toEqual(EXAMPLES);`,
    '  });',
    '',
    "  it('exposes an error and an empty list when the API answers 503', async () => {",
    `    const service = TestBed.inject(${Entity}Service);`,
    '    TestBed.tick();',
    "    http.expectOne({ method: 'GET', url: URL }).flush('down', { status: 503, statusText: 'Service Unavailable' });",
    '    await settle();',
    `    expect(service.error()).toBe(${lit(`Could not load ${plural} (503).`)});`,
    `    expect(service.${list}()).toEqual([]);`,
    '    expect(service.loading()).toBe(false);',
    '  });',
    '',
    "  it('creates a record: posts the write model and adds exactly the record the server returns', async () => {",
    '    const service = await load([]);',
    '    const before = version();',
    '    const pending = service.create(CANDIDATE);',
    "    const request = http.expectOne({ method: 'POST', url: URL });",
    '    expect(request.request.body).toEqual(CANDIDATE);',
    '    request.flush(CREATED, { status: 201, statusText: \'Created\' });',
    '    await expect(pending).resolves.toEqual(CREATED);',
    '    expect(version()).toBe(before + 1);',
    `    expect(service.${list}()).toEqual([CREATED]);`,
    "    expect(service.byId('9')).toEqual(CREATED);",
    '  });',
    '',
    "  it('leaves the list alone and rejects with the HttpErrorResponse when a create is refused', async () => {",
    '    const service = await load([]);',
    '    const before = version();',
    '    const pending = service.create(CANDIDATE);',
    "    http.expectOne({ method: 'POST', url: URL }).flush('no', { status: 401, statusText: 'Unauthorized' });",
    '    await expect(pending).rejects.toMatchObject({ status: 401 });',
    `    expect(service.${list}()).toEqual([]);`,
    '  });',
    '',
    "  it('updates a record: puts the full write model and shows the record the server returns', async () => {",
    '    const service = await load([CREATED]);',
    `    const changes: ${Entity}FormModel = { ...CANDIDATE, ${target.name}: ${value(changedValue(target))} };`,
    '    const before = version();',
    "    const pending = service.update('9', changes);",
    `    const request = http.expectOne({ method: 'PUT', url: \`\${URL}/9\` });`,
    '    expect(request.request.body).toEqual(changes);',
    '    request.flush({ ...CREATED, ...changes });',
    '    await pending;',
    '    expect(version()).toBe(before + 1);',
    `    expect(service.byId('9')?.${target.name}).toEqual(${value(changedValue(target))});`,
    '  });',
    '',
    "  it('remove deletes, then reloads so server-side pruning shows', async () => {",
    '    const service = await load([CREATED]);',
    '    const before = version();',
    "    const pending = service.remove('9');",
    "    http.expectOne({ method: 'DELETE', url: `${URL}/9` }).flush(null, { status: 204, statusText: 'No Content' });",
    '    await pending;',
    '    expect(version()).toBe(before + 1);',
    '    TestBed.tick();',
    "    http.expectOne({ method: 'GET', url: URL }).flush([]);",
    '    await settle();',
    `    expect(service.${list}()).toEqual([]);`,
    '  });',
  );
  for (const t of refTargets(ctx)) {
    out.push(
      '',
      `  it('reloads the list when a ${t.entity} changes, because the server prunes references to it', async () => {`,
      '    await load([]);',
      `    TestBed.inject(EntityChanges).changed(${lit(t.entity)});`,
      '    TestBed.tick();',
      "    http.expectOne({ method: 'GET', url: URL }).flush([]);",
      '    await settle();',
      '  });',
    );
  }
  for (const f of manyRefs) {
    out.push(
      '',
      `  it('lists the records for one ${f.ref.entity}', async () => {`,
      '    const service = await load(EXAMPLES);',
      `    const assigned = EXAMPLES.find((item) => item.${f.name}.length > 0)!;`,
      `    expect(service.for${f.ref.entity}(assigned.${f.name}[0]).map((item) => item.id)).toContain(assigned.id);`,
      '  });',
    );
  }
  out.push('});');
  return file(out);
}

module.exports = { schema, contract, service, entityChanges, seed, serviceSpec, refTargets, blankValue };
