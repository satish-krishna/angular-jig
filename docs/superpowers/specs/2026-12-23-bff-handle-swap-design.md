# BFF handle swap: sensitive response values stay server-side

Status: draft for approval. Date: 2026-12-23. Scope: `bff/src/StrictBff.AspNetCore`.

## Intent

Some values returned by the downstream API must never reach the browser (for example account numbers on records the user browses). The SPA still needs to refer to those records: to open a detail screen, to put one in a URL, to send it back in a later request.

The BFF solves both by tokenizing: on the way out it replaces each sensitive value with an opaque, session-bound handle and keeps the real value in a server-side store tied to the session. On the way in it swaps each handle back for its real value before forwarding to the downstream API. The browser only ever holds handles, and the real value travels only between the BFF and the API.

## Goals

- Per-route configuration of which JSON fields in a response are sensitive.
- Many sensitive values per session (lists of records, not one value).
- Handles work wherever the SPA puts them in a request: path segment, query value, or JSON string value. The value goes back to the downstream API in exactly the position the handle occupied.
- Real values are stored server-side only, bound to the session, and die with it.
- A pluggable store interface with an in-memory default.

## Non-goals

- A Redis or other distributed store. That is a separate follow-up behind the same interface.
- Rewriting non-JSON responses (HTML, files, streams).
- Scanning non-JSON request bodies (form posts, multipart). Handles in such bodies are forwarded unchanged.
- Letting the browser create handles, or exposing any endpoint that resolves a handle to its value.

## Anti-goals (failure even if it technically works)

- A real value reaching the browser in any form, including encrypted. This is why sealed (self-contained, encrypted) handles were rejected.
- A handle from one session resolving in another session.
- An unknown, expired or foreign handle being forwarded downstream as if it were data.
- A response that should have been stripped reaching the browser unstripped because a limit was hit.

## Approaches considered

| Approach | How it works | Why not chosen |
|---|---|---|
| A. Named slots | Strip a field into a named session key, inject it into a configured header or field on later requests. | Holds one value per key, so lists overwrite each other. Needs a configured injection target per route because the browser carries nothing to replace. |
| B1. Sealed handles | Encrypt the value into the handle itself; no server-side table. | Ciphertext of the value goes to the browser, violating "values stay on the server". Randomized encryption gives the same value a different handle per response, breaking equality and stable URLs. |
| **B2. Stored handle table (chosen)** | Random opaque handle in the response, real value in a per-session server-side table, swapped back in place on requests. | Chosen by the user: many values per session, and source and target positions match by construction, so injection needs no configuration. |

## Design

```mermaid
sequenceDiagram
    participant SPA
    participant BFF
    participant Store as Handle store (per session)
    participant API as Downstream API

    SPA->>BFF: GET /api/accounts
    BFF->>API: GET /api/accounts (Accept-Encoding removed)
    API-->>BFF: [{"accountNumber":"DE89..."}, ...]
    BFF->>Store: get-or-create handle for "DE89..."
    Store-->>BFF: h_7Qz...
    BFF-->>SPA: [{"accountNumber":"h_7Qz..."}, ...]

    SPA->>BFF: POST /api/payments {"fromAccount":"h_7Qz..."}
    BFF->>Store: resolve h_7Qz...
    Store-->>BFF: "DE89..."
    BFF->>API: POST /api/payments {"fromAccount":"DE89..."}
```

### Configuration

Strip rules are configured per API route, on the existing `Bff:ApiRoutes` entries, as a list of JSON paths. The supported path syntax is a deliberate subset: `$`, property access (`.name`), and array wildcard (`[*]`), for example `$.accountNumber`, `$.items[*].accountNumber`, `$[*].owner.iban`. Anything else is a startup error. A route with no strip paths never buffers or rewrites its response.

Global limits live in a new `Bff:Handles` options section: enabled flag, maximum handles per session, maximum stored value length, maximum buffered response body size, and maximum buffered request body size.

### Response path (strip)

- Applies only on routes with strip paths. On those routes every response with a body must be uncompressed JSON (`application/json` or `+json`, no `Content-Encoding`). Anything else, including a mislabeled or missing content type, an encoded body the downstream sent despite the removed `Accept-Encoding`, or an unparseable body, is refused with `502 handle_response_not_strippable`. Bodyless responses (204, 304, HEAD) pass. (Builder-check call: fail closed, per the anti-goals.)
- Applies to every status code, not only 2xx, because error bodies can echo sensitive values.
- On those routes the BFF removes `Accept-Encoding` from the upstream request so the response arrives uncompressed (the same technique the dev-proxy HTML path already uses).
- The body is read with a size bound, parsed, and each matched value is replaced by its handle. Only scalar values (string, number) are tokenized. A match on an object, array, boolean or null is left as is (null and booleans carry no secret; objects and arrays should be addressed by a more specific path).
- `Content-Length` is recalculated, and `ETag` and `Content-MD5` are removed because the body changed.
- Fail closed: if the body exceeds the limit, is not valid JSON despite a JSON content type, or the session's handle capacity is reached, the BFF returns `502` with a JSON error code (`handle_response_too_large`, `handle_response_invalid_json`, `handle_capacity_reached`) and never forwards the original body.
- A route with strip paths requires a session, so strip paths are only allowed on `AuthenticatedOnly` and `GuestOrAuthenticated` routes. Strip paths on an `AllowAnonymous` or `GuestAutoCreate` route are a startup error (`GuestAutoCreate` creates a session only on mutating requests, so a first GET would have nowhere to store handles). As a backstop, a stripping response with no session is refused with `502 handle_session_required` rather than forwarded unstripped. (Builder-check call.)

