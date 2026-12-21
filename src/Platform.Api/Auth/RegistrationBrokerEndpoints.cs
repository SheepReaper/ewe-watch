using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

using Platform.Api.OpenApi;
using Platform.Contracts;
using Platform.Core;

using Polly.CircuitBreaker;
using Polly.RateLimiting;
using Polly.Timeout;

namespace Platform.Api.Auth;

public static class RegistrationBrokerEndpoints
{
    public static void MapRegistrationBroker(this WebApplication app)
    {
        var auth = app.MapGroup("/api/v1/auth")
            .WithTags("Authentication");

        auth.MapPost("/register", static async (
            HttpContext http,
            AgentRegistrationRequest request,
            IQuotaService quotaService,
            [FromServices] JwksCache jwksCache,
            [FromServices] RegistrationAttempts attempts,
            IHttpClientFactory httpClientFactory,
            IOptions<QuotaOptions> quotaOpts,
            IOptions<AuthOptions> authOpts,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var q = quotaOpts.Value;
            var ipKey = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var globalCheck = await quotaService.TryConsumeAsync("reg:global", q.RegistrationPerWindow * 5, q.RegistrationPerWindow * 5, 1, ct);
            if (!globalCheck.IsSuccess)
            {
                return Results.Problem(
                    detail: globalCheck.Error!.Detail,
                    instance: http.Request.Path,
                    statusCode: 429,
                    title: "Rate limit exceeded",
                    type: "https://ewe-watch.invalid/errors/rate-limited");
            }

            var ipCheck = await quotaService.TryConsumeAsync($"reg:ip:{ipKey}", q.RegistrationPerWindow, q.RegistrationPerWindow, 1, ct);
            if (!ipCheck.IsSuccess)
            {
                if (ipCheck.Error!.RetryAfterSeconds is int retry)
                    http.Response.Headers.RetryAfter = retry.ToString();
                return Results.Problem(
                    detail: ipCheck.Error.Detail,
                    instance: http.Request.Path,
                    statusCode: 429,
                    title: "Registration rate limit exceeded",
                    type: "https://ewe-watch.invalid/errors/rate-limited");
            }

            var idempotencyHeaders = http.Request.Headers["Idempotency-Key"];
            var idempotencyKey = idempotencyHeaders.ToString();
            if (idempotencyHeaders.Count != 1 || !Idempotency.IsValidKey(idempotencyKey))
            {
                return Results.Problem(
                    detail: "Idempotency-Key must be a single 1..128 character value containing visible ASCII without commas.",
                    instance: http.Request.Path,
                    statusCode: 400,
                    title: "Invalid idempotency key",
                    type: "https://ewe-watch.invalid/errors/idempotency-key");
            }

            if (string.IsNullOrWhiteSpace(request.ClientName) || request.ClientName.Trim().Length > 128)
            {
                return Results.Problem(
                    detail: "client_name must be 1..128 characters.",
                    instance: http.Request.Path,
                    statusCode: 400,
                    title: "Validation failed",
                    type: "https://ewe-watch.invalid/errors/validation");
            }

            var authMethod = string.IsNullOrWhiteSpace(request.TokenEndpointAuthMethod)
                ? "client_secret_basic"
                : request.TokenEndpointAuthMethod.Trim();

            if (authMethod is not ("client_secret_basic" or "client_secret_post" or "private_key_jwt"))
            {
                return Results.Problem(
                    detail: "token_endpoint_auth_method must be client_secret_basic, client_secret_post, or private_key_jwt.",
                    instance: http.Request.Path,
                    statusCode: 400,
                    title: "Unsupported auth method",
                    type: "https://ewe-watch.invalid/errors/validation");
            }

            if (authMethod == "private_key_jwt" && !request.Jwks.HasValue && string.IsNullOrWhiteSpace(request.JwksUri))
            {
                return Results.Problem(
                    detail: "private_key_jwt requires jwks or jwks_uri.",
                    instance: http.Request.Path,
                    statusCode: 400,
                    title: "Missing public key",
                    type: "https://ewe-watch.invalid/errors/validation");
            }

            if (!string.IsNullOrWhiteSpace(request.JwksUri) &&
                (!Normalization.TryValidateSourceUri(request.JwksUri, out _, out var jwksUriErr)))
            {
                return Results.Problem(
                    detail: jwksUriErr ?? "jwks_uri must be a valid public HTTP(S) URI.",
                    instance: http.Request.Path,
                    statusCode: 400,
                    title: "Invalid jwks_uri",
                    type: "https://ewe-watch.invalid/errors/validation");
            }

            // Strictly allow only agent:read / agent:write scopes; never operator/admin/openid.
            var requestedScopes = (request.Scope ?? "agent:read agent:write")
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (requestedScopes.Length == 0) requestedScopes = ["agent:read", "agent:write"];
            foreach (var s in requestedScopes)
            {
                if (s is not ("agent:read" or "agent:write"))
                {
                    return Results.Problem(
                        detail: $"Scope '{s}' cannot be requested through autonomous agent registration.",
                        instance: http.Request.Path,
                        statusCode: 403,
                        title: "Forbidden scope",
                        type: "https://ewe-watch.invalid/errors/forbidden-scope");
                }
            }

            // Build sanitized RFC 7591 payload for Keycloak (no redirect_uris, client_credentials only, no admin credentials)
            var payload = new JsonObject
            {
                ["client_name"] = request.ClientName.Trim(),
                ["grant_types"] = new JsonArray("client_credentials"),
                ["response_types"] = new JsonArray(),
                ["redirect_uris"] = new JsonArray(),
                ["token_endpoint_auth_method"] = authMethod,
                // Keycloak maps RFC 7591 scope to optional client scopes. Agent scopes must
                // not also be realm default scopes, which would defeat token downscoping.
                ["scope"] = string.Join(' ', requestedScopes)
            };

            if (authMethod == "private_key_jwt")
            {
                if (request.Jwks.HasValue)
                {
                    payload["jwks"] = JsonNode.Parse(request.Jwks.Value.GetRawText());
                }
                if (!string.IsNullOrWhiteSpace(request.JwksUri))
                {
                    payload["jwks_uri"] = request.JwksUri.Trim();
                }
            }

            var payloadJson = payload.ToJsonString();
            var reservation = await attempts.ReserveAsync(idempotencyKey, Idempotency.Fingerprint(payloadJson), ct);
            if (reservation.Status != RegistrationAttemptStatus.Reserved)
            {
                var (title, detail, type) = reservation.Status switch
                {
                    RegistrationAttemptStatus.Mismatched =>
                        ("Idempotency key conflict", "This key was already used with a different registration request.", "idempotency-conflict"),
                    RegistrationAttemptStatus.Completed =>
                        ("Registration already completed", "The previous registration succeeded, but its credentials cannot be recovered or replayed.", "registration-completed"),
                    _ =>
                        ("Registration outcome indeterminate", "The previous attempt may have created a client. It will not be repeated automatically; credentials may be unrecoverable.", "registration-indeterminate")
                };
                return Results.Problem(detail: detail, instance: http.Request.Path, statusCode: 409,
                    title: title, type: $"https://ewe-watch.invalid/errors/{type}");
            }

            var logger = loggerFactory.CreateLogger("Platform.Api.Auth.RegistrationBroker");
            var client = httpClientFactory.CreateClient("keycloak");
            try
            {
                var (_, _, _, regEp) = await jwksCache.GetDiscoveryAndKeysAsync(false, ct);
                using var msg = new HttpRequestMessage(HttpMethod.Post, regEp)
                {
                    Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
                };
                using var kcResp = await client.SendAsync(msg, ct);
                if (!kcResp.IsSuccessStatusCode)
                {
                    logger.LogWarning("Registration authority returned HTTP {StatusCode}; outcome remains indeterminate.", (int)kcResp.StatusCode);
                    return Indeterminate(http);
                }

                using var doc = JsonDocument.Parse(await kcResp.Content.ReadAsStringAsync(ct));
                var root = doc.RootElement;
                var clientId = root.TryGetProperty("client_id", out var idProperty) && idProperty.ValueKind == JsonValueKind.String
                    ? idProperty.GetString() : null;
                var grantedScope = root.TryGetProperty("scope", out var scopeProperty) && scopeProperty.ValueKind == JsonValueKind.String
                    ? scopeProperty.GetString() : null;
                var grantedScopes = (grantedScope ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (string.IsNullOrWhiteSpace(clientId) || !requestedScopes.ToHashSet(StringComparer.Ordinal).SetEquals(grantedScopes))
                {
                    logger.LogWarning("Registration authority did not confirm the client identity and requested scopes.");
                    return Indeterminate(http);
                }
                var clientSecret = root.TryGetProperty("client_secret", out var secProp) && secProp.ValueKind == JsonValueKind.String
                    ? secProp.GetString() : null;
                var regUri = root.TryGetProperty("registration_client_uri", out var regUriProp) && regUriProp.ValueKind == JsonValueKind.String
                    ? regUriProp.GetString() : null;
                if (authMethod != "private_key_jwt" && string.IsNullOrWhiteSpace(clientSecret))
                {
                    logger.LogWarning("Registration authority did not return the required client secret.");
                    return Indeterminate(http);
                }
                var trimmedClientName = request.ClientName.Trim();
                await attempts.CompleteAsync(idempotencyKey, reservation.AttemptId, authOpts.Value.Issuer, clientId, trimmedClientName, ct);
                var publicTokenEp = $"{authOpts.Value.Issuer.TrimEnd('/')}/protocol/openid-connect/token";

                var responseDto = new AgentRegistrationResponse(
                    clientId,
                    clientSecret,
                    trimmedClientName,
                    authMethod,
                    ["client_credentials"],
                    grantedScope!,
                    regUri,
                    publicTokenEp);

                return Results.Json(responseDto, PlatformJsonSerializerContext.Default.AgentRegistrationResponse, statusCode: 201);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or Npgsql.NpgsqlException or InvalidOperationException
                                       or TimeoutRejectedException or BrokenCircuitException or RateLimiterRejectedException ||
                                       ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Registration attempt did not produce a durable confirmed outcome.");
                return Indeterminate(http);
            }
        })
        .AllowAnonymous()
        .WithName("RegisterAgent")
        .WithSummary("Register autonomous agent")
        .WithIdempotencyKey()
        .WithDescription("Autonomous RFC 7591 registration. Requires a unique Idempotency-Key retained for 24 hours; credentials cannot be replayed. Ambiguous outcomes are not retried automatically.")
        .Produces<AgentRegistrationResponse>(StatusCodes.Status201Created)
        .ProducesValidationProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
        .ProducesProblem(StatusCodes.Status429TooManyRequests)
        .ProducesProblem(StatusCodes.Status502BadGateway);
    }

    private static IResult Indeterminate(HttpContext http) => Results.Problem(
        detail: "The authority may have created a client. The attempt will not be repeated automatically; credentials may be unrecoverable.",
        instance: http.Request.Path,
        statusCode: StatusCodes.Status502BadGateway,
        title: "Registration outcome indeterminate",
        type: "https://ewe-watch.invalid/errors/registration-indeterminate");
}
