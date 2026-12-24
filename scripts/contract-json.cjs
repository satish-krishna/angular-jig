'use strict';

/**
 * Turns an entity contract ({ entity, plural, schema, write }, zod schemas) into the JSON the BFF's
 * source generator reads. Shared by scripts/contracts.mjs (which reads the contract from the app's
 * *.schema.ts files) and the slice schematic (which builds the same contract from a spec), so the two
 * cannot disagree about the format. The caller passes its own `z`: toJSONSchema reads the metadata
 * registry of the zod instance that created the schema, so a schema must be converted by that instance.
 */

/** The schemas nested directly inside a node, with the path step each one adds. */
function children(def) {
  switch (def.type) {
    case 'object':
      return Object.entries(def.shape).map(([key, node]) => ({ node, step: key }));
    case 'array':
      return [{ node: def.element, step: '[]' }];
    case 'optional':
    case 'nullable':
    case 'default':
    case 'prefault':
    case 'nonoptional':
    case 'readonly':
    case 'catch':
      return [{ node: def.innerType, step: '' }];
    case 'union':
      return def.options.map((node) => ({ node, step: '' }));
    case 'record':
      return [{ node: def.valueType, step: '[]' }];
    case 'tuple':
      return def.items.map((node) => ({ node, step: '[]' }));
    default:
      return [];
  }
}

/**
 * Collects every construct under `node` that has no JSON Schema form.
 * `path` is the dotted field path under the entity, empty for the schema itself.
 * @param {any} node a zod schema
 * @param {string} path
 * @param {{ path: string, construct: string }[]} found
 */
function walk(node, path, found) {
  const def = node._zod.def;
  if (def.type === 'pipe') {
    found.push({ path, construct: def.out?._zod.def.type === 'transform' ? 'transform' : 'pipe' });
    return;
  }
  if (def.type === 'transform' || def.type === 'custom' || def.type === 'lazy') {
    found.push({ path, construct: def.type });
    return;
  }
  // refine and superRefine both add a check of kind `custom` to the schema they are called on.
  if ((def.checks ?? []).some((c) => c._zod.def.check === 'custom')) found.push({ path, construct: 'refine/superRefine' });
  for (const { node: child, step } of children(def)) {
    const next = step === '' ? path : step === '[]' ? `${path}[]` : path ? `${path}.${step}` : step;
    walk(child, next, found);
  }
}

/**
 * The messages for every inexpressible construct in a contract, one per construct and field.
 * @param {{ entity: string, schema: any, write: any }} contract
 * @returns {string[]}
 */
function unsupportedConstructs(contract) {
  const messages = new Set();
  for (const root of [contract.schema, contract.write]) {
    const found = [];
    walk(root, '', found);
    for (const { path, construct } of found) {
      messages.add(`${contract.entity}${path ? `.${path}` : ''}: ${construct} cannot be expressed in JSON Schema`);
    }
  }
  return [...messages];
}

/**
 * @param {any} z the zod namespace that created the contract's schemas
 * @param {{ entity: string, plural: string, schema: any, write: any }} contract
 * @returns {{ entity: string, plural: string, schema: object, write: object }}
 * @throws {Error} with one line per inexpressible construct
 */
function contractJson(z, contract) {
  const problems = unsupportedConstructs(contract);
  if (problems.length) throw new Error(problems.join('\n'));
  // `write` is what a client sends, so it is exported as input: a defaulted field is optional there.
  // `schema` is the full record, which the server sends back, so it stays in output mode.
  const closed = (json) => ({ ...json, additionalProperties: false });
  return {
    entity: contract.entity,
    plural: contract.plural,
    schema: closed(z.toJSONSchema(contract.schema, { target: 'draft-2020-12' })),
    write: closed(z.toJSONSchema(contract.write, { target: 'draft-2020-12', io: 'input' })),
  };
}

module.exports = { contractJson, unsupportedConstructs };
