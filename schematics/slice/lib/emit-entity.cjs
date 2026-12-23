'use strict';

/**
 * Kind `entity`: zod schemas (full record and write), contract JSON, root service, example data, service spec.
 * Every function returns file content as a string. Spec text reaches the output only
 * through `lit()` (JSON.stringify) or `value()`.
 */

const {
  cap,
  camel,
  kebab,
  lit,
  value,
  file,
  blankValue,
  changeField,
  changedValue,
  candidateLines,
  camelFromKebab,
} = require('./naming.cjs');
const { contractJson } = require('../../../scripts/contract-json.cjs');

const requiredMessage = (f) => `${f.label} is required`;
const minMessage = (f) => `${f.label} must be at least ${f.min}`;
const maxMessage = (f) => `${f.label} must not exceed ${f.max}`;
const dateMessage = (f) => `${f.label} must be a date as YYYY-MM-DD`;
/** A required date is exactly YYYY-MM-DD; an optional one may also be empty. */
const dateRegex = (f) => (f.required ? '^\\d{4}-\\d{2}-\\d{2}$' : '^(\\d{4}-\\d{2}-\\d{2})?$');

/** The zod method chain (without the leading `z.`) for one field's value, as source. */
function fieldChain(f) {
  switch (f.type) {
    case 'string':
    case 'text':
      return f.required ? `string().min(1, ${lit(requiredMessage(f))})` : 'string()';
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

/** The zod schema of one field's value: the same rules fieldChain writes as source. */
function fieldSchema(z, f) {
  switch (f.type) {
    case 'string':
    case 'text':
      return f.required ? z.string().min(1, requiredMessage(f)) : z.string();
    case 'number': {
      let n = z.number();
      if (f.min !== undefined) n = n.min(f.min, minMessage(f));
      if (f.max !== undefined) n = n.max(f.max, maxMessage(f));
      return n;
    }
    case 'boolean':
      return z.boolean();
    case 'enum':
      return z.enum(f.options);
    case 'date':
      return z.string().regex(new RegExp(dateRegex(f)), dateMessage(f));
    case 'ref':
      if (f.many) return z.array(z.string());
      return f.required ? z.string().min(1, requiredMessage(f)) : z.string().nullable();
    default:
      throw new Error(`unknown field type ${f.type}`);
  }
}

/**
 * The contract JSON the BFF compiles into C# records. The same schemas the schema file declares,
 * built directly in memory; `npm run check:contracts` over the emitted files (run by the generator's
 * tests) proves the two agree.
 * @param {ReturnType<import('./naming.cjs').buildContext>} ctx
 */
function contract(ctx) {
  const { z } = require('zod');
  const shape = { id: z.string() };
  for (const f of ctx.fields) {
    const base = fieldSchema(z, f);
    shape[f.name] = f.inForm === false ? base.default(f.default) : base.meta(fieldMeta(f));
  }
  const record = z.object(shape);
  const write = record.pick(Object.fromEntries(ctx.formFields.map((f) => [f.name, true])));
  const json = contractJson(z, { entity: ctx.Entity, plural: ctx.plural, schema: record, write });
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
  const { Entity, entity, entityKebab, list } = ctx;
  const targets = refTargets(ctx);
  const manyRefs = ctx.refs.filter((f) => f.many);
  const angularImports = ['Injectable', ...(targets.length ? ['effect', 'inject'] : []), 'signal'];
  const out = [`import { ${angularImports.join(', ')} } from '@angular/core';`];
  for (const t of targets) {
    out.push(`import { ${t.entity}Service } from '../${kebab(t.entity)}/${kebab(t.entity)}.service';`);
  }
  out.push(
    `import type { ${Entity}, ${Entity}FormModel } from './${entityKebab}.schema';`,
    `import { EXAMPLE_${ctx.upperPlural} } from './${entityKebab}-example-data';`,
    '',
    "@Injectable({ providedIn: 'root' })",
    `export class ${Entity}Service {`,
  );
  if (targets.length) {
    out.push('  // Dependencies point one way only: this entity knows about the entities it references,');
    out.push('  // never the reverse. A referenced service that imported this one would be a cycle.');
    for (const t of targets) out.push(`  private readonly ${camel(t.entity)}Service = inject(${t.entity}Service);`);
    out.push('');
  }
  out.push(
    `  private readonly _${list} = signal<${Entity}[]>(EXAMPLE_${ctx.upperPlural});`,
    `  private readonly _nextId = signal(Math.max(0, ...EXAMPLE_${ctx.upperPlural}.map((item) => parseInt(item.id, 10))) + 1);`,
    '',
    `  readonly ${list} = this._${list}.asReadonly();`,
    '',
  );

  if (targets.length) {
    out.push('  constructor() {');
    out.push('    // Prune references to records that no longer exist, so removing one detaches it everywhere.');
    out.push('    // The `changed` guard matters: this effect reads the list and writes it, so setting an');
    out.push('    // equal-but-newly-allocated array would retrigger the effect forever.');
    out.push('    effect(() => {');
    for (const t of targets) {
      out.push(`      const live${cap(camelFromKebab(t.plural))} = new Set(this.${camel(t.entity)}Service.${camelFromKebab(t.plural)}().map((item) => item.id));`);
    }
    out.push('      let changed = false;');
    out.push(`      const pruned = this._${list}().map((item) => {`);
    out.push('        let next = item;');
    for (const f of ctx.refs) {
      const live = `live${cap(camelFromKebab(f.ref.plural))}`;
      if (f.many) {
        out.push(`        const ${f.name} = next.${f.name}.filter((id) => ${live}.has(id));`);
        out.push(`        if (${f.name}.length !== next.${f.name}.length) next = { ...next, ${f.name} };`);
      } else if (f.required) {
        out.push(`        if (next.${f.name} !== '' && !${live}.has(next.${f.name})) next = { ...next, ${f.name}: '' };`);
      } else {
        out.push(`        if (next.${f.name} !== null && !${live}.has(next.${f.name})) next = { ...next, ${f.name}: null };`);
      }
    }
    out.push('        if (next !== item) changed = true;');
    out.push('        return next;');
    out.push('      });');
    out.push(`      if (changed) this._${list}.set(pruned);`);
    out.push('    });');
    out.push('  }');
    out.push('');
  }

  out.push(
    `  byId(id: string): ${Entity} | undefined {`,
    `    return this._${list}().find((item) => item.id === id);`,
    '  }',
    '',
  );
  for (const f of manyRefs) {
    out.push(
      `  for${f.ref.entity}(${camel(f.ref.entity)}Id: string): ${Entity}[] {`,
      `    return this._${list}().filter((item) => item.${f.name}.includes(${camel(f.ref.entity)}Id));`,
      '  }',
      '',
    );
  }
  const defaults = ctx.modelOnlyFields.map((f) => `${f.name}: ${value(f.default)}, `).join('');
  out.push(
    `  create(candidate: ${Entity}FormModel): ${Entity} {`,
    `    const ${entity}: ${Entity} = { id: String(this._nextId()), ${defaults}...candidate };`,
    `    this._${list}.update((items) => [...items, ${entity}]);`,
    '    this._nextId.update((n) => n + 1);',
    `    return ${entity};`,
    '  }',
    '',
    `  update(id: string, patch: Partial<${Entity}FormModel>): void {`,
    `    this._${list}.update((items) => items.map((item) => (item.id === id ? { ...item, ...patch } : item)));`,
    '  }',
    '',
    '  remove(id: string): void {',
    `    this._${list}.update((items) => items.filter((item) => item.id !== id));`,
    '  }',
    '}',
  );
  return file(out);
}

/** @param {ReturnType<import('./naming.cjs').buildContext>} ctx */
function exampleData(ctx) {
  const rows = ctx.spec.examples ?? [];
  const out = [`import type { ${ctx.Entity} } from './${ctx.entityKebab}.schema';`, ''];
  out.push('/**');
  out.push(' * Example data. Not real records.');
  if (ctx.refs.length) out.push(' * Reference ids point at the example rows of the entity they name.');
  out.push(' */');
  if (rows.length === 0) {
    out.push(`export const EXAMPLE_${ctx.upperPlural}: ${ctx.Entity}[] = [];`);
    return file(out);
  }
  out.push(`export const EXAMPLE_${ctx.upperPlural}: ${ctx.Entity}[] = [`);
  rows.forEach((row, i) => {
    const props = [`id: ${lit(String(i + 1))}`, ...ctx.fields.map((f) => `${f.name}: ${value(row[f.name])}`)];
    out.push(`  { ${props.join(', ')} },`);
  });
  out.push('];');
  return file(out);
}

/** @param {ReturnType<import('./naming.cjs').buildContext>} ctx */
function serviceSpec(ctx) {
  const { Entity, list, entityKebab } = ctx;
  const target = changeField(ctx);
  const other = ctx.formFields.find((f) => f !== target);
  const out = [
    "import { TestBed } from '@angular/core/testing';",
    `import { ${Entity}Service } from './${entityKebab}.service';`,
    `import { EXAMPLE_${ctx.upperPlural} } from './${entityKebab}-example-data';`,
  ];
  const targets = refTargets(ctx);
  const rows = ctx.spec.examples ?? [];
  const pruneTests = [];
  for (const t of targets) {
    for (const f of t.fields) {
      if (rows.some((r) => (f.many ? r[f.name].length > 0 : r[f.name] !== null))) pruneTests.push({ t, f });
    }
  }
  const imported = new Set();
  for (const { t } of pruneTests) {
    if (!imported.has(t.entity)) {
      imported.add(t.entity);
      out.push(`import { ${t.entity}Service } from '../${kebab(t.entity)}/${kebab(t.entity)}.service';`);
    }
  }
  out.push('', `describe('${Entity}Service', () => {`, '  beforeEach(() => TestBed.configureTestingModule({}));', '');
  const candidate = (indent) => candidateLines(ctx, indent).join('\n');
  out.push(
    "  it('seeds from example data', () => {",
    `    expect(TestBed.inject(${Entity}Service).${list}().length).toBe(EXAMPLE_${ctx.upperPlural}.length);`,
    '  });',
    '',
    "  it('creates a record with a fresh id and returns it', () => {",
    `    const service = TestBed.inject(${Entity}Service);`,
    `    const before = service.${list}().length;`,
    '    const created = service.create({',
    candidate('      '),
    '    });',
    `    expect(service.${list}().length).toBe(before + 1);`,
    `    expect(service.byId(created.id)?.${ctx.formFields[0].name}).toEqual(created.${ctx.formFields[0].name});`,
  );
  for (const f of ctx.modelOnlyFields) {
    out.push(`    expect(created.${f.name}).toEqual(${value(f.default)});`);
  }
  out.push(
    '  });',
    '',
    "  it('updates only the fields it is given', () => {",
    `    const service = TestBed.inject(${Entity}Service);`,
    '    const created = service.create({',
    candidate('      '),
    '    });',
    `    service.update(created.id, { ${target.name}: ${value(changedValue(target))} });`,
    `    expect(service.byId(created.id)?.${target.name}).toEqual(${value(changedValue(target))});`,
  );
  if (other) out.push(`    expect(service.byId(created.id)?.${other.name}).toEqual(created.${other.name});`);
  out.push(
    '  });',
    '',
    "  it('removes a record', () => {",
    `    const service = TestBed.inject(${Entity}Service);`,
    '    const created = service.create({',
    candidate('      '),
    '    });',
    '    service.remove(created.id);',
    '    expect(service.byId(created.id)).toBeUndefined();',
    '  });',
  );
  for (const { t, f } of pruneTests) {
    const tName = camel(t.entity);
    out.push(
      '',
      `  it('detaches ${f.name} once the ${t.entity} it points at is removed', () => {`,
      `    const ${tName}Service = TestBed.inject(${t.entity}Service);`,
      `    const service = TestBed.inject(${Entity}Service);`,
    );
    if (f.many) {
      out.push(
        `    const assigned = service.${list}().find((item) => item.${f.name}.length > 0);`,
        '    expect(assigned).toBeDefined();',
        `    const targetId = assigned!.${f.name}[0];`,
        `    ${tName}Service.remove(targetId);`,
        '    TestBed.flushEffects();',
        `    expect(service.byId(assigned!.id)?.${f.name}).not.toContain(targetId);`,
        '  });',
        '',
        `  it('lists the records for one ${t.entity}', () => {`,
        `    const service = TestBed.inject(${Entity}Service);`,
        `    const assigned = service.${list}().find((item) => item.${f.name}.length > 0)!;`,
        `    expect(service.for${t.entity}(assigned.${f.name}[0]).map((item) => item.id)).toContain(assigned.id);`,
        '  });',
      );
    } else {
      out.push(
        `    const linked = service.${list}().find((item) => item.${f.name} !== null && item.${f.name} !== '');`,
        '    expect(linked).toBeDefined();',
        `    ${tName}Service.remove(linked!.${f.name}!);`,
        '    TestBed.flushEffects();',
        `    expect(service.byId(linked!.id)?.${f.name}).toBe(${f.required ? "''" : 'null'});`,
        '  });',
      );
    }
  }
  out.push('});');
  return file(out);
}

module.exports = { schema, contract, service, exampleData, serviceSpec, refTargets, blankValue };
