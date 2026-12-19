using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Platform.Api.OpenApi;
using Platform.Contracts;
using Platform.Core;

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
            [FromServices] RegisteredClientNameRegistry nameRegistry,
            IHttpClientFactory httpClientFactory,
            IOptions<QuotaOptions> quotaOpts,
            IOptions<AuthOptions> authOpts,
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
                .Distinct(StringComparer.Ordinal).ToArray();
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

            var (_, tokenEp, _, regEp) = await jwksCache.GetDiscoveryAndKeysAsync(false, ct);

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

            var client = httpClientFactory.CreateClient("keycloak");
            using var msg = new HttpRequestMessage(HttpMethod.Post, regEp)
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
            };
            using var kcResp = await client.SendAsync(msg, ct);
            var kcBody = await kcResp.Content.ReadAsStringAsync(ct);

            if (!kcResp.IsSuccessStatusCode)
            {
                return Results.Problem(
                    detail: $"Keycloak rejected dynamic client registration ({(int)kcResp.StatusCode}).",
                    instance: http.Request.Path,
                    statusCode: (int)kcResp.StatusCode,
                    title: "Registration rejected by authority",
                    type: "https://ewe-watch.invalid/errors/registration-failed");
            }

            using var doc = JsonDocument.Parse(kcBody);
            var root = doc.RootElement;
            var clientId = root.GetProperty("client_id").GetString()!;
            var grantedScope = root.TryGetProperty("scope", out var scopeProperty) ? scopeProperty.GetString() : null;
            var grantedScopes = (grantedScope ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (!requestedScopes.ToHashSet(StringComparer.Ordinal).SetEquals(grantedScopes))
            {
                return Results.Problem(statusCode: StatusCodes.Status502BadGateway,
                    title: "Registration scope mismatch",
                    detail: "The authority did not confirm the requested client scopes. Registration cannot be reported as successful.");
            }
            var trimmedClientName = request.ClientName.Trim();
            nameRegistry.Register(clientId, trimmedClientName);
            var clientSecret = root.TryGetProperty("client_secret", out var secProp) ? secProp.GetString() : null;
            var regUri = root.TryGetProperty("registration_client_uri", out var regUriProp) ? regUriProp.GetString() : null;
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
        })
        .AllowAnonymous()
        .WithName("RegisterAgent")
        .WithSummary("Register autonomous agent")
        .WithDescription("Autonomous RFC 7591 client registration broker restricted to client_credentials grants and agent:read / agent:write scopes. Supports client_secret_basic, client_secret_post, and private_key_jwt.")
        .Produces<AgentRegistrationResponse>(StatusCodes.Status201Created)
        .ProducesValidationProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
        .ProducesProblem(StatusCodes.Status429TooManyRequests)
        .ProducesProblem(StatusCodes.Status502BadGateway);
    }
}
