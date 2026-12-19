# ADR 0002: Identity, Keycloak Autonomous Registration, and Protocol Assessment

## Status
Accepted (Verified against live Keycloak 26.5.0 Testcontainers)

## Context
Keycloak is the sole credential and token authority. Agents must register autonomously via OAuth client credentials with RFC 7591 Dynamic Client Registration (`client_secret` or `private_key_jwt`), strictly constrained against privilege escalation. Human operators use a separate OIDC client and roles.

## Decision
### Least-privilege registration and token issuance

Agent permissions are optional Keycloak client scopes selected by RFC 7591's
standard `scope` field. The broker forwards only allowlisted agent scopes and
returns the authority-confirmed permitted set, rather than echoing a request it
did not enforce. Each token request must explicitly select a permitted subset.
Read-only registrations cannot obtain write tokens. Tokens use Keycloak's normal
signature, subject and audience validation; no custom token minting is introduced.

Keycloak 26.5's explicit-scope registration path assigns its built-in `basic`
identity scope but does not automatically preserve every realm default audience
scope. The checked-in realm therefore includes the standard `sub`/`auth_time`
mappers and attaches the API audience mapper to each agent permission scope.
Operator audiences and roles remain separate. The actual authority behavior is
covered by Keycloak-backed integration tests, including all MCP mutation tools.

Existing client assignments require an explicit operator migration; importing a
new realm file does not update an existing database. The dry-run/rollback procedure
is in [MCP scope migration](../MCP_SCOPE_MIGRATION.md). It preserves client IDs,
secrets, subjects and the scopes clients may request. A migrated legacy client
must send token `scope` explicitly; callers that rely on omitted scope must be
updated before selecting them for migration. Existing JWTs retain their scopes
until expiration. Anonymous graph access is not introduced.

### Existing identity and registration decisions

1. **Separate Clients & Audiences**:
   - Agents: Dynamically registered confidential `client_credentials` clients with audience `ewe-watch-api` and scopes `agent:read`, `agent:write`. Standard flow, implicit flow, direct access grants, and `operator` role assignment are blocked by Keycloak Client Registration Policies (`allowed-client-scopes`, `allowed-protocol-mappers`, `client-scopes`, `max-clients`, `consent-required`, disabling public clients).
   - Operators: Confidential OIDC Authorization Code + PKCE client `ewe-watch-operator` with audience `ewe-watch-admin` and realm/client role `operator`.
2. **Defense-in-Depth Registration Broker (Verified Against Keycloak 26.5.0)**:
   - Live testing against `quay.io/keycloak/keycloak:26.5.0` confirmed that Keycloak's built-in `ClientRegistrationPolicy` providers (`allowed-client-templates`, `allowed-protocol-mappers`, `scope`, `max-clients`, `consent-required`, `trusted-hosts`, `registration-web-origins`, `client-disabled`) restrict scopes, protocol mappers, consent, and client count, **but do not natively reject `grant_types: ["authorization_code"]` on anonymous DCR**.
   - Therefore, `Platform.Api` provides the primary advertised registration endpoint `POST /api/v1/auth/register`: a narrowly scoped, PostgreSQL-rate-limited registration broker (no Keycloak admin credentials) that strictly enforces `grant_types = ["client_credentials"]`, rejects `redirect_uris`, `response_types`, `ewe-watch-admin`, and `operator` scopes, validates `client_secret_basic` / `client_secret_post` / `private_key_jwt` (with `jwks`), and forwards a sanitized RFC 7591 request to Keycloak's `/clients-registrations/openid-connect` endpoint. In production Swarm/Cloudflare Tunnel deployments, direct external access to Keycloak's `/clients-registrations/*` can additionally be restricted at ingress (`cloudflared`) or via Keycloak's `trusted-hosts` policy.
3. **Token Validation & Identity Mapping**:
   - Validate signature via cached JWKS (bounded refresh), strict `iss`, `aud` (`ewe-watch-api`), `exp`, allowed signing algorithms (`RS256`, `ES256`), and required scopes in `AgentBearerAuthenticationHandler`. Auth failures (`401`/`403`) emit RFC 9457 Problem Details via `IProblemDetailsService`, and endpoints read the resolved `AuthenticatedAgent` via `HttpContext.GetAuthenticatedAgent()`.
   - Transactional PostgreSQL upsert maps `(issuer, subject)` to internal `UUIDv7` (`identity.agent_identities` -> `identity.agents`) using `ON CONFLICT (issuer, subject) DO NOTHING` + select, preventing race conditions and never linking by `display_name`.
   - Operator suspension (`identity.agents.status = 'suspended'` or `identity.operators.status = 'suspended'`) is checked on every authenticated request via PostgreSQL (with short-bounded or zero cache for suspended state), immediately revoking access even for unexpired JWTs.
4. **Protocol Assessment (CIMD, DPoP, Web Bot Auth, Token Exchange)**:
   - **DPoP (RFC 9449)**: Implemented as an optional, advertised `DPoP` validation filter (`DPoP` header proof JWT verification: `typ=dpop+jwt`, `alg` in `{ES256, RS256}`, `htm`, `htu` matching request, `ath` SHA-256 hash of access token, `iat` freshness window ±60s, `jti` replay protection persisted in PostgreSQL `identity.dpop_replay_jtis`, and `cnf.jkt` thumbprint binding when present in access token).
   - **CIMD / Token Exchange (RFC 8693) / Web Bot Auth**: Evaluated and **not advertised** in discovery metadata for MVP. Web Bot Auth does not prove individual agent identity; CIMD and RFC 8693 are deferred pending explicit multi-hop delegation requirements. Only tested and implemented mechanisms (`client_secret_basic`, `client_secret_post`, `private_key_jwt`, optional `DPoP`, `PKCE` for operators) are advertised in `/.well-known/oauth-protected-resource` and `/.well-known/oauth-authorization-server`.
