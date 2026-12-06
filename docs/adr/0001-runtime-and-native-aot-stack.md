# ADR 0001: .NET 11 Native AOT Modular Monolith Stack

## Status
Accepted (Verified on .NET 11)

## Context
The platform requires ASP.NET Core Minimal APIs compiled with Native AOT (`PublishAot=true`), PostgreSQL-only persistence (`Npgsql` + `Dapper.AOT`), source-generated `System.Text.Json`, OpenAPI + Scalar, OpenTelemetry, and Linux `amd64` + `arm64` multi-architecture container support.

## Decision
1. Target `.NET 11` (`net11.0`) pinned in `global.json` (`11.0.100` with `latestFeature` rollForward) and Central Package Management in `Directory.Packages.props`.
2. Disable runtime reflection JSON (`JsonSerializerIsReflectionEnabledByDefault=false`) and keep `InvariantGlobalization=false` so Unicode NFC normalization (`NormalizationForm.FormC`) functions accurately across locales; use `runtime-deps:11.0-resolute-chiseled-extra` in containers to include ICU.
3. Enable selective `Dapper.AOT` (`[module: DapperAot]`, `[module: SqlSyntax(SqlSyntax.PostgreSql)]`) with `<InterceptorsNamespaces>$(InterceptorsNamespaces);Dapper.AOT</InterceptorsNamespaces>` for scalar and flat-row queries (`internal sealed record` row projections with `DateTime` -> `DateTimeOffset` helpers), alongside explicit `NpgsqlCommand` / `NpgsqlDataSource` readers for `jsonb`, `text[]`, dynamic SQL filters, and recursive CTE graph queries.
4. Use .NET 11 source-generated Minimal API request validation (`builder.Services.AddValidation()` / `ValidationsGenerator`) with AOT-safe DataAnnotations and custom attributes (`NonEmptyGuidAttribute`, `JsonObjectPayloadAttribute`, `MaxItemsAttribute`, `PublicHttpUriAttribute`, `OpenApiAllowedValuesAttribute`) on `Platform.Contracts` request DTOs, domain/normalization checks in `Platform.Core`, and unified RFC 9457 error responses via `IProblemDetailsService` (no reflection-based validation libraries).
5. Publish an AOT-safe OpenAPI 3.1 specification and `Scalar.AspNetCore` (`3.4.3`) UI via `EweWatchOpenApiExtensions`, documenting `Bearer`/`OAuth2` security schemes, tag groups (`x-tagGroups`), concurrency headers (`ETag`, `If-Match`, `If-None-Match`), response codes, and schema formats/enums while excluding internal, admin, discovery, and MCP routes.

## Spike Verification Results
- `dotnet publish src/Platform.Api/Platform.Api.csproj -c Release -r win-x64` succeeded with 0 trim/AOT warnings under `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`.
- Executed the published Native AOT binary (`Platform.Api.exe`) and verified `GET /health/live` (200), `GET /health/ready` (200), `GET /openapi/v1.json` (200), `GET /scalar/v1` (200), and `POST /mcp` (`initialize` -> 200 SSE `protocolVersion: "2025-03-26"`).
