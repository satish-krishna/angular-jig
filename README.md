# angular-jig

The template every new application starts from: Angular 22 on a hardened .NET 10 BFF, with sign-in, guest sessions, a real API behind the BFF and a set of house rules that are enforced mechanically instead of documented politely. Clone it, rename it, delete the samples, and you have an application that runs end to end on the first day.

What you get in the first hour after `git clone`:

- **One command runs the whole stack for real**: the SPA, the BFF, a local OpenID Connect identity provider (DevIdp) and the application's own API (`AppApi`). No Docker, no faked sign-in.
- **Every auth flow runs in the app itself**: sign-in, guest, guest-to-authenticated upgrade, sign-out, and data read and written through the BFF.
- **A new entity is one spec file.** `ng generate slice` writes the zod schemas, the HTTP-backed Angular service, the form, the manage screen, the .NET endpoints with storage and tests, and the BFF routes. The server's types and validation are derived from the zod schema, so they cannot drift ([ADR-0006](docs/adr/0006-app-api-and-generated-contracts.md)).
- **The samples come out cleanly.** What ships as sample code can be deleted without breaking sign-in, the gates or the build, and a gate proves it.

## Run it

```bash
npm install
dotnet dev-certs https --trust     # once per machine
node bff/scripts/dev-stack.mjs     # from the repository root
```

Open `https://localhost:5001`, not port 4200: the BFF serves the SPA and owns the session. Ctrl+C stops everything. `npm start` alone serves the SPA with no BFF, so it shows a signed-out app whose data calls fail.

DevIdp has two users, both with the password `dev-password`:

| Username | Name | Role |
| --- | --- | --- |
| `commander` | Dev Commander | `commander` |
| `operator` | Field Operator | `operator` |

You can also continue as a guest. Guests read the shared team data; only signed-in users write it. The BFF, DevIdp, `AppApi` and their checks are described in [bff/README.md](bff/README.md).

The dev database is a gitignored file, `bff/src/AppApi/App_Data/app.db`. After you add an entity, `AppApi` refuses to start until you delete that file, because a database that already has tables is never altered. Development reseeds it on the next start. The message names the file and the missing tables.

## The BFF

The Backend-for-Frontend serves the SPA, runs every OAuth flow on the server and proxies the API, all on one HTTPS origin. The browser holds one opaque session cookie. Access, refresh and ID tokens never reach it, so a script injected into the page has no token to steal. It can still act as the user while the tab is open, which is why the BFF also sends a content security policy with a fresh nonce for every page.

```mermaid
flowchart LR
  Browser["Angular SPA<br/>opaque cookie, no tokens"] -->|"/bff/* and /api/*"| BFF["BFF<br/>.NET 10 + YARP"]
  BFF -->|"code + PKCE, refresh,<br/>client credentials"| IdP["Identity provider<br/>DevIdp locally"]
  BFF <--> Store["Session store<br/>tokens encrypted at rest"]
  BFF -->|"listed routes only,<br/>access token attached"| API["AppApi"]
```

- **Sessions live on the server.** Logout and back-channel logout take effect on the next request. Tokens are refreshed on the server, one refresh at a time per session, and an identity provider outage does not sign anyone out ([ADR-0001](docs/adr/0001-bff-single-origin-token-isolation.md)).
- **Every cookie is `__Host-Http-`, `HttpOnly`, `Secure` and `SameSite=Strict`**, including during the sign-in redirect ([ADR-0002](docs/adr/0002-strict-cookies-and-callback-trampoline.md)).
- **Only listed API routes are forwarded.** `Bff:ApiRoutes` names exact paths and methods; anything else under `/api/` gets a 404. Calls must also carry the browser's same-origin headers and `X-CSRF` ([ADR-0003](docs/adr/0003-ui-only-bff-access-and-exceptions.md)).
- **Guests have real sessions.** Their API calls carry the BFF's own token, so the API never learns which guest is calling. A guest's session data moves into the new session at sign-in ([ADR-0004](docs/adr/0004-dual-lazy-eager-guest-sessions-and-upgrade.md)).

The session store is in memory, so the BFF runs as a single instance today. Running more than one needs shared stores and a shared Data Protection key ring, which are not built yet. [bff/README.md](bff/README.md) covers that, the deployment settings and the checks.

## Add an entity

```bash
# 1. write specs/<entity>.json (see schematics/slice/fixtures/ for complete specs)
npm run validate:spec -- specs/<entity>.json
ng generate slice --spec specs/<entity>.json
```

That one command writes the whole vertical slice: the zod schemas and the committed JSON Schema contract, the Angular service, form and manage screen, the C# module with its seed data and xUnit tests, and the five `Bff:ApiRoutes` entries. Then add a navigation link. Run `npm run contracts` only when you edit a `*.schema.ts` by hand; the generator writes the contract itself, and `npm run check:contracts` fails if a committed contract and its schema disagree. The details are in the `slice-generator` skill (`.claude/skills/slice-generator/SKILL.md`).

## Delete the samples

The repository ships sample entities: the specs in `specs/` that `samples.json` names, with hand-written screens built on their generated services. `samples.json` lists everything that belongs to them besides what their specs generate. To remove them, commit or stash your work and run `npm run remove-samples`. It refuses on a dirty git tree, so `git checkout . && git clean -fd` undoes it. It deletes what `samples.json` lists and what those specs generate, drops their routes, navigation entries and `Bff:ApiRoutes`, regenerates the entity registry, empties `samples.json`, and prints what it removed. Then run `npm run build` and `npm test`.

