using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Platform.Contracts;
using Platform.Core;

namespace Platform.Api.Auth;

public sealed class OperatorSessionService(IDataProtectionProvider dataProtection, IIdentityService identityService)
{
    public const string CookieName = "ewewatch_operator";
    private const string ProtectorPurpose = "EweWatch.OperatorSession.v1";
    private const string StateProtectorPurpose = "EweWatch.OperatorOidcState.v1";

    private readonly IDataProtector _sessionProtector = dataProtection.CreateProtector(ProtectorPurpose);
    private readonly IDataProtector _stateProtector = dataProtection.CreateProtector(StateProtectorPurpose);
    private readonly IIdentityService _identityService = identityService;

    public string ProtectOidcState(string state, string codeVerifier, string returnUrl)
    {
        var payload = $"{state}|{codeVerifier}|{returnUrl}|{DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds()}";
        return _stateProtector.Protect(payload);
    }

    public bool TryUnprotectOidcState(string protectedValue, out string state, out string codeVerifier, out string returnUrl)
    {
        state = string.Empty;
        codeVerifier = string.Empty;
        returnUrl = "/admin";
        try
        {
            var raw = _stateProtector.Unprotect(protectedValue);
            var parts = raw.Split('|');
            if (parts.Length != 4 || !long.TryParse(parts[3], out var exp) || DateTimeOffset.UtcNow.ToUnixTimeSeconds() > exp)
            {
                return false;
            }
            state = parts[0];
            codeVerifier = parts[1];
            returnUrl = parts[2].StartsWith("/admin", StringComparison.Ordinal) ? parts[2] : "/admin";
            return true;
        }
        catch
        {
            return false;
        }
    }

    public string CreateSessionCookie(AuthenticatedOperator op)
    {
        var exp = DateTimeOffset.UtcNow.AddHours(4).ToUnixTimeSeconds();
        var payload = $"{op.OperatorId:N}|{op.CsrfToken}|{op.DisplayName}|{exp}";
        return _sessionProtector.Protect(payload);
    }

    public async Task<AuthenticatedOperator?> TryValidateCookieAsync(HttpContext http, CancellationToken ct)
    {
        if (!http.Request.Cookies.TryGetValue(CookieName, out var rawCookie) || string.IsNullOrWhiteSpace(rawCookie))
        {
            return null;
        }

        try
        {
            var payload = _sessionProtector.Unprotect(rawCookie);
            var parts = payload.Split('|');
            if (parts.Length != 4 ||
                !Guid.TryParseExact(parts[0], "N", out var operatorId) ||
                !long.TryParse(parts[3], out var exp) ||
                DateTimeOffset.UtcNow.ToUnixTimeSeconds() > exp)
            {
                return null;
            }

            if (!await _identityService.IsOperatorActiveAsync(operatorId, ct))
            {
                return null;
            }

            return new AuthenticatedOperator(operatorId, string.Empty, string.Empty, parts[2], "active", parts[1]);
        }
        catch
        {
            return null;
        }
    }
}

