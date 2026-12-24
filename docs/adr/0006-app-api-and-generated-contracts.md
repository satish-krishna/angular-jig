# ADR-0006: AppApi, Shared Team Data and Server Contracts Generated from zod

Status: Accepted
Date: 2026-12-23

## Context

angular-jig is the template every new application is cloned from. Before this decision only authentication went through the BFF. The sample screens read in-memory signals seeded from example files, the sample downstream API existed only to serve the end-to-end test, and the slice generator emitted that same in-memory shape for every new entity. The template taught a data layer nobody ships.

The owner's backend is .NET. Two goals follow. A new entity, described once, must arrive as a working vertical slice: a .NET endpoint with storage, a BFF route, an HTTP-backed Angular service, the form and the manage screen. And the server's types and rules must come from the same zod schema the browser uses, so the two cannot drift. A third goal is a constraint on both: the samples (heroes, missions and threats) must be deletable without breaking sign-in, guests, the gates or the build.

## Decision

### 1. `AppApi` is the application's own API, and it is not a sample

`bff/src/SampleDownstreamApi` becomes `bff/src/AppApi`. It validates the BFF's tokens with one JwtBearer scheme, requires `azp` to be the BFF client, and recognizes the guest app token by `sub == azp` (ADR-0004). Two policies carry every endpoint: `ReadData` (a user token or the app token) and `WriteData` (a user token only; the app token is refused even if the identity provider gave it roles). Its permanent endpoints are `GET /api/public/ping` (anonymous) and `GET /api/me` (`ReadData`), which return nothing about a sample and are what the end-to-end test and the tooling use.

Storage is EF Core with SQLite, one `AppDbContext`. The file defaults to `bff/src/AppApi/App_Data/app.db` (gitignored; the connection string is `ConnectionStrings:App`). Every environment calls `EnsureCreated` at startup, because the e2e runs the API in Production. Only Development then seeds each empty table from the entity's seed file. The e2e and the UI gates point the API at a throwaway file, so they never touch a developer's database. There is no migration tooling: `EnsureCreated` does not alter an existing database, so adding an entity to one that already exists leaves that entity without a table. Startup compares the model's tables with `sqlite_master` and fails, naming the file and the missing tables, rather than letting the entity's endpoints answer 500. The fix is to delete the file (Development reseeds it) or adopt migrations, which is the adopting application's decision.

### 2. Shared team data

There is one data set for the whole organization. Guests read it; signed-in users read and write it. Guests carry the BFF's application token, so the API cannot tell one guest from another and does not try. Per-user data is a later spec flag, not part of this decision. A guest's own data stays in its BFF session (`/bff/session/items/{key}`), as ADR-0004 already says.

### 3. Entities are modules; no shared file names one

Each entity contributes an `IEntityModule` (EF model, endpoints, seed loader, delete handlers). `AppApi/Entities/EntityRegistry.g.cs` lists them and is rebuilt by the generator from the entity folders. `Program.cs`, `AppDbContext` and the test infrastructure name no entity. Reference pruning is registered by the entity that holds the reference, not the one it points at: the generated missions module registers "when a hero is deleted, remove it from `heroIds`" with a `DeleteHandlerRegistry`, and the heroes delete runs whatever handlers exist. Removing one entity therefore never leaves another naming it. A write whose reference names a missing record is a 422 problem-details response naming the field, because JSON Schema cannot check that.

### 4. zod is the source of the server types

```mermaid
flowchart LR
    Spec["specs/hero.json"] -->|"ng generate slice"| Zod["hero.schema.ts<br/>heroSchema, heroWriteSchema, heroContract"]
    Spec -->|"ng generate slice"| Slice["HTTP service, form, manage screen,<br/>HeroModule.cs, seed, tests, ApiRoutes"]
    Zod -->|"npm run contracts<br/>z.toJSONSchema"| Json["bff/src/AppApi/Contracts/hero.schema.json<br/>(committed)"]
    Json -->|"Roslyn source generator, at build"| Types["Hero and HeroWrite records"]
    Json -->|"at runtime"| Validate["POST and PUT body validation"]
    Json -->|"npm run check:contracts"| Gate["fails when the JSON differs from zod"]
```

The generator emits two zod schemas per entity: `heroSchema` (the full record) and `heroWriteSchema` (the fields a client may send, which is also the form schema), plus a marker export `heroContract`. `npm run contracts` finds entities by that marker, never by file name, and writes one JSON Schema file per entity. It fails loudly, naming the field, on any zod construct that does not survive `z.toJSONSchema` without loss (`refine`, `transform`, custom types), because losing a rule silently is the drift this decision exists to prevent. A Roslyn incremental source generator (`bff/src/AppApi.Contracts.Generator`) reads the committed JSON as `AdditionalFiles` and emits the `Hero` and `HeroWrite` records into `obj/`, where nobody edits them. At runtime `AppApi` validates every POST and PUT body against the `write` schema (JsonSchema.Net, draft 2020-12, which is what zod emits) before binding. The types give compile-time shape; the schema gives the rules. `npm run check:contracts` regenerates into a temporary directory and fails on any differing, missing or orphaned contract; it runs inside `npm run lint`.

