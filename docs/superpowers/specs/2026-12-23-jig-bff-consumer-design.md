# angular-jig as a real BFF consumer

Status: draft, awaiting approval. Branch: `fix/bff-rfc-hardening` (one big-bang merge with the RFC 10017 hardening).

## Intent

angular-jig is the template every new application starts from. Within the first hour after `git clone`, one command must run the whole stack for real, and every flow, data included, must go through the BFF in the app itself. Today only auth does. Heroes, missions and threats are in-memory signals seeded from example files, `SampleDownstreamApi` serves only the e2e, and the slice generator emits the same in-memory shape for every new entity. The template therefore teaches a data layer nobody ships.

The owner's backend is .NET. The goal is that a new entity, described once, arrives as a working vertical slice: a .NET endpoint with storage, a BFF route, an HTTP-backed Angular service, the form and the manage screen, with the server's types and rules generated from the same zod schema the browser uses, so the two cannot drift.

The second goal is that the samples are truly removable. Deleting heroes, missions and threats must leave sign-in, guests, the e2e, `dev-stack.mjs`, the tests and the build working.

## Decisions made with the owner

- **Real API behind the BFF from day one, .NET backend.**
- **Shared team data.** One data set for the whole organization. Guests read it; signed-in users read and write it. Guests carry the BFF's app token (ADR-0004), so the API cannot and does not distinguish one guest from another. Per-user data is a later spec flag, not part of this work.
- **The generator emits typed code on both sides (approach A).** One spec produces the Angular slice, the .NET entity, storage configuration, endpoints, seed data, tests and the BFF `ApiRoutes` entries. The output is ordinary code the developer owns.
- **Zod is the source of the server types.** The C# types and the server-side validation are generated from the zod schema, not written alongside it.
- **The enforcement guard is lifted for this change** so the generator under `schematics/` can be edited. The owner removed the `protect-enforcement.mjs` hook from `.claude/settings.json`; it goes back when this work merges.

## Goals

1. Every hero, mission and threat screen reads and writes through `BFF -> AppApi`, in `dev-stack.mjs` and in the production build.
2. `ng generate slice --spec specs/<entity>.json` emits a full vertical slice that builds, passes its own tests and works in the running app with no hand edits beyond the documented wiring step.
3. The C# entity and write-model types, and the server's validation rules, are derived from the zod schema at build time. A change to a field in the spec reaches the server on the next build or fails a gate; it can never be silently out of step.
4. A `check:removable` gate deletes every sample in a scratch copy of the repo and runs the build, unit tests, BFF tests and the DevIdp e2e there. It must pass.
5. The no-faked-sign-in rule holds: `allowLoopbackStandalone` goes, and `npm start` alone no longer pretends a user is signed in.

## Non-goals

- Per-user or per-tenant data, row-level ownership, and audit fields beyond what the spec declares.
- Real-time updates (SignalR), paging and server-side search. Lists are small; the manage screen keeps filtering in the browser.
- Migrations tooling for production databases. The template ships SQLite with `EnsureCreated`; moving to a real migration workflow is the adopting app's decision.
- Optimistic concurrency. Last write wins.
- The handle-swap design (`2026-12-23-bff-handle-swap-design.md`), which stays a separate piece of work.

## Anti-goals

These would make the work a failure even if every test passed:

- A generic `/api/entities/{type}` document store, or any route shape that weakens the explicit route allowlist.
- Hand-written C# DTOs that restate the zod schema, or validators restated in C#.
- A sample (hero, mission, threat) that infrastructure depends on: the e2e, `dev-stack.mjs`, `BffHost`, the BFF library or its tests.
- A screen that works only after a hand edit the generator did not tell you about.
- A first run that needs Docker, a database server, or a manual `dotnet ef` step.

## Constraints

- BFF invariants in `bff/CLAUDE.md` hold, especially: only listed routes are forwarded (exact paths with `{id}` parameters, no catch-alls), guests carry the app token, every endpoint declares its guard.
- Angular house rules (`CLAUDE.md`, `harness/rules/`): ViewModels own state, no `.subscribe()` in components or ViewModels, Signal Forms over a zod schema, `check:wiring` finds no orphaned members.
- The generator is deterministic and golden-tested (`schematics/slice/golden/`). Every new emitted file gets goldens for the existing fixtures (`book`, `loan`, `member`).
- Zod 4.5 is installed and exports JSON Schema natively (`z.toJSONSchema`). Anything zod cannot represent in JSON Schema (`.refine`, `.transform`, custom error maps) cannot cross to the server.
- Test-first throughout, per `bff/CLAUDE.md`: a failing test, watched red, before each change.