public static class OperatorAuthEndpoints
{
    public static void MapOperatorAuth(this WebApplication app)
    {
        var adminAuth = app.MapGroup("/admin").ExcludeFromDescription();

        adminAuth.MapGet("/login", static async (
            HttpContext http,
            [FromServices] JwksCache jwksCache,
            [FromServices] OperatorSessionService sessions,
            [FromServices] DevOperatorBootstrapper bootstrapper,
            IOptions<AuthOptions> authOpts,
            IHostEnvironment env,
            string? returnUrl,
            CancellationToken ct) =>
        {
            await bootstrapper.EnsureReconciledAsync(force: false, ct);
            var auth = authOpts.Value;
            var (_, _, authEndpoint, _) = await jwksCache.GetDiscoveryAndKeysAsync(false, ct);

            var state = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(24));
            var verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
            var challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            var safeReturn = !string.IsNullOrWhiteSpace(returnUrl) && returnUrl.StartsWith("/admin", StringComparison.Ordinal)
                ? returnUrl
                : "/admin";

            var protectedState = sessions.ProtectOidcState(state, verifier, safeReturn);
            http.Response.Cookies.Append("ewewatch_oidc_state", protectedState, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = http.Request.IsHttps,
                MaxAge = TimeSpan.FromMinutes(10),
                Path = "/admin"
            });

            var redirectUri = ResolveCallbackUri(http, auth, env);
            var url = $"{authEndpoint}?response_type=code" +
                      $"&client_id={Uri.EscapeDataString(auth.OperatorClientId)}" +
                      $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
                      $"&scope={Uri.EscapeDataString("openid profile")}" +
                      $"&state={Uri.EscapeDataString(state)}" +
                      $"&code_challenge={Uri.EscapeDataString(challenge)}" +
                      $"&code_challenge_method=S256";

            return Results.Redirect(url);
        }).AllowAnonymous();

        adminAuth.MapGet("/callback", static async (
            HttpContext http,
            [FromServices] JwksCache jwksCache,
            [FromServices] OperatorSessionService sessions,
            IIdentityService identityService,
            IHttpClientFactory httpClientFactory,
            IOptions<AuthOptions> authOpts,
            IHostEnvironment env,
            string? code,
            string? state,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(state) ||
                !http.Request.Cookies.TryGetValue("ewewatch_oidc_state", out var stateCookie) ||
                !sessions.TryUnprotectOidcState(stateCookie, out var expectedState, out var verifier, out var returnUrl) ||
                !string.Equals(state, expectedState, StringComparison.Ordinal))
            {
                return Results.Unauthorized();
            }

            http.Response.Cookies.Delete("ewewatch_oidc_state", new CookieOptions { Path = "/admin" });

            var auth = authOpts.Value;
            var (jwks, tokenEndpoint, _, _) = await jwksCache.GetDiscoveryAndKeysAsync(false, ct);
            var redirectUri = ResolveCallbackUri(http, auth, env);

            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = redirectUri,
                ["client_id"] = auth.OperatorClientId,
                ["code_verifier"] = verifier
            };
            if (!string.IsNullOrWhiteSpace(auth.OperatorClientSecret))
            {
                form["client_secret"] = auth.OperatorClientSecret;
            }

            var client = httpClientFactory.CreateClient("keycloak");
            using var tokenResp = await client.PostAsync(tokenEndpoint, new FormUrlEncodedContent(form), ct);
            if (!tokenResp.IsSuccessStatusCode)
            {
                return Results.Unauthorized();
            }

            var tokenJson = await tokenResp.Content.ReadAsStringAsync(ct);
            using var tokenDoc = JsonDocument.Parse(tokenJson);
            var accessToken = tokenDoc.RootElement.GetProperty("access_token").GetString();
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                return Results.Unauthorized();
            }

            var handler = new JsonWebTokenHandler();
            var validation = await handler.ValidateTokenAsync(accessToken, new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKeys = jwks.GetSigningKeys(),
                ValidateIssuer = true,
                ValidIssuer = auth.Issuer,
                ValidateAudience = true,
                ValidAudience = auth.OperatorAudience,
                ValidateLifetime = true,
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256, SecurityAlgorithms.EcdsaSha256]
            });

            if (!validation.IsValid || validation.SecurityToken is not JsonWebToken jwt)
            {
                return Results.Unauthorized();
            }

            var hasOperatorRole = HasRole(jwt, auth.OperatorRole);
            if (!hasOperatorRole)
            {
                return Results.Forbid();
            }

            var displayName = jwt.TryGetClaim("preferred_username", out var u) ? u.Value : jwt.Subject;
            var csrfToken = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(24));
            var opResult = await identityService.ResolveOrProvisionOperatorAsync(jwt.Issuer, jwt.Subject, displayName, csrfToken, ct);
            if (!opResult.IsSuccess)
            {
                return Results.Forbid();
            }

            var cookieValue = sessions.CreateSessionCookie(opResult.Value!);
            http.Response.Cookies.Append(OperatorSessionService.CookieName, cookieValue, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = http.Request.IsHttps,
                MaxAge = TimeSpan.FromHours(4),
                Path = "/admin"
            });

            return Results.Redirect(returnUrl);
        }).AllowAnonymous();

        adminAuth.MapPost("/logout", static (HttpContext http) =>
        {
            http.Response.Cookies.Delete(OperatorSessionService.CookieName, new CookieOptions { Path = "/admin" });
            return Results.Redirect("/");
        }).AllowAnonymous();
    }

    private static string ResolveCallbackUri(HttpContext http, AuthOptions auth, IHostEnvironment env)
    {
        if (http.Request.Host.HasValue)
        {
            var host = http.Request.Host.Host;
            var isLoopback = string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
                || string.Equals(host, "127.0.0.1", StringComparison.Ordinal);
            if (env.IsDevelopment() || isLoopback)
            {
                return $"{http.Request.Scheme}://{http.Request.Host}{http.Request.PathBase}/admin/callback";
            }
        }

        return $"{auth.PublicBaseUrl.TrimEnd('/')}/admin/callback";
    }

    private static bool HasRole(JsonWebToken jwt, string requiredRole)
    {
        foreach (var claim in jwt.Claims)
        {
            if (claim.Type == "roles" && string.Equals(claim.Value, requiredRole, StringComparison.Ordinal))
            {
                return true;
            }
            if (claim.Type == "realm_access" && !string.IsNullOrWhiteSpace(claim.Value))
            {
                try
                {
                    using var doc = JsonDocument.Parse(claim.Value);
                    if (doc.RootElement.TryGetProperty("roles", out var roles) && roles.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var r in roles.EnumerateArray())
                        {
                            if (string.Equals(r.GetString(), requiredRole, StringComparison.Ordinal))
                            {
                                return true;
                            }
                        }
                    }
                }
                catch { }
            }
        }
        return false;
    }
}
