'use strict';

/**
 * Adds an entity's five BFF routes to `Bff:ApiRoutes` in bff/src/BffHost/appsettings.json, by RouteId.
 * The file is edited as text, not re-serialized: only the array's own elements change, so every other key
 * and line ending in the file stays exactly as the developer left it. Pure string in, string out.
 * The file must be strict JSON: a comment or a trailing comma is refused with a message, never guessed past.
 */

const POLICY = { read: 'GuestOrAuthenticated', write: 'AuthenticatedOnly' };

/**
 * The five routes of an entity, in a fixed order. Exact paths with `{id}`, never a catch-all.
 * @param {string} plural kebab-case plural, e.g. "loan-requests"
 */
function routesFor(plural) {
  const base = `/api/${plural}`;
  const item = `/api/${plural}/{id}`;
  return [
    { RouteId: `api-${plural}-list`, Path: base, Methods: ['GET'], Policy: POLICY.read },
    { RouteId: `api-${plural}-get`, Path: item, Methods: ['GET'], Policy: POLICY.read },
    { RouteId: `api-${plural}-create`, Path: base, Methods: ['POST'], Policy: POLICY.write },
    { RouteId: `api-${plural}-update`, Path: item, Methods: ['PUT'], Policy: POLICY.write },
    { RouteId: `api-${plural}-delete`, Path: item, Methods: ['DELETE'], Policy: POLICY.write },
  ];
}

/** One route on one line, the way the file already writes them. */
const render = (route) =>
  `{ "RouteId": ${JSON.stringify(route.RouteId)}, "Path": ${JSON.stringify(route.Path)}, "Methods": [${route.Methods.map((m) => JSON.stringify(m)).join(', ')}], "Policy": ${JSON.stringify(route.Policy)} }`;

/** Index just past the string that opens at `start`. */
function endOfString(text, start) {
  let i = start + 1;
  while (i < text.length && text[i] !== '"') i += text[i] === '\\' ? 2 : 1;
  return i + 1;
}

/**
 * Finds the `ApiRoutes` array directly inside the top-level `Bff` object.
 * @returns {{ open: number, close: number, elements: { start: number, end: number }[], keyLine: number } | null}
 */
function findArray(text) {
  const stack = [];
  let lastKey = null;
  let i = 0;
  while (i < text.length) {
    const c = text[i];
    if (c === '"') {
      const end = endOfString(text, i);
      let k = end;
      while (/\s/.test(text[k] ?? '')) k++;
      if (text[k] === ':' && stack[stack.length - 1]?.ch === '{') lastKey = JSON.parse(text.slice(i, end));
      i = end;
      continue;
    }
    if (c === '{' || c === '[') {
      const here = stack.length === 2 && stack[1].key === 'Bff' && c === '[' && lastKey === 'ApiRoutes';
      if (here) return { ...scanArray(text, i), keyLine: text.lastIndexOf('\n', i) + 1 };
      stack.push({ ch: c, key: lastKey });
      lastKey = null;
    } else if (c === '}' || c === ']') {
      stack.pop();
    }
    i++;
  }
  return null;
}

/** The element spans of the array that opens at `open`. */
function scanArray(text, open) {
  const elements = [];
  let depth = 0;
  let start = -1;
  let lastEnd = -1;
  let i = open;
  while (i < text.length) {
    const c = text[i];
    if (c === '"') {
      if (depth === 1 && start < 0) start = i;
      i = endOfString(text, i);
      if (depth === 1) lastEnd = i;
      continue;
    }
    if (c === '[' || c === '{') {
      depth++;
      if (depth === 2 && start < 0) start = i;
    } else if (c === ']' || c === '}') {
      depth--;
      if (depth === 1) lastEnd = i + 1;
      if (depth === 0) {
        if (start >= 0) elements.push({ start, end: lastEnd });
        return { open, close: i, elements };
      }
    } else if (c === ',' && depth === 1) {
      if (start >= 0) elements.push({ start, end: lastEnd });
      start = -1;
    } else if (depth === 1 && !/\s/.test(c) && start < 0) {
      start = i;
      lastEnd = i + 1;
    } else if (depth === 1 && !/\s/.test(c)) {
      lastEnd = i + 1;
    }
    i++;
  }
  return { open, close: -1, elements };
}

const sameRoute = (a, b) =>
  a.Path === b.Path && a.Policy === b.Policy && JSON.stringify(a.Methods) === JSON.stringify(b.Methods) && Object.keys(a).length === 4;