### 5. The generator emits a vertical slice

`ng generate slice --spec specs/<entity>.json` writes the zod schemas, the HTTP-backed service and its tests, the form, the manage screen, the contract JSON, the C# module and its xUnit tests, the seed JSON, the regenerated registry, and five exact-path `Bff:ApiRoutes` entries (`GuestOrAuthenticated` for the read routes, `AuthenticatedOnly` for the writes). No hand-written edit is needed beyond the documented wiring step (a navigation link). The browser keeps no example-data file: the spec's `examples` become the server seed.

### 6. Samples are removable, and a gate proves it

`samples.json` lists, per sample, the hand-written folders and screens that sit on the sample entities; the sample specs and what they generate are computed, not listed. `npm run check:removable` copies the tree to a scratch directory, deletes all of it, proves no remaining file names a sample (the root `README.md` and `CLAUDE.md` included), and runs the build, unit tests, lint, the BFF tests, the UI gates and the e2e there. Anything permanent that names a sample fails it.

### 7. The UI gates run on the real stack

With the faked sign-in gone (`allowLoopbackStandalone` was removed; see the partly superseded ADR-0005), `check:boot`, `check:interaction` and `check:responsive` no longer serve a static build. A shared launcher, `bff/scripts/lib/stack.mjs`, starts DevIdp, `AppApi` on a throwaway database and `BffHost` serving the build, signs in through DevIdp in Playwright, and runs the checks as a signed-in user and then as a guest. The e2e and the CSP check use the same launcher, so the four cannot drift. Routes come from the router configuration, not from a hard-coded list, so the gates keep working after the samples are gone. The accepted cost is that they need .NET and run about a minute longer each.

## Consequences

### Positive

- A new entity is one spec file and one command away from a screen that reads and writes real data through the BFF, with server types and validation that cannot drift from the browser's schema.
- Every auth flow, data included, runs in the app itself under `node bff/scripts/dev-stack.mjs`, with no Docker and no faked sign-in.
- The samples come out cleanly, and a gate proves it on every run rather than on the day someone tries.

### Negative

- The generator now owns C# templates and goldens as well as TypeScript ones; a change to what it emits updates goldens for every fixture.
- Only zod rules that JSON Schema can carry reach the server. A rule that needs `refine` has to be written server-side by hand, and `npm run contracts` refuses the schema until it is.
- SQLite with `EnsureCreated` is a development store. Production use needs a database and a migration workflow chosen by the adopting application.
- The UI gates are slower and need .NET installed.
- Every new entity needs the developer to delete `bff/src/AppApi/App_Data/app.db` once, because the existing file has no table for it. Startup says so and names the file.
- Last write wins; there is no optimistic concurrency, paging or server-side search, and no per-user data.

## Rejected alternatives

What the server side is, per entity:

| | Approach | Why not |
| --- | --- | --- |
| A | Typed code per entity on both sides, generated from one spec | **Chosen.** The output is code a team would ship. |
| B | One generic `/api/entities/{type}` document store | A backend nobody ships, and one route serving every entity fights the exact-path route allowlist. |
| C | Generate the Angular side and BFF routes; hand-write the .NET side from a stub | Leaves a half-built backend per entity, and the stub drifts from the spec on its first edit. |

How the zod types reach C#:

| | Mechanism | Why not |
| --- | --- | --- |
| 1 | Committed JSON Schema per entity, a source generator reads it at compile time, the API validates against the same file | **Chosen.** No C# file to edit, so C# cannot drift from the JSON, and one gate keeps the JSON in step with zod. |
| 2 | The slice schematic emits C# directly from the spec | The C# would come from the spec rather than from zod, and would be an editable file that drifts on first edit. |
| 3 | OpenAPI from the .NET side, TypeScript generated from it | Reverses the source of truth: the server becomes the source, contradicting "zod is the source". |

Also rejected: a hand-written C# DTO or validator that restates a zod rule, and any sample that infrastructure (the e2e, `dev-stack.mjs`, `BffHost`, the BFF library) depends on.

## Deviation from the design

The design says the app shell's nav reads entity routes from the generated routes, with no hard-coded sample entries. It does not. `src/app/app-shell.view-model.ts` holds a hard-coded nav array, and `check:removable` removes the sample entries from it by their labels, which `samples.json` lists in `navLabels`. Reading the nav from the routes would need each route to carry a label and an icon, and the generator does not know either. The cost is one more place a new entity's link is added by hand (the README's "Then add a navigation link"), and one more list, `navLabels`, that has to name every nav entry a sample owns.