`npm run check:removable` does exactly that in a scratch copy of the tree, proves that no remaining file names a sample (this README and `CLAUDE.md` included), and then runs the build, the unit tests, the lint, the BFF tests, the UI gates and the DevIdp e2e against what is left. If it passes, the samples are removable. If it fails, something permanent has started to depend on one. Your own entities are not samples and are never listed in `samples.json`.

## The gates

Run these before you call anything done. Each one sees what the others cannot.

```bash
npm run lint              # every house rule, the app-css gate, stylelint and check:contracts
npm test                  # unit tests
npm run build             # production build
npm run check:boot        # every route renders without a runtime error (real stack, signed in and as a guest)
npm run check:interaction # every overlay opens, closes and logs nothing (needs npm run build first)
npm run check:responsive  # no horizontal overflow at 375, 768 and 1280
npm run check:contrast    # WCAG AA over the design tokens
npm run check:wiring      # no ViewModel or component member that no template uses
npm run check:contracts   # committed JSON Schema contracts match their zod schemas
npm run check:removable   # delete every sample in a scratch copy and run the board there
npm run test:harness      # the rules' own tests
npm run test:schematics   # the slice generator's tests, with its goldens
```

The BFF has its own gates: `dotnet test bff/BffHost.sln`, `node bff/scripts/check-bff-security.mjs`, `node bff/scripts/check-csp-nonces.mjs`, and the browser e2e `node bff/scripts/e2e-auth.mjs`, which also runs against Keycloak with `E2E_IDP=keycloak`. See [bff/README.md](bff/README.md).

The UI gates, `check:removable` and the e2e start the real stack, so they need .NET 10 and take a few minutes each. Never run two of them at once: they share ports 5001, 5002 and 5100.

## The house rules

Thirty rules in four planes. Each has a doc under `harness/rules/` explaining what it forbids, why, the accepted form and its known blind spots, and `harness/rules/HOUSE-RULES.md` is the digest that `CLAUDE.md` loads.

**Sealed vocabulary** (`seal`): use the design system, do not re-implement it. A native `<button>` where a primitive exists is rejected, and so is an appearance class on a primitive. Overlays must carry their required title and their structural portal; a `hlm-dialog-content` written without `*hlmDialogPortal` compiles, renders and then silently fails to open.

**Component shape** (`shape`): MVVM, and no leaking around it. Every routed screen has a component-scoped ViewModel holding all state as signals. A feature component may not declare a `signal`, may not inject a data service and may not `.subscribe` to anything; observables are converted at the edge with `toSignal`. Presentational components under `src/app/ui/` take inputs and outputs and inject nothing. Forms are Signal Forms over a zod schema, so a validator restated in TypeScript is a violation rather than a duplication.

**Layout grammar** (`layout`): grid for regions, flex for runs. Semantic color tokens only, `gap-*` on the container instead of `space-*` on the children, and no row of flex columns arranged to behave like a grid.

**Framework freeloading** (`freeloader`): native `@if` / `@for` / `@switch`, and `class` / `style` bindings rather than `ngClass` / `ngStyle`.

```mermaid
flowchart LR
  A["An edit is written"] --> B{"PostToolUse hooks<br/>lint rules"}
  B -->|violation| C["Edit rejected, with the rule,<br/>the reason, and a doc pointer"]
  C --> A
  B -->|clean| D["Counters<br/>a second engine, no shared code"]
  D --> E["Browser checks<br/>boot, interaction, responsive"]
  E --> F["Contrast, wiring, contracts"]
```

**Edit-time hooks** reject a write and hand back the rule name, the reason and a pointer to the rule's doc. There is no escape hatch: `noInlineConfig` disables `eslint-disable` wholesale, and a separate guard makes the enforcement configuration itself read-only. **Independent counters** (`npm run count`) re-measure the same specs with a different parser and no shared code, so agreement between the two engines means something. **Browser checks** cover what no static rule can: a defect that compiles cleanly and fails only when a page boots or a user clicks. `check:wiring` exists because a ViewModel method wired to nothing is invisible to every other instrument: the counters read zero, the tests pass, the page renders, and the button does nothing.

## Layout

```
src/app/            the application
  <feature>/          screen, its ViewModel, its template
  ui/                 presentational components: inputs and outputs only
  <entity>/           zod schemas, HTTP service, generated by the slice schematic
libs/ui/            vendored spartan primitives, owned and editable
libs/bff-auth/      the SPA side of the BFF: session signals, sign-in, the HTTP interceptor
bff/                the BFF (.NET 10 + YARP), DevIdp and AppApi; see bff/README.md
specs/              one JSON spec per entity
schematics/slice/   the generator, with golden outputs
scripts/            contracts, check:removable
harness/
  gate/               browser and token checks, and the rule implementations
  counter/            the independent measuring engine
  rules/              one doc per rule, including its blind spots
docs/adr/           the decisions behind the BFF and the data layer
```

## Stack

Angular 22, TypeScript, signals and Signal Forms, zod, spartan/ui (Brain and Helm), Tailwind 4, lucide icons, Vitest, Playwright, ESLint with custom rules, stylelint. Behind it: .NET 10, ASP.NET Core, YARP, OpenIddict for the local identity provider, EF Core with SQLite.

## License

[MIT](LICENSE).
