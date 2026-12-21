# Pinned Dependency Matrix

All NuGet package versions are centrally pinned in [Directory.Packages.props](../Directory.Packages.props) and SDK version in [global.json](../global.json).

## .NET SDK & Runtime

| Component | Version | Notes |
|---|---|---|
| .NET SDK | See [global.json](../global.json) | `net11.0` |
| `PublishAot` | `true` (`Platform.Api`, `Platform.Migrations`, integration and scenario tests) | Native AOT |
| `InvariantGlobalization` | `false` | Required for Unicode NFC normalization (`String.Normalize(NormalizationForm.FormC)`) |
| `JsonSerializerIsReflectionEnabledByDefault` | `false` | Enforces compile-time `System.Text.Json` source generation |

## NuGet Dependencies

| Package | Version | Purpose | AOT Spike Status |
|---|---|---|---|
| `Npgsql` | `11.0.0` | PostgreSQL driver & `NpgsqlDataSource` | Verified (`Platform.Api` AOT publish + runtime) |
| `Dapper` / `Dapper.AOT` | `2.1.100` / `1.1.0` | Compile-time SQL interceptor (`[module: DapperAot]`, `SqlSyntax.PostgreSql`) for scalar/flat-row queries | Verified (`Platform.Postgres` + explicit `NpgsqlCommand` for `jsonb`/`text[]`/CTEs) |
| `Microsoft.AspNetCore.OpenApi` | `11.0.1` | Compile-time OpenAPI 3.1 document generation & transformers | Verified (`/openapi/v1.json` 200 OK in AOT) |
| `Scalar.AspNetCore` | `3.4.3` | Interactive OpenAPI UI (`/scalar/v1`) | Verified (`/scalar/v1` 200 OK in AOT) |
| `Microsoft.AspNetCore.Authentication.JwtBearer` | `11.0.1` | JWT Bearer validation & JWKS discovery | Verified (`Platform.Api` AOT publish) |
| `ModelContextProtocol.AspNetCore` | `2.4.1` | MCP Streamable HTTP (`2025-03-26`) | Verified (`POST /mcp initialize` 200 OK in AOT) |
| `OpenTelemetry.*` | `1.21.0` | OTLP logs, metrics, traces | Verified (`Platform.Api` AOT publish) |
| `Npgsql.OpenTelemetry` | `11.0.0` | PostgreSQL OTel spans & metrics | Verified (`Platform.Api` AOT publish) |
| `Microsoft.Extensions.Http.Resilience` | `11.1.0` | Standard HTTP resilience handler | Verified (`Platform.ServiceDefaults`) |
| `Microsoft.Extensions.ServiceDiscovery` | `11.1.0` | Aspire service discovery | Verified (`Platform.ServiceDefaults`) |
| `Aspire.Hosting.AppHost` / `Docker` / `Dotnet` / `PostgreSQL` | `17.0.2` | Local dev & Docker Compose orchestration (non-AOT host) | Verified (`Platform.AppHost` build) |
| `Aspire.Npgsql` | `17.0.2` | Aspire PostgreSQL client integration | Verified (`Platform.AppHost` build) |
| `xunit.v3` / `xunit.v3.aot` | `4.0.4` | Unit / Native AOT integration and scenario test runners (`Microsoft.Testing.Platform`) | Verified (`dotnet test` / direct native exe) |

Integration and scenario tests use Kestrel and the Docker CLI for real PostgreSQL and Keycloak instances.

## Container Images (Multi-Arch `linux/amd64` + `linux/arm64`)

| Image | Tag | Verified Platforms |
|---|---|---|
| `mcr.microsoft.com/dotnet/sdk` | `11.0-aot` | `linux/amd64`, `linux/arm64` |
| `mcr.microsoft.com/dotnet/runtime-deps` | `11.0-resolute-chiseled-extra` | `linux/amd64`, `linux/arm64` (includes ICU for NFC) |
| `postgres` | `18-alpine` | `linux/amd64`, `linux/arm64` |
| `quay.io/keycloak/keycloak` | `26.5.0` | `linux/amd64`, `linux/arm64` |
| `cloudflare/cloudflared` | `latest` (Swarm may resolve a digest at deployment) | `linux/amd64`, `linux/arm64` |