/**
 * @param {string} text appsettings.json
 * @param {string} plural
 * @returns {{ text: string, changed: boolean }}
 */
function upsertApiRoutes(text, plural) {
  let parsed;
  try {
    parsed = JSON.parse(text);
  } catch (e) {
    throw new Error(
      `appsettings.json is not strict JSON (${e.message}). The generator edits it as JSON, so comments and trailing commas are not supported: remove them and run again.`,
    );
  }
  if (!Array.isArray(parsed?.Bff?.ApiRoutes)) {
    throw new Error('appsettings.json has no Bff:ApiRoutes array; add the routes by hand or restore the array.');
  }
  const array = findArray(text);
  if (!array || array.close < 0) throw new Error('Could not locate the Bff:ApiRoutes array in appsettings.json to edit it.');

  // The line ending where the edit goes: a file edited on two platforms can hold both.
  const lastEl = array.elements[array.elements.length - 1];
  const nl = text.indexOf('\n', lastEl ? lastEl.end : array.open);
  const eol = nl > 0 ? (text[nl - 1] === '\r' ? '\r\n' : '\n') : text.includes('\r\n') ? '\r\n' : '\n';
  const wanted = routesFor(plural);
  const existing = array.elements.map((el) => {
    let route = null;
    try {
      route = JSON.parse(text.slice(el.start, el.end));
    } catch {
      /* not an object we understand: leave it alone */
    }
    return { ...el, route };
  });

  const edits = [];
  const appended = [];
  for (const route of wanted) {
    const at = existing.find((e) => e.route?.RouteId === route.RouteId);
    if (!at) appended.push(render(route));
    else if (!sameRoute(at.route, route)) edits.push({ start: at.start, end: at.end, insert: render(route) });
  }

  if (appended.length > 0) {
    const last = existing[existing.length - 1];
    if (last) {
      const lineStart = text.lastIndexOf('\n', last.start) + 1;
      const indent = /^[ \t]*/.exec(text.slice(lineStart, last.start))?.[0] ?? '    ';
      const spaced = text.slice(lineStart, last.start).trim() === '' ? indent : '      ';
      edits.push({ start: last.end, end: last.end, insert: appended.map((r) => `,${eol}${spaced}${r}`).join('') });
    } else {
      const keyIndent = /^[ \t]*/.exec(text.slice(array.keyLine))?.[0] ?? '    ';
      const inner = `${keyIndent}  `;
      edits.push({ start: array.open + 1, end: array.close, insert: `${eol}${appended.map((r) => `${inner}${r}`).join(`,${eol}`)}${eol}${keyIndent}` });
    }
  }

  if (edits.length === 0) return { text, changed: false };
  let out = text;
  for (const e of edits.sort((a, b) => b.start - a.start)) out = out.slice(0, e.start) + e.insert + out.slice(e.end);
  return { text: out, changed: true };
}

/**
 * The inverse of upsertApiRoutes: drops every route whose RouteId starts with `api-<plural>-`, so deleting an
 * entity leaves no route to a module that no longer exists. Same text-edit discipline: only array elements
 * (and the comma that joined them) change.
 * @param {string} text appsettings.json
 * @param {string} plural
 * @returns {{ text: string, changed: boolean }}
 */
function removeApiRoutes(text, plural) {
  const array = findArray(text);
  if (!array || array.close < 0) throw new Error('Could not locate the Bff:ApiRoutes array in appsettings.json to edit it.');
  const prefix = `api-${plural}-`;
  const doomed = array.elements.map((el) => {
    try {
      return String(JSON.parse(text.slice(el.start, el.end))?.RouteId ?? '').startsWith(prefix);
    } catch {
      return false;
    }
  });
  if (!doomed.some(Boolean)) return { text, changed: false };

  const els = array.elements;
  const firstKept = doomed.findIndex((d) => !d);
  const spans = [];
  if (firstKept < 0) {
    spans.push([array.open + 1, array.close]);
  } else {
    // Before the first kept element a route leaves with the comma that follows it; after it, with the comma before it.
    for (let i = 0; i < els.length; i++) {
      if (!doomed[i]) continue;
      spans.push(i < firstKept ? [els[i].start, els[i + 1].start] : [els[i - 1].end, els[i].end]);
    }
  }
  let out = text;
  for (const [start, end] of spans.sort((a, b) => b[0] - a[0])) out = out.slice(0, start) + out.slice(end);
  return { text: out, changed: true };
}

module.exports = { upsertApiRoutes, removeApiRoutes, routesFor };
