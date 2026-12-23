# Architecture Decision Records

This directory records the architectural decisions behind the `.NET 10` Backend-for-Frontend (BFF) hosting `angular-jig` with interactive OAuth 2.0 PKCE and Guest sessions. See [`../bff-oauth-guest-design.md`](../bff-oauth-guest-design.md) for the complete system specification.

| ADR | Title | Status |
| --- | --- | --- |
| [ADR-0001](0001-bff-single-origin-token-isolation.md) | Single-Origin `.NET 10` BFF with Backend-Only Token Isolation | Proposed |
| [ADR-0002](0002-strict-cookies-and-callback-trampoline.md) | 100% `SameSite=Strict` `__Host-Http-` Cookies with Same-Origin Callback Trampoline | Proposed |
| [ADR-0003](0003-ui-only-bff-access-and-exceptions.md) | UI-Only BFF Endpoint Enforcement (`Sec-Fetch-*` + `X-CSRF`) and Exceptions | Proposed |
| [ADR-0004](0004-dual-lazy-eager-guest-sessions-and-upgrade.md) | Unified Guest and Authenticated Sessions Supporting Lazy and Eager Creation | Proposed |
| [ADR-0005](0005-angular-jig-constitution-and-harness-compatibility.md) | Integrating BFF Auth with `angular-jig`'s Constitution and Offline Browser Gates | Proposed |
| [ADR-0006](0006-app-api-and-generated-contracts.md) | AppApi, Shared Team Data and Server Contracts Generated from zod | Accepted |