### Handles

- Format: a fixed prefix plus 128 bits of randomness, base64url encoded, for example `h_` plus 22 characters. The format is validated by an exact whole-string regex, so ordinary data that merely starts with `h_` is never treated as a handle.
- Random, not derived from the value. The value cannot be recovered or confirmed from the handle.
- Stable within a session: the same real value always maps to the same handle for that session, so the SPA can compare records, use handles in URLs, and refresh a list without breaking links. This requires a value-to-handle index alongside the handle-to-value table.
- The original JSON type is stored with the value. A number tokenized as a handle string is restored as a JSON number on the way back in.

### Request path (inject)

- Applies to every downstream API route, not only routes with strip paths, because a handle issued by one route is typically used on another.
- No fast path: every request is scanned whether or not the session holds handles, including anonymous requests. After logout, expiry, refresh failure or guest upgrade the SPA still holds old handles, and skipping the scan would forward them downstream as data. JSON request bodies are therefore always buffered, within the request size limit. (Decided by the user: always scan.)
- Scanned positions: each path segment, each query value, and each JSON string value in the body when the request content type is JSON. Matches are whole strings only; a handle embedded inside a longer string is not swapped.
- Each recognized handle is replaced in place by its stored value. Path segments and query values are re-encoded correctly after substitution.
- Fail closed: a string matching the handle format that does not resolve in the current session (unknown, expired, or belonging to another session) returns `400` with error `unknown_handle`. The request is not forwarded.
- An oversized JSON request body returns `413 handle_request_too_large`.

### Store

- New interface `ISessionHandleStore`, separate from the existing `ISessionStore` item namespaces (which cap at 32 keys and 2 KB values and serve a different purpose). Operations: get-or-create handle for a value, resolve a handle, delete all handles for a session.
- Keyed by the session key hash, the same identifier `ISessionStore` uses.
- Default implementation: in-memory, registered like the other in-memory stores, with an override hook on the builder (`.AddSessionHandleStore<T>()`), matching the existing `.AddSessionStore<T>()` pattern.
- Per-session capacity limit from `Bff:Handles`. Reaching it fails the response closed (see above); it never evicts existing handles, because evicting would break handles the SPA already holds.
- Lifetime: handles die with the session. Every path that deletes a session (logout, back-channel logout, refresh failure, unreadable session, rotation on login) must also delete its handles. The in-memory store also expires entries no later than the session's absolute expiry as a backstop.
- Guest-to-authenticated upgrade does not carry handles over. The session rotates and the user's entitlements may change; the SPA refetches.

### Security invariants (new)

1. No configured sensitive field reaches the browser in a JSON response on a stripping route, for any status code.
2. A handle issued to session S resolves only in session S.
3. An unresolvable handle-shaped value in a scanned position is never forwarded downstream.
4. No endpoint resolves a handle to its value for the browser.
5. After a session is deleted, none of its handles resolve.

These join the existing `SecurityInvariant` test category.

## Constraints

- .NET 10, YARP, the existing `StrictBff.AspNetCore` library conventions (options classes, builder overrides, `ConfigureAwait.Fody`).
- Must not weaken any existing invariant in `docs/bff-oauth-guest-design.md` (header and cookie hygiene, UI-only guard).
- US English, Mermaid for diagrams.

## Interaction with planned BFF hardening

A separate hardening task (route allowlist with explicit methods, confidential client, cookie prefix, and more) restructures `Bff:ApiRoutes`. Strip paths attach to those entries. Decided by the user: the hardening task lands first, and this feature builds on the hardened route model. There are no built-in default routes after hardening, so every stripping route is an explicit `ApiRoutes` entry.

## Left to the builder

- Exact JSON path parser implementation, within the subset above.
- Whether request and response rewriting are implemented as YARP request and response transforms or as middleware around the proxy, provided header hygiene ordering is preserved.
- Exact option names and default limits.
- Test structure, provided each security invariant above has a test and the sample downstream API gains an endpoint that returns and accepts a sensitive field.
