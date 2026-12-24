import { describe, it, expect } from 'vitest';
import { createRequire } from 'node:module';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { SLICE_DIR } from './run.mjs';

const require = createRequire(import.meta.url);
const { upsertApiRoutes, routesFor } = require('../lib/app-settings.cjs');

const REAL = readFileSync(join(SLICE_DIR, '..', '..', 'bff', 'src', 'BffHost', 'appsettings.json'), 'utf8');
const routesOf = (text) => JSON.parse(text).Bff.ApiRoutes;

describe('upsertApiRoutes', () => {
  it('adds the five routes of an entity, in a fixed order, with the policies the brief names', () => {
    const { text, changed } = upsertApiRoutes(REAL, 'books');
    expect(changed).toBe(true);
    const added = routesOf(text).filter((r) => r.RouteId.startsWith('api-books-'));
    expect(added).toEqual([
      { RouteId: 'api-books-list', Path: '/api/books', Methods: ['GET'], Policy: 'GuestOrAuthenticated' },
      { RouteId: 'api-books-get', Path: '/api/books/{id}', Methods: ['GET'], Policy: 'GuestOrAuthenticated' },
      { RouteId: 'api-books-create', Path: '/api/books', Methods: ['POST'], Policy: 'AuthenticatedOnly' },
      { RouteId: 'api-books-update', Path: '/api/books/{id}', Methods: ['PUT'], Policy: 'AuthenticatedOnly' },
      { RouteId: 'api-books-delete', Path: '/api/books/{id}', Methods: ['DELETE'], Policy: 'AuthenticatedOnly' },
    ]);
  });

  it('is a no-op on a second run: the same bytes come back', () => {
    const once = upsertApiRoutes(REAL, 'books').text;
    const twice = upsertApiRoutes(once, 'books');
    expect(twice.changed).toBe(false);
    expect(twice.text).toBe(once);
  });

  it('leaves every other route and every other key untouched, byte for byte outside the array', () => {
    const { text } = upsertApiRoutes(REAL, 'books');
    const before = JSON.parse(REAL);
    const after = JSON.parse(text);
    expect(routesOf(text).slice(0, routesOf(REAL).length)).toEqual(routesOf(REAL));
    delete before.Bff.ApiRoutes;
    delete after.Bff.ApiRoutes;
    expect(after).toEqual(before);
    const outside = (s) => s.replace(/"ApiRoutes": \[[\s\S]*?\n {4}\]/, '');
    expect(outside(text)).toBe(outside(REAL));
  });

  it('keeps entries in the order they were added, so a later entity goes after an earlier one', () => {
    const text = upsertApiRoutes(upsertApiRoutes(REAL, 'books').text, 'members').text;
    const ids = routesOf(text).map((r) => r.RouteId);
    expect(ids.indexOf('api-books-delete')).toBeLessThan(ids.indexOf('api-members-list'));
    expect(ids.filter((id) => id.startsWith('api-')).length).toBe(routesOf(REAL).length + 10);
  });

  it('replaces an entry whose content differs, in place, by RouteId', () => {
    const stale = REAL.replace('"ApiRoutes": [', '"ApiRoutes": [\n      { "RouteId": "api-books-list", "Path": "/api/old", "Methods": ["GET"], "Policy": "AllowAnonymous" },');
    const { text, changed } = upsertApiRoutes(stale, 'books');
    expect(changed).toBe(true);
    const list = routesOf(text).filter((r) => r.RouteId === 'api-books-list');
    expect(list).toEqual([routesFor('books')[0]]);
    expect(routesOf(text)[0].RouteId).toBe('api-books-list');
  });

  it('keeps CRLF line endings when the file uses them, and LF when it does not', () => {
    const crlf = REAL.replace(/\r?\n/g, '\r\n');
    const out = upsertApiRoutes(crlf, 'books').text;
    expect(out).toMatch(/\r\n/);
    expect(out.replace(/\r\n/g, '')).not.toMatch(/[\r\n]/);
    expect(upsertApiRoutes(REAL.replace(/\r\n/g, '\n'), 'books').text).not.toMatch(/\r/);
  });

  it('fills an empty array, and refuses a file with no Bff:ApiRoutes array rather than guessing', () => {
    const empty = '{\n  "Bff": {\n    "ApiRoutes": []\n  }\n}\n';
    expect(routesOf(upsertApiRoutes(empty, 'books').text).length).toBe(5);
    expect(() => upsertApiRoutes('{ "Bff": {} }', 'books')).toThrow(/Bff:ApiRoutes/);
    expect(() => upsertApiRoutes('not json', 'books')).toThrow();
  });

  it('refuses a commented file with a message saying comments are not supported, not a bare parse error', () => {
    const commented = REAL.replace('{', '{\n  // a developer note\n');
    expect(() => upsertApiRoutes(commented, 'books')).toThrow(/not strict JSON.*comments and trailing commas are not supported/s);
    expect(() => upsertApiRoutes('{ "Bff": { "ApiRoutes": [], } }', 'books')).toThrow(/not strict JSON/);
  });

  it('is not fooled by a string that looks like the key elsewhere', () => {
    const tricky = '{\n  "Other": { "ApiRoutes": ["x"] },\n  "Bff": {\n    "ApiRoutes": []\n  }\n}\n';
    const out = upsertApiRoutes(tricky, 'books').text;
    expect(JSON.parse(out).Other.ApiRoutes).toEqual(['x']);
    expect(routesOf(out).length).toBe(5);
  });
});

describe('removeApiRoutes', () => {
  const { removeApiRoutes } = require('../lib/app-settings.cjs');

  it('removes exactly the routes whose RouteId starts with api-<plural>-, and nothing else', () => {
    const withBooks = upsertApiRoutes(REAL, 'books').text;
    const { text, changed } = removeApiRoutes(withBooks, 'books');
    expect(changed).toBe(true);
    expect(routesOf(text)).toEqual(routesOf(REAL));
    expect(text).toBe(REAL);
  });

  it('is a no-op when the entity has no routes', () => {
    const { text, changed } = removeApiRoutes(REAL, 'books');
    expect(changed).toBe(false);
    expect(text).toBe(REAL);
  });

  it('removes routes at the start and in the middle of the array and keeps the JSON valid', () => {
    const src = '{\n  "Bff": {\n    "ApiRoutes": [\n      { "RouteId": "api-books-list", "Path": "/api/books" },\n      { "RouteId": "api-keep", "Path": "/api/keep" },\n      { "RouteId": "api-books-get", "Path": "/api/books/{id}" },\n      { "RouteId": "api-tail", "Path": "/api/tail" }\n    ]\n  }\n}\n';
    const { text } = removeApiRoutes(src, 'books');
    expect(routesOf(text).map((r) => r.RouteId)).toEqual(['api-keep', 'api-tail']);
  });

  it('leaves an empty array when every route goes', () => {
    const only = upsertApiRoutes('{ "Bff": { "ApiRoutes": [] } }', 'books').text;
    const { text } = removeApiRoutes(only, 'books');
    expect(routesOf(text)).toEqual([]);
  });
});