## Approaches considered

| | Approach | Trade-off | Outcome |
|---|---|---|---|
| A | Typed code per entity on both sides, generated from one spec | Largest generator change; C# templates and goldens to maintain. Output is code you would ship. | **Chosen.** |
| B | One generic entity API storing JSON documents | Tiny generator change, but a backend nobody ships, and one route serving every entity fights the route allowlist. | Rejected. |
| C | Generate Angular and BFF routes; hand-write the .NET side from a stub | Cheap, but leaves a half-built backend per entity, and the stub drifts from the spec on its first edit. | Rejected. |

For the zod-to-C# step, three ways were considered:

| | Mechanism | Trade-off | Outcome |
|---|---|---|---|
| 1 | Committed JSON Schema per entity, C# source generator reads it at compile time, API validates bodies against the same JSON Schema | No C# file to edit, so C# cannot drift from the JSON; one `check:contracts` gate keeps the JSON in step with zod. | **Chosen.** |
| 2 | The slice schematic emits C# directly from the spec | Simpler build, but the C# is then generated from the spec, not from zod, and becomes an editable file that drifts on first edit. Not what the owner asked for. | Rejected. |
| 3 | OpenAPI from the .NET side, TypeScript generated from it | Reverses the source of truth: the server becomes the source, contradicting "zod is the source". | Rejected. |

## The design

### Overview

```mermaid
flowchart LR
    Spec["specs/hero.json"] -->|"ng generate slice"| Zod["src/app/hero/hero.schema.ts<br/>(zod: entity + write schema)"]
    Spec -->|"ng generate slice"| Ng["HTTP service, form,<br/>manage screen, ViewModel"]
    Spec -->|"ng generate slice"| Net["AppApi/Heroes: endpoints,<br/>EF configuration, seed, tests"]
    Spec -->|"ng generate slice"| Routes["BffHost ApiRoutes entries"]
    Zod -->|"npm run contracts (z.toJSONSchema)"| Json["bff/src/AppApi/Contracts/hero.schema.json<br/>(committed)"]
    Json -->|"C# source generator, at build"| Types["Hero, HeroWrite records"]
    Json -->|"at runtime"| Validate["request-body validation"]
```

```mermaid
sequenceDiagram
    participant UI as Angular HeroService
    participant BFF as BffHost
    participant API as AppApi
    participant DB as SQLite
    UI->>BFF: GET /api/heroes (cookie, X-CSRF)
    BFF->>API: GET /api/heroes (Bearer user or app token)
    API->>DB: select
    API-->>UI: 200 Hero[]
    UI->>BFF: PUT /api/heroes/7 (signed-in only)
    BFF->>API: PUT /api/heroes/7 (Bearer user token)
    API->>API: validate body against hero write schema
    API->>DB: update
    API-->>UI: 200 Hero
```

### 1. The backend: `AppApi` replaces `SampleDownstreamApi`

- Rename `bff/src/SampleDownstreamApi` to `bff/src/AppApi`. It is the application's own API and is not a sample. Update the solution, `dev-stack.mjs`, `e2e-auth.mjs`, the CI workflow, the test project's `extern alias` reference and the docs.
- Keep authentication as built in the hardening work: one JwtBearer scheme, the `azp` check, `Caller.IsApp` for `sub == azp`.
- Policies become generic and are named for what they mean to every app: `ReadData` (user or app token), `WriteData` (user token only; the app token is refused even if the IdP gave it roles, as the hardening tests already prove), plus the existing role example for an admin-only endpoint.
- Permanent, non-sample endpoints, which the e2e and tooling use and which survive sample removal:
  - `GET /api/public/ping`, anonymous.
  - `GET /api/me`, `ReadData`: returns `{ actorType: "user" | "application", subject, roles }`. For the app token it returns `actorType: "application"` and no subject. This replaces `/api/ops/profile`.
  - `GET /api/admin/secrets` is removed. The admin-only check moves to a test-only endpoint inside the test project, so the role-based policy keeps its test without shipping a fake secret.
