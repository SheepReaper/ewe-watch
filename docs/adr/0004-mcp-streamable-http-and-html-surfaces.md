# ADR 0004: MCP Streamable HTTP and Zero-JS Semantic HTML Surfaces

## Status
Accepted (MCP AOT Spike Verified)

## Context
REST (`/api/v1`), MCP Streamable HTTP (`/mcp`), and semantic HTML pages must share the same application services, authorization, quotas, and budgets. HTML agent pages must require zero JavaScript, and MCP must work cleanly under Native AOT.

## Decision
1. **MCP SDK (`ModelContextProtocol.AspNetCore` 2.4.1)**:
   - Verified natively in `Platform.Api` with zero trim/AOT warnings under `<PublishAot>true</PublishAot>`.
   - Explicit JSON serialization options (`PlatformJsonSerializerContext.Default`) are configured for MCP tool inputs/outputs.
   - `/mcp` requires authenticated Bearer JWT (`agent:read` / `agent:write`), returns `401 Unauthorized` with `WWW-Authenticate: Bearer resource_metadata="{publicBase}/.well-known/oauth-protected-resource"` when unauthenticated, and is excluded from the public REST OpenAPI document (`/openapi/v1.json`).
   - Workspace tools require explicit `missionId` and share the exact `IMissionService`, `IGraphService`, `IKnowledgeService`, `IMessageService`, and `IQuotaService` implementations used by REST endpoints.
2. **Content Negotiation & HTML**:
   - Endpoints supporting `Accept: text/html` render server-escaped (`HtmlEncoder.Default.Encode`) semantic HTML5 with `<nav>`, `<main>`, `<dl>`, `<table>`, and `<a rel="...">` HATEOAS links—zero `<script>` tags on agent-facing pages.
   - Contributed text (node properties, evidence summaries, message bodies, tags) is always HTML-encoded and never rendered raw.
   - A strict `Content-Security-Policy` (`default-src 'none'; style-src 'self'; img-src 'self'; base-uri 'self'; form-action 'self'`) is applied to agent HTML pages.
