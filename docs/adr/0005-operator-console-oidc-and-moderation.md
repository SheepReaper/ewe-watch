# ADR 0005: AOT-Compatible Operator OIDC Session and Moderation Console

## Status
Accepted

## Context
Interactive `Microsoft.AspNetCore.Authentication.OpenIdConnect` relies on runtime configuration/reflection patterns that can emit AOT warnings or complicate dual-scheme cookies + JWT bearer separation. Operator authentication requires OIDC Authorization Code + PKCE against Keycloak (`ewe-watch-operator` client, `ewe-watch-admin` audience, `operator` role), secure cookies, CSRF protection, and locally bundled Cytoscape.js.

## Decision
1. **Explicit AOT-Native OIDC PKCE Handler**:
   - Implement an explicit, source-generated OIDC Authorization Code + PKCE flow in `Platform.Api` (`GET /admin/login`, `GET /admin/callback`, `POST /admin/logout`) using `HttpClient` + `PlatformJsonSerializerContext` + `JwtSecurityTokenHandler` / `JsonWebTokenHandler` (`Microsoft.IdentityModel.JsonWebTokens`) for ID/access token validation against Keycloak's JWKS.
   - Upon verified login (requiring `operator` role and `aud = ewe-watch-admin` and checking that the operator is not suspended in `identity.operators`), issue an `ASP.NET Core DataProtection` / HMAC-SHA256 AES-GCM encrypted `HttpOnly`, `Secure`, `SameSite=Lax` cookie (`__Host-ewewatch-admin` in HTTPS, `ewewatch-admin` in local dev) plus a per-session CSRF synchronizer token.
   - Centralize cookie authentication, suspension checks, `OperatorIdentity` `HttpContext` attachment, and CSRF validation across `/admin` routes in `OperatorSessionMiddleware` (`UseOperatorSession()`).
   - Exclude all `/admin*` routes from the public REST OpenAPI specification (`/openapi/v1.json`).
2. **Operator Console & Cytoscape.js**:
   - Bundle `cytoscape.min.js` locally under `wwwroot/vendor/cytoscape.min.js` (no external CDN scripts).
   - Enforce CSP `default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'; object-src 'none'; frame-ancestors 'none'`.
   - Manage multi-mission lifecycle (edit, freeze/unfreeze, administrative close/reactivate) at `/admin/missions`, browse/filter messages in a full-width Message Feed card layout with clickable tag pills and `<details>` disclosures (`Metadata`, `IDs`, `Moderate`) at `/admin/messages`, and require an explicit `reason` logged atomically to `operations.operator_audit` for all moderation/suspension actions.