- `/api/ops/assets` and `/api/ops/profile` are removed; their e2e assertions move to `/api/me` and to a sample entity's list endpoint (see section 6).
- Storage: EF Core with SQLite, one `AppDbContext`. The database file lives at `bff/src/AppApi/data/app.db`, gitignored. On startup, in every environment, the API calls `EnsureCreated`; in Development only, it then seeds each empty table from the entity's seed file. The connection string is configuration (`ConnectionStrings:App`), and the e2e points it at a throwaway file in its temp directory, so e2e writes never reach the developer's `app.db`. (Builder's-review call: the e2e runs the API in Production, so table creation cannot be Development-only.) Tests use SQLite in-memory (`DataSource=:memory:` with a held-open connection) per factory, so they share code paths with the real store.
- Each entity contributes through one extension point so `Program.cs` never names an entity: generated code registers itself with `builder.Services.AddEntity<HeroEntityModule>()`-style calls collected in one generated file, `AppApi/Entities/EntityRegistry.g.cs`, regenerated by the slice schematic. Removing an entity removes its folder and its line. (Exact shape left to the builder; the requirement is that `Program.cs`, the DbContext and the test infrastructure contain no entity name.)

### 2. Endpoints per entity

For an entity with plural `heroes`, the generator emits `AppApi/Entities/Heroes/`:

- `GET /api/heroes` (`ReadData`): all records.
- `GET /api/heroes/{id}` (`ReadData`): one, or 404.
- `POST /api/heroes` (`WriteData`): body is the write model; server assigns `id` and defaults for server-owned fields from the spec; returns 201 with the record.
- `PUT /api/heroes/{id}` (`WriteData`): body is the write model (full replacement of the writable fields); returns 200 with the record, or 404.
- `DELETE /api/heroes/{id}` (`WriteData`): 204, or 404. Reference pruning that the in-memory services do today (a deleted hero is removed from `mission.heroIds`) moves to the server: the generated delete for a target entity clears references to it in entities whose spec refs it, in one `SaveChanges`.
- A write whose reference field names a record that does not exist is rejected with 422 problem details naming the field. JSON Schema cannot check this, so the generated endpoint checks it. (My call.)
- Reference pruning is registered by the entity that holds the reference, not the target: the generated missions module registers "when a hero is deleted, remove it from `heroIds`" through the registry, and the generated heroes delete runs whatever handlers are registered. So removing one entity never leaves another entity naming it. (My call, replacing the target-owns-pruning wording above.)
- Validation failures return RFC 9457 problem details, 400, with one entry per failing JSON pointer. Messages are the server's own; the custom messages in zod stay in the browser, where the form shows them before a request is made.
- IDs stay strings in the contract to match the existing Angular model. Storage uses an integer key mapped to a string (builder's call).
- Many-ref fields (`heroIds: string[]`) are stored as a JSON column (SQLite supports it through EF Core's primitive collections), not a join table. This keeps one table per entity and matches the contract.

### 3. Zod as the source of the server types

- The generator now emits two schemas per entity in `<entity>.schema.ts`:
  - `heroSchema`: the full record, every spec field plus `id`. `Hero` becomes `z.infer<typeof heroSchema>`, and the hand-written `<entity>.model.ts` interface is no longer emitted. Enum types are exported as `z.infer` of their field.
  - `heroWriteSchema = heroSchema.pick({ ...fields with inForm !== false })`: what a client may send. This is also the form schema, so `HeroFormModel` stays as its `z.infer` and the form code is unchanged in shape.
- A new script, `npm run contracts`, imports every `src/app/**/*.schema.ts` that exports an entity contract and writes `bff/src/AppApi/Contracts/<entity>.schema.json` with `z.toJSONSchema` for both schemas (`{ entity, write }` in one file). Entities are discovered by a marker export (`export const heroContract = { name: 'Hero', plural: 'heroes', schema: heroSchema, write: heroWriteSchema }`) rather than by file name, so a non-entity schema is never exported by accident.
- `npm run check:contracts` regenerates into a temp directory and fails if any committed contract differs, or if a contract exists for an entity whose schema is gone, or the reverse. It runs in `npm run lint` and in CI.
- The export fails loudly, naming the field, on any zod construct that does not survive `z.toJSONSchema` without loss (`refine`, `superRefine`, `transform`, `pipe`, custom types). Losing a rule silently is the drift this design exists to prevent.
- A Roslyn incremental source generator in a new project, `bff/src/AppApi.Contracts.Generator`, reads `Contracts/*.schema.json` as `AdditionalFiles` and emits, per entity, `public sealed record Hero(...)` and `public sealed record HeroWrite(...)` with `System.Text.Json` attributes and enums as string enums. Nobody edits these files; they exist only in `obj/`.
- At runtime, `AppApi` validates every POST and PUT body against the `write` JSON Schema before binding, with a JSON Schema validator package (JsonSchema.Net is the expected choice; builder may pick another that supports the 2020-12 draft zod emits). The types give compile-time shape; the schema gives the rules (`min`, `max`, `minLength`, `enum`, required).

### 4. The Angular side

- The generated `<Entity>Service` keeps its public shape so ViewModels and screens change as little as possible: a readonly list signal named after `plural`, `byId(id)`, `create`, `update`, `remove`. Internally the list comes from `httpResource` (or `toSignal` over `HttpClient`) against `/api/<plural>`, and writes call the API and then reload or patch the list from the response. `create`, `update` and `remove` return promises so the ViewModel can await them and show an error.
- Loading and error states are exposed on the service (`loading`, `error` signals) and the generated manage screen renders them with the existing empty-state pattern. No `.subscribe()` anywhere in components or ViewModels.
- Guests see the list and detail screens; create, edit and delete controls are shown only when the session is authenticated, read from `AuthSessionService`. The BFF and the API enforce this anyway; hiding the controls is for the user, not for security.
- Example data files (`<entity>-example-data.ts`) are no longer emitted for the browser. The spec's `examples` become the server seed (`AppApi/Entities/Heroes/hero.seed.json`), and the Angular unit tests use an `HttpTestingController` fixture built from the same examples.
- Permanent code stops depending on the sample: `settings.view-model.ts` loses its `HeroStatus` import, `PreferencesService` drops `rosterSort` and `rosterStatus` (sample screens keep their own preferences), and the "Hero Ops" branding in `app.html` and `sign-in.view-model.ts` becomes one `APP_NAME` constant in a permanent file. (My call; needed under any answer to the open questions.)
- `allowLoopbackStandalone`, `standaloneDisplayName` and `standaloneSubtext` are removed from `app.config.ts`, and the option is removed from `@angular-jig/bff-auth` if nothing else uses it. `npm start` alone then shows a signed-out app whose data calls fail; the README says to run `node bff/scripts/dev-stack.mjs`.

### 5. The generator

- `specs/` is created at the repo root with `hero.json`, `mission.json` and `threat.json`. **Owner decision (option c):** these specs list only the `entity` kind (plus everything this design adds to it: contracts, .NET module, seed, routes, HTTP service). The generator produces the data layer for all three samples; the rich hand-written screens (roster, hero detail with its missions, recruit, cards, dashboard, missions, threats) stay hand-written and are rewired onto the generated HTTP services. The generator is not extended with detail or card layouts. Generated `form` and `manage` kinds keep working for new entities, and the `book`/`loan`/`member` goldens cover them.
- A `samples.json` at the repo root lists, per sample, the hand-written folders and files that belong to it (Angular folders, routes, nav entries). `check:removable` deletes the union of what the specs generate and what `samples.json` lists. The slice-routing hook must allow hand-written files in those folders for an entity whose spec lists only `entity`; if it currently refuses them, the hook is adjusted to route by the kinds the spec lists, not by the entity name.
- New emitted files per entity: the .NET endpoint module, EF configuration, seed JSON, an xUnit test class, and the regenerated `EntityRegistry.g.cs`. The BFF routes are emitted into `bff/src/BffHost/appsettings.json` as five entries per entity (`api-<plural>-list`, `-get`, `-create`, `-update`, `-delete`) with policies `GuestOrAuthenticated` for GET and `AuthenticatedOnly` for the rest. The schematic edits that JSON file structurally (parse, upsert by `RouteId`, write), the same way `routes.cjs` edits `app.routes.ts` today.
- Goldens are added for every new emitted file for `book`, `loan` and `member`. `verify-arrives-green.mjs` is extended to build and test the generated .NET code.
- Generated .NET tests cross the real seam: they run `AppApi` in-process with real tokens from `DevIdpTestFactory`, and check list, get, create, update, delete, the 400 for a body the schema rejects, the 403 for a write with the app token, and reference pruning where the spec has refs.
- The `slice-generator` skill and `harness/rules` docs are updated to describe the new output and the wiring step.

### 6. Removability and the e2e

- The e2e and `dev-stack.mjs` depend only on permanent things: DevIdp, `AppApi`'s `/api/public/ping` and `/api/me`, the BFF's session endpoints and the `guest-notes` session key. The guest-notes key is renamed to a neutral `guest-drafts` and its BFF config stays in `appsettings.json` as an example of the session-data feature, which is infrastructure, not a sample.
- The e2e additionally exercises one data entity when one exists: it reads `specs/*.json`, picks the first entity, and checks a guest can list it and gets 401 on create, then a signed-in user can create, update and delete a record. When no spec exists, that block is skipped with a printed notice, which is what happens after sample removal.
- `npm run check:removable` copies the working tree (excluding `node_modules`, `bin`, `obj`, `dist`; reusing `node_modules` by junction or symlink) to a scratch directory, deletes the sample entities (their spec files, their Angular folders, their `AppApi/Entities/*` folders, their contracts, their `ApiRoutes` entries, their routes and nav entries), regenerates the registry, and runs `npm run build`, `npm test`, `npm run lint`, `dotnet test bff/BffHost.sln` and the DevIdp e2e there. The deletion list is computed from the specs, not hard-coded, so it keeps working as entities change.
- The dashboard, which reads heroes, missions and threats, is a sample screen and is deleted with them. The app shell's nav reads entity routes from the generated routes, so it has no hard-coded sample entries. The landing route after sample removal is a minimal placeholder home page, which is permanent.

### 7. The UI gates run against the real stack

**Owner decision (option a).** With the faked sign-in gone, `check:boot`, `check:interaction` and `check:responsive` no longer serve `dist` statically. They start the real stack (DevIdp, `AppApi` with a throwaway database, `BffHost` serving the production build), sign in through DevIdp in Playwright, and run their checks as a signed-in user, plus a guest pass for routes guests can open. They find their routes from the router config (and their interaction targets from the rendered page) instead of hard-coding `roster`, `detail/11` or `app-hero-detail`, so they keep working after sample removal. A shared helper starts and stops the stack, reusing the startup and teardown code `e2e-auth.mjs` already has, so the two cannot drift. `check:removable` runs all three. Accepted cost: these gates need .NET and take about a minute longer.

### 8. Documentation

- ADR: a new `docs/adr/0005-app-api-and-generated-contracts.md` recording the app API, shared team data, zod-to-C# contracts and the rejected alternatives above.
- `bff/README.md`, `bff/CLAUDE.md`, root `README.md` and `CLAUDE.md`: `AppApi` replaces `SampleDownstreamApi`; the removal story now says what `check:removable` proves; the samples are listed with one command to delete them.
- The slice-generator skill and the house-rules digest are regenerated if their source rule docs change.

## Left to the builder

- The exact shape of the entity registration extension point, within the requirement that no shared file names an entity.
- The JSON Schema validator package, subject to 2020-12 support.
- Integer versus string storage keys.
- Whether the Angular service uses `httpResource` or `toSignal` over `HttpClient`.
- Task order and commit boundaries, provided each commit builds and every gate in `bff/CLAUDE.md` and `CLAUDE.md` passes at the end.

## Done means

All of the gates in `CLAUDE.md` (`npm run lint`, `npm test`, `npm run build`, `check:boot`, `check:interaction`, `check:responsive`, `check:contrast`, `check:wiring`), all of the gates in `bff/CLAUDE.md` (BFF tests, `check-bff-security.mjs`, Release build, `check-csp-nonces.mjs`, e2e against DevIdp and Keycloak), the schematic's own tests and goldens, `check:contracts`, and `check:removable`. Then the `protect-enforcement.mjs` hook goes back into `.claude/settings.json`.
