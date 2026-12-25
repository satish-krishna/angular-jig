# ADR-0004: Unified Guest and Authenticated Sessions with Bounded Allocation; Guests Call Downstream as the BFF

Status: Accepted (v2 hardened); decision 2 revised 2026-12-23
Date: 2026-12-17

## Context

`angular-jig` supports both lazy and eager guest sessions alongside interactive OAuth PKCE authenticated sessions under one BFF. Review of v1 surfaced four concrete risks to close before production:

1. **Eager guest sessions are not "bot-safe" against headless browsers**: Requiring JS (`POST /bff/guest`) filters simple crawlers and health probes, not Playwright/Puppeteer bots that execute Angular's boot initializer. Allocation therefore requires hard bounds.
2. **Unsigned `X-Bff-Guest-Id` headers are weak assertions**: Relying on a plain header (`TrustedHeadersOnly` or `ClientCredentialsWithGuestHeader` + `X-Bff-Guest-Id`) leaves downstream APIs trusting an unsigned header if network isolation ever slips.
3. **Guest data poisoning on shared devices**: Merging `prevGuestId` solely from `AuthTransaction` without re-checking the browser's current guest cookie and validating merged fields lets attacker-seeded guest state slip into another user's account.
4. **Re-login on an already-authenticated session**: Must always rotate `sessionId` and delete the previous authenticated session without ever merging state between two human user identities.

## Decision

1. **Read-only `GET` + bounded `POST /bff/guest` for both `Lazy` and `Eager` modes**:
   - `GET /`, static assets, and `GET /bff/session` never allocate sessions.
   - `POST /bff/guest` (guarded XHR) returns `201 Created` when anonymous, `200 OK` (idempotent) when already guest, and `409 Conflict` when already authenticated.
   - **Allocation bounds**: IPv4 / IPv6 `/64` rate limits on `POST /bff/guest` and `GET /bff/login`; global caps on live guest sessions (`MaxLiveGuestSessions`) and pending `AuthTransaction` records (`MaxPendingAuthTransactions`, 10-minute TTL); 128-bit minimum random guest IDs (`guest_<base64url>`).
   - **Short untouched-guest TTL**: A newly minted guest session starts with a short idle TTL (default 30 minutes) and extends to the full guest sliding window (default 24 hours, capped at 7 days absolute) only on its first write (`HasWritten = true`).
2. **Guests belong to the BFF, deliberately (revised 2026-12-23)**:
   - A guest's API call carries the BFF's own access token, obtained from the IdP with the `client_credentials` grant and the same confidential client credentials the BFF uses for sign-in. Downstream APIs see one application calling and never learn which guest is behind a call. Nothing identifying the guest goes downstream: no guest JWT, no `X-Bff-Guest-Id` header.
   - The token is cached until `RefreshSkew` before it expires, and concurrent guest calls share one token request. If the IdP will not issue it, the call gets `503 {"error":"app_token_unavailable"}` with `Retry-After` and the guest session is kept. A failure is remembered for those 5 seconds, so guests queued behind a slow failure get the 503 at once instead of each calling the IdP again, and every IdP call times out after `Bff:Oidc:BackchannelTimeout` (10 seconds by default); `invalid_client` is logged as an error because it means the BFF is misconfigured. `Bff:Guest:DownstreamScopes` sets the requested scopes.
   - Guests get no privacy promise beyond this one: one guest session cannot see another's data. Anyone who needs more signs up.
   - It follows that data belonging to one guest lives in that guest's BFF session (session items, within the existing key, value and count limits), never downstream keyed by the token's `sub`, which is the same for every guest. For the app token, an API returns only data every guest may see, and endpoints for signed-in users refuse it. APIs recognize the app token as RFC 9068 shapes it: its `sub` is the client itself (`sub == azp`).
   - On sign-in, the guest upgrade handlers carry the guest's session data into the new authenticated session. The default handler copies every session item; a host that keeps guest data elsewhere replaces or adds a handler (each returns the session the next one receives).
3. **Hardened Guest → Authenticated upgrade and re-login rotation**:
   - Every successful login mints a new 256-bit `sessionId` and deletes the previous session (whether guest or previously authenticated). Two authenticated user identities are **never** merged.
   - When upgrading from a guest session, `POST /bff/callback/complete` re-checks in constant time that the browser's current `__Host-Http-bff_session` cookie still equals `transaction.PreviousGuestSessionId`. If it does not match (or is absent), the merge is skipped.
   - `IGuestUpgradeHandler` implementations must treat all guest data as untrusted input and apply the exact same schema validation and quotas as direct user writes.

## Consequences

### Positive

- Headless-browser floods cannot exhaust memory/Redis because guest sessions and pending login transactions are globally capped, rate-limited per `/64`, and aggressively expired when untouched.
- Downstream APIs verify every caller cryptographically against one issuer, the IdP: a user's token or the BFF's own token. There is no second, BFF-run signing key for APIs to trust, publish or rotate, and zero unsigned identity headers.
- Guest identifiers never leave the BFF, so a downstream API cannot correlate or track guests.
- Shared-device guest poisoning and cross-user session mixing are structurally blocked.

### Negative

- If a browser clears or replaces its guest cookie mid-login, guest data will not be merged (safe fail-closed behavior).
- Downstream APIs serve two modes and must tell them apart: user endpoints refuse the app token, and responses to the app token must be safe for every guest at once. An API that keys data by `sub` without that check would pool every guest's data together.
- Per-guest data is capped by the BFF session's limits (32 keys, 2 KB per value by default). A feature that needs more for guests needs a different design, or sign-up.
- The IdP must allow `client_credentials` for the BFF client and shape the token as RFC 9068 does. DevIdp does; the Keycloak dev realm enables the service account and pins its user id to the client id so that `sub == azp`.

## Rejected alternatives

- **Unsigned `X-Bff-Guest-Id` header**: Weakens downstream zero-trust identity to an unsigned header assertion.
- **BFF-signed guest JWT (the original decision 2)**: Downstream APIs had to trust a second issuer run by the BFF, and the BFF had to manage, publish and rotate a signing key. It bought downstream per-guest identity, which the product does not need: guest data can live in the BFF session. RFC 10017 expects the BFF to be a confidential client of one authorization server, not to mint tokens of its own.
- **Shared `client_credentials` token plus an unsigned guest header**: The header would reintroduce the unsigned assertion above, and per-guest identity downstream is not wanted.
- **24-hour TTL on untouched guest sessions**: Amplifies memory/Redis pressure from eager-mode drive-by visitors and headless bots.
- **Merging guest data without re-verifying the current cookie**: Allows stale or shared-device guest data to merge into an unrelated user's login.
