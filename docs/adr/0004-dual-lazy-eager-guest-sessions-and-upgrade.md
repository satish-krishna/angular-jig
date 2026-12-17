# ADR-0004: Unified Guest and Authenticated Sessions Supporting Lazy and Eager Creation

Status: Proposed
Date: 2026-12-17

## Context

`angular-jig` must support unauthenticated guest visitors alongside OAuth PKCE authenticated users under the same BFF, with two competing product ergonomics:

- **Lazy guest sessions**: Visitors browse public views anonymously with zero backend state until they explicitly choose "Continue as Guest" or perform a state-creating guest action (such as saving preferences or notes).
- **Eager guest sessions**: Visitors automatically receive a guest session as soon as the SPA boots so every interaction has a stable `guestId` from the first screen.

Supporting both carelessly creates two well-known pitfalls:

1. Minting a guest session inside `GET /` or `GET /bff/session` violates safe HTTP `GET` semantics and allows bots, link unfurlers, and health probes to exhaust the backend session store.
2. Reusing the guest `sessionId` when the visitor later signs in creates a session fixation vulnerability, and failing to handle downstream API auth cleanly for guests tempts teams into either opening APIs completely anonymously or triggering unwanted interactive logins.

## Decision

Model `Anonymous`, `Guest`, and `Authenticated` under one `ISessionStore` and one read-only/explicit-mint protocol that supports **both** `Lazy` and `Eager` guest modes via configuration (`BffOptions.Guest`):

1. **`GET` never allocates a session**: Static assets, SPA routes, and `GET /bff/session` are strictly read-only. When no valid cookie exists, `GET /bff/session` returns `{ "kind": "anonymous", "guestPolicy": { "enabled": true, "mode": "lazy|eager", "autoCreateOnApiWrite": true }, "loginUrl": "/bff/login" }` with zero store writes.
2. **One explicit minting endpoint (`POST /bff/guest`)**:
   - Protected by `X-CSRF: 1`, `Sec-Fetch-Site: same-origin`, `Sec-Fetch-Dest: empty`, and per-IP rate limiting ([ADR-0003](0003-ui-only-bff-access-and-exceptions.md)).
   - Returns `201 Created` + sets `SameSite=Strict` `__Host-bff_session` when `Anonymous`.
   - Is idempotent (`200 OK`) when already `Guest`.
   - Returns **`409 Conflict`** when already `Authenticated` so a bug or race condition can never silently downgrade a signed-in user to a guest.
3. **How `Eager` and `Lazy` modes operate on the same protocol**:
   - **`Eager` mode**: During `provideAppInitializer`, `AuthSessionService` reads `GET /bff/session`; seeing `kind === "anonymous"` and `guestPolicy.mode === "eager"` (and not immediately after an explicit user logout), it calls `POST /bff/guest`. Only real browsers executing JavaScript allocate guest sessions.
   - **`Lazy` mode**: The SPA renders in `anonymous` state. A guest session is minted only when the user clicks "Continue as Guest" (`POST /bff/guest`) or when `AutoCreateOnApiWrite` is enabled and the user sends a mutating request (`POST`/`PUT`/`PATCH`) to a YARP route tagged `GuestAutoCreate` (in which case `BffHost` mints the guest session before forwarding and attaches `Set-Cookie: __Host-bff_session=...` to the response).
4. **Post-logout behavior in `Eager` mode**: After explicit logout (`POST /bff/logout`), Angular navigates to a signed-out state and sets an in-memory `#justLoggedOut` guard instead of immediately minting a new guest session, giving the user a clear choice to sign back in or continue as guest.
5. **Guest → Authenticated upgrade with mandatory session rotation**:
   - `GET /bff/login` captures `PreviousGuestSessionId` and `PreviousGuestId` inside the server-side `AuthTransaction`.
   - On `POST /bff/callback/complete`, `BffHost` always generates a **brand-new** 256-bit `sessionId`, persists the encrypted `Authenticated` session, invokes `IGuestUpgradeHandler.OnUpgradeAsync(guestSession, authenticatedSession, ct)` to migrate guest data (such as settings/drafts) to the user's `sub`, and deletes the old guest session immediately.
   - If `IGuestUpgradeHandler` fails, `BffHost` logs the failure and exposes `guestUpgradeStatus: "failed"` on `/bff/session` rather than locking the user out of login.
6. **Pluggable downstream guest authentication (`IGuestDownstreamAuthStrategy`)**:
   - Guests never trigger interactive login or receive a user token.
   - Default (`SignedGuestJwt`): `BffHost` mints a short-lived (5-minute) asymmetric JWT signed with `BffHost`'s internal signing key (`sub: guest_<ulid>`, `actor_type: guest`, `aud: downstream-api`) so downstream APIs validate both IdP user tokens and BFF guest tokens cryptographically via standard JWT bearer middleware with distinct authorization policies.
   - Optional (`ClientCredentialsWithGuestHeader`): `BffHost` caches one shared app-level OAuth `client_credentials` token (narrow `guest` scope — never one token per guest) and sends `Authorization: Bearer <app_token>` + `X-Bff-Guest-Id: <guestId>`.
   - Optional (`TrustedHeadersOnly`): `X-Bff-Session-Kind: guest` + `X-Bff-Guest-Id: <guestId>` strictly for isolated/mTLS internal networks.

## Consequences

### Positive

- Switching between `Lazy` and `Eager` guest creation is a single BFF configuration change (`GuestSessionMode`) with zero frontend code changes.
- Crawlers, health probes, and static asset fetches never create sessions even in `Eager` mode.
- Session fixation on Guest → User upgrade is structurally impossible because the session ID is always rotated and the old guest record is deleted.
- Downstream APIs can distinguish `guest` vs `authenticated` actors cryptographically without trusting spoofable plain headers.

### Negative

- `Eager` mode adds one extra same-origin `POST /bff/guest` round trip on the very first visit for a brand-new browser (zero extra round trips once the cookie exists).
- `SignedGuestJwt` requires downstream APIs (such as `SampleDownstreamApi`) to configure a second JWT validation scheme or issuer/signing key for BFF-issued guest tokens alongside the IdP's JWKS.

## Rejected alternatives

- **Creating guest sessions on `GET /` or `GET /bff/session`**: Violates safe-GET semantics and creates an unauthenticated session-store exhaustion vector for crawlers and probes.
- **Mutating an existing guest session in place on login (keeping the same `sessionId`)**: Classic session fixation flaw; an attacker who planted or observed a guest session would inherit the authenticated session.
- **Issuing one OAuth `client_credentials` token per guest user**: Hammers the IdP token endpoint and provides no per-guest identity (`client_credentials` tokens identify the BFF application, not individual guests).
- **Allowing `POST /bff/guest` to overwrite an authenticated session**: Risks accidental session loss or forced downgrade from a stray UI call.
