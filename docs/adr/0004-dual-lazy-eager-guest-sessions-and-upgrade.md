# ADR-0004: Unified Guest and Authenticated Sessions with Bounded Allocation and Signed Guest JWTs

Status: Proposed (v2 hardened)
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
2. **Signed Guest JWT only (no unsigned guest header variant)**:
   - Downstream APIs **always** identify guests via a short-lived (5-minute) asymmetric JWT signed by `BffHost`'s internal signing key (`sub: guest_<id>`, `actor_type: guest`, dedicated `iss` and `aud`).
   - `TrustedHeadersOnly`, `ClientCredentialsWithGuestHeader`, and the unsigned `X-Bff-Guest-Id` header are removed.
3. **Hardened Guest → Authenticated upgrade and re-login rotation**:
   - Every successful login mints a new 256-bit `sessionId` and deletes the previous session (whether guest or previously authenticated). Two authenticated user identities are **never** merged.
   - When upgrading from a guest session, `POST /bff/callback/complete` re-checks in constant time that the browser's current `__Host-bff_session` cookie still equals `transaction.PreviousGuestSessionId`. If it does not match (or is absent), the merge is skipped.
   - `IGuestUpgradeHandler` implementations must treat all guest data as untrusted input and apply the exact same schema validation and quotas as direct user writes.

## Consequences

### Positive

- Headless-browser floods cannot exhaust memory/Redis because guest sessions and pending login transactions are globally capped, rate-limited per `/64`, and aggressively expired when untouched.
- Downstream APIs verify every caller (human user or guest) cryptographically via JWT signatures, issuers, and audiences — zero unsigned identity headers.
- Shared-device guest poisoning and cross-user session mixing are structurally blocked.

### Negative

- If a browser clears or replaces its guest cookie mid-login, guest data will not be merged (safe fail-closed behavior).
- Downstream APIs must validate the BFF's guest JWT signing key alongside the IdP's JWKS.

## Rejected alternatives

- **Unsigned `X-Bff-Guest-Id` header or shared `client_credentials` token for guests**: Weakens downstream zero-trust identity to an unsigned header assertion.
- **24-hour TTL on untouched guest sessions**: Amplifies memory/Redis pressure from eager-mode drive-by visitors and headless bots.
- **Merging guest data without re-verifying the current cookie**: Allows stale or shared-device guest data to merge into an unrelated user's login.
