using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Platform.Contracts;
using Platform.Core;

namespace Platform.Api.Auth;

public sealed class AgentBearerAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    JwksCache jwksCache,
    RegisteredClientNameRegistry clientNameRegistry,
    IIdentityService identityService,
    IQuotaService quotaService,
    IOptions<AuthOptions> auth,
    IProblemDetailsService problemDetailsService) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "AgentBearer";
    public const string AuthenticatedAgentItemKey = "AuthenticatedAgent";
    private static readonly string[] AllowedAlgorithms = [SecurityAlgorithms.RsaSha256, SecurityAlgorithms.EcdsaSha256];

    private readonly JwksCache _jwksCache = jwksCache;
    private readonly RegisteredClientNameRegistry _clientNameRegistry = clientNameRegistry;
    private readonly IIdentityService _identityService = identityService;
    private readonly IQuotaService _quotaService = quotaService;
    private readonly AuthOptions _auth = auth.Value;
    private readonly IProblemDetailsService _problemDetailsService = problemDetailsService;
    private readonly JsonWebTokenHandler _tokenHandler = new();

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var authHeader = Request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(authHeader))
        {
            return AuthenticateResult.NoResult();
        }

        string scheme;
        string rawToken;
        if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            scheme = "Bearer";
            rawToken = authHeader["Bearer ".Length..].Trim();
        }
        else if (authHeader.StartsWith("DPoP ", StringComparison.OrdinalIgnoreCase))
        {
            scheme = "DPoP";
            rawToken = authHeader["DPoP ".Length..].Trim();
        }
        else
        {
            return AuthenticateResult.NoResult();
        }

        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return AuthenticateResult.Fail("Empty access token.");
        }

        JsonWebKeySet jwks;
        try
        {
            (jwks, _, _, _) = await _jwksCache.GetDiscoveryAndKeysAsync(false, Context.RequestAborted);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to retrieve Keycloak JWKS.");
            return AuthenticateResult.Fail("Token authority unavailable.");
        }

        var validationParams = BuildValidationParameters(jwks);
        var result = await _tokenHandler.ValidateTokenAsync(rawToken, validationParams);

        // Retry once with forced JWKS refresh if key rotation occurred
        if (!result.IsValid && result.Exception is SecurityTokenSignatureKeyNotFoundException)
        {
            (jwks, _, _, _) = await _jwksCache.GetDiscoveryAndKeysAsync(true, Context.RequestAborted);
            result = await _tokenHandler.ValidateTokenAsync(rawToken, BuildValidationParameters(jwks));
        }

        if (!result.IsValid || result.SecurityToken is not JsonWebToken jwt)
        {
            return AuthenticateResult.Fail(result.Exception?.Message ?? "Invalid access token.");
        }

        var issuer = jwt.Issuer;
        var subject = jwt.Subject;
        if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(subject))
        {
            return AuthenticateResult.Fail("Token missing issuer or subject.");
        }

        // Enforce DPoP proof if DPoP scheme is used OR if token contains cnf.jkt binding
        var cnfJkt = ExtractCnfJkt(jwt);
        var dpopHeader = Request.Headers["DPoP"].ToString();
        if (string.Equals(scheme, "DPoP", StringComparison.Ordinal) || !string.IsNullOrEmpty(cnfJkt))
        {
            if (!_auth.EnableDPoP)
            {
                return AuthenticateResult.Fail("DPoP authentication is disabled.");
            }

            if (string.IsNullOrWhiteSpace(dpopHeader))
            {
                return AuthenticateResult.Fail("DPoP proof header is required.");
            }

            var (IsValid, Error) = await ValidateDPoPProofAsync(dpopHeader, rawToken, cnfJkt, Context.RequestAborted);
            if (!IsValid)
            {
                return AuthenticateResult.Fail(Error!);
            }
        }

        var scopeText = jwt.TryGetClaim("scope", out var scopeClaim) ? scopeClaim.Value : string.Empty;
        var scopes = new HashSet<string>(
            scopeText.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.Ordinal);

        var clientIdClaim = jwt.TryGetClaim("client_id", out var cid) ? cid.Value
            : jwt.TryGetClaim("azp", out var azp) ? azp.Value
            : null;
        var preferredName = _clientNameRegistry.TryGetClientName(clientIdClaim, out var registeredName)
            ? registeredName
            : clientIdClaim;

        var agentResult = await _identityService.ResolveOrProvisionAgentAsync(
            issuer, subject, preferredName, scopes, Context.RequestAborted);

        if (!agentResult.IsSuccess)
        {
            return AuthenticateResult.Fail(agentResult.Error!.Detail);
        }

        var agent = agentResult.Value!;
        if (!string.Equals(agent.Status, "active", StringComparison.Ordinal))
        {
            Context.Items["SuspendedAgentError"] = true;
            return AuthenticateResult.Fail("Agent account is suspended.");
        }

        Context.Items[AuthenticatedAgentItemKey] = agent;

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, agent.AgentId.ToString()),
            new("agent_id", agent.AgentId.ToString()),
            new("iss", agent.Issuer),
            new("sub", agent.Subject),
            new(ClaimTypes.Name, agent.DisplayName)
        };
        foreach (var s in scopes)
        {
            claims.Add(new Claim("scope", s));
        }

        var identity = new ClaimsIdentity(claims, SchemeName);
        var principal = new ClaimsPrincipal(identity);
        return AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var metadataUrl = $"{_auth.PublicBaseUrl.TrimEnd('/')}/.well-known/oauth-protected-resource";
        Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{metadataUrl}\", scope=\"agent:read agent:write\"";

        if (Context.Items.ContainsKey("SuspendedAgentError"))
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            await _problemDetailsService.WriteAsync(new ProblemDetailsContext
            {
                HttpContext = Context,
                ProblemDetails = new ProblemDetails
                {
                    Type = "https://ewe-watch.invalid/errors/agent-suspended",
                    Title = "Agent suspended",
                    Status = StatusCodes.Status403Forbidden,
                    Detail = "This agent identity has been suspended by an operator.",
                    Instance = Request.Path
                }
            });
            return;
        }

        Response.StatusCode = StatusCodes.Status401Unauthorized;
        await _problemDetailsService.WriteAsync(new ProblemDetailsContext
        {
            HttpContext = Context,
            ProblemDetails = new ProblemDetails
            {
                Type = "https://ewe-watch.invalid/errors/unauthorized",
                Title = "Authentication required",
                Status = StatusCodes.Status401Unauthorized,
                Detail = "Valid OAuth 2.0 Bearer (or DPoP) access token with audience 'ewe-watch-api' is required.",
                Instance = Request.Path
            }
        });
    }

    protected override async Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        await _problemDetailsService.WriteAsync(new ProblemDetailsContext
        {
            HttpContext = Context,
            ProblemDetails = new ProblemDetails
            {
                Type = "https://ewe-watch.invalid/errors/forbidden",
                Title = "Insufficient scope",
                Status = StatusCodes.Status403Forbidden,
                Detail = "Required scope was not granted for this endpoint.",
                Instance = Request.Path
            }
        });
    }

    private TokenValidationParameters BuildValidationParameters(JsonWebKeySet jwks) => new()
    {
        ValidateIssuerSigningKey = true,
        IssuerSigningKeys = jwks.GetSigningKeys(),
        ValidateIssuer = true,
        ValidIssuer = _auth.Issuer,
        ValidateAudience = true,
        ValidAudience = _auth.AgentAudience,
        ValidateLifetime = true,
        ClockSkew = TimeSpan.FromSeconds(30),
        ValidAlgorithms = AllowedAlgorithms
    };

    private static string? ExtractCnfJkt(JsonWebToken jwt)
    {
        if (!jwt.TryGetClaim("cnf", out var cnfClaim) || string.IsNullOrWhiteSpace(cnfClaim.Value))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(cnfClaim.Value);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("jkt", out var jktProp))
            {
                return jktProp.GetString();
            }
        }
        catch
        {
            // Ignore malformed cnf claim
        }
        return null;
    }

    private async Task<(bool IsValid, string? Error)> ValidateDPoPProofAsync(
        string dpopJwtString, string accessToken, string? expectedJkt, CancellationToken ct)
    {
        JsonWebToken proof;
        try
        {
            proof = _tokenHandler.ReadJsonWebToken(dpopJwtString);
        }
        catch
        {
            return (false, "Malformed DPoP proof JWT.");
        }

        if (!string.Equals(proof.Typ, "dpop+jwt", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "DPoP proof typ header must be 'dpop+jwt'.");
        }

        if (proof.Alg is not (SecurityAlgorithms.EcdsaSha256 or SecurityAlgorithms.RsaSha256))
        {
            return (false, "DPoP proof alg must be ES256 or RS256.");
        }

        if (!proof.TryGetHeaderValue<string>("jwk", out var jwkJson) &&
            !TryExtractHeaderJwkRaw(dpopJwtString, out jwkJson))
        {
            return (false, "DPoP proof header missing embedded jwk.");
        }

        JsonWebKey jwk;
        try
        {
            jwk = new JsonWebKey(jwkJson);
        }
        catch
        {
            return (false, "Invalid DPoP jwk header.");
        }

        var thumbprint = Base64UrlEncoder.Encode(jwk.ComputeJwkThumbprint());
        if (!string.IsNullOrEmpty(expectedJkt) && !string.Equals(thumbprint, expectedJkt, StringComparison.Ordinal))
        {
            return (false, "DPoP key thumbprint does not match token cnf.jkt binding.");
        }

        var proofValidation = await _tokenHandler.ValidateTokenAsync(dpopJwtString, new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = jwk,
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateLifetime = false,
            ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256, SecurityAlgorithms.RsaSha256]
        });

        if (!proofValidation.IsValid)
        {
            return (false, "DPoP proof signature verification failed.");
        }

        if (!proof.TryGetClaim("htm", out var htm) ||
            !string.Equals(htm.Value, Request.Method, StringComparison.OrdinalIgnoreCase))
        {
            return (false, "DPoP htm claim does not match HTTP method.");
        }

        var expectedUri = $"{Request.Scheme}://{Request.Host}{Request.PathBase}{Request.Path}";
        if (!proof.TryGetClaim("htu", out var htu) || !UriMatchesHtu(htu.Value, expectedUri))
        {
            return (false, "DPoP htu claim does not match request URI.");
        }

        if (!proof.TryGetClaim("iat", out var iatClaim) || !long.TryParse(iatClaim.Value, out var iatSec))
        {
            return (false, "DPoP iat claim missing or invalid.");
        }

        var iatTime = DateTimeOffset.FromUnixTimeSeconds(iatSec);
        var now = DateTimeOffset.UtcNow;
        if (iatTime < now.AddSeconds(-60) || iatTime > now.AddSeconds(60))
        {
            return (false, "DPoP proof iat outside allowed freshness window.");
        }

        var expectedAth = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(accessToken)));
        if (!proof.TryGetClaim("ath", out var athClaim) ||
            !string.Equals(athClaim.Value, expectedAth, StringComparison.Ordinal))
        {
            return (false, "DPoP ath claim does not match access token hash.");
        }

        if (!proof.TryGetClaim("jti", out var jtiClaim) || string.IsNullOrWhiteSpace(jtiClaim.Value))
        {
            return (false, "DPoP jti claim is required.");
        }

        var jtiHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{thumbprint}:{jtiClaim.Value}")));
        if (!await _quotaService.TryRecordDPoPJtiAsync(jtiHash, now.AddMinutes(5), ct))
        {
            return (false, "DPoP proof replay detected (jti already used).");
        }

        return (true, null);
    }

    private static bool TryExtractHeaderJwkRaw(string jwt, out string jwkJson)
    {
        jwkJson = string.Empty;
        var dot = jwt.IndexOf('.');
        if (dot <= 0) return false;
        try
        {
            var headerBytes = Base64UrlEncoder.DecodeBytes(jwt[..dot]);
            using var doc = JsonDocument.Parse(headerBytes);
            if (doc.RootElement.TryGetProperty("jwk", out var jwkProp) && jwkProp.ValueKind == JsonValueKind.Object)
            {
                jwkJson = jwkProp.GetRawText();
                return true;
            }
        }
        catch
        {
            return false;
        }
        return false;
    }

    private static bool UriMatchesHtu(string htu, string expectedUri)
    {
        if (!Uri.TryCreate(htu, UriKind.Absolute, out var a) ||
            !Uri.TryCreate(expectedUri, UriKind.Absolute, out var b))
        {
            return false;
        }

        return string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
               && string.Equals(a.Authority, b.Authority, StringComparison.OrdinalIgnoreCase)
               && string.Equals(a.AbsolutePath, b.AbsolutePath, StringComparison.Ordinal);
    }
}

public static class AgentHttpContextExtensions
{
    public static AuthenticatedAgent? TryGetAuthenticatedAgent(this HttpContext http) =>
        http.Items.TryGetValue(AgentBearerAuthenticationHandler.AuthenticatedAgentItemKey, out var obj) &&
        obj is AuthenticatedAgent agent
            ? agent
            : null;

    public static AuthenticatedAgent GetAuthenticatedAgent(this HttpContext http) =>
        http.TryGetAuthenticatedAgent()
        ?? throw new InvalidOperationException("Authenticated agent was not resolved by AgentBearerAuthenticationHandler.");
}
