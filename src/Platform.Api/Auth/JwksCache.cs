using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Platform.Core;

namespace Platform.Api.Auth;

public sealed class JwksCache(IHttpClientFactory httpClientFactory, IOptions<AuthOptions> auth)
{
    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory;
    private readonly AuthOptions _auth = auth.Value;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private JsonWebKeySet? _cachedKeys;
    private DateTimeOffset _expiresAt = DateTimeOffset.MinValue;
    private string? _cachedTokenEndpoint;
    private string? _cachedAuthorizationEndpoint;
    private string? _cachedRegistrationEndpoint;

    public async Task<(JsonWebKeySet Keys, string TokenEndpoint, string AuthorizationEndpoint, string RegistrationEndpoint)> GetDiscoveryAndKeysAsync(
        bool forceRefresh, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (!forceRefresh && _cachedKeys is not null && now < _expiresAt &&
            _cachedTokenEndpoint is not null && _cachedAuthorizationEndpoint is not null && _cachedRegistrationEndpoint is not null)
        {
            return (_cachedKeys, _cachedTokenEndpoint, _cachedAuthorizationEndpoint, _cachedRegistrationEndpoint);
        }

        await _refreshLock.WaitAsync(ct);
        try
        {
            now = DateTimeOffset.UtcNow;
            if (!forceRefresh && _cachedKeys is not null && now < _expiresAt &&
                _cachedTokenEndpoint is not null && _cachedAuthorizationEndpoint is not null && _cachedRegistrationEndpoint is not null)
            {
                return (_cachedKeys, _cachedTokenEndpoint, _cachedAuthorizationEndpoint, _cachedRegistrationEndpoint);
            }

            var internalBase = _auth.KeycloakInternalBaseUrl.TrimEnd('/');
            var realm = Uri.EscapeDataString(_auth.Realm);
            var discoveryUrl = $"{internalBase}/realms/{realm}/.well-known/openid-configuration";

            var client = _httpClientFactory.CreateClient("keycloak");
            using var discResp = await client.GetAsync(discoveryUrl, ct);
            discResp.EnsureSuccessStatusCode();
            var discJson = await discResp.Content.ReadAsStringAsync(ct);

            using var discDoc = JsonDocument.Parse(discJson);
            var root = discDoc.RootElement;
            var jwksUri = root.GetProperty("jwks_uri").GetString()!;
            var tokenEp = root.GetProperty("token_endpoint").GetString()!;
            var authEp = root.GetProperty("authorization_endpoint").GetString()!;
            var regEp = root.TryGetProperty("registration_endpoint", out var regProp) && regProp.GetString() is { Length: > 0 } r
                ? r
                : $"{internalBase}/realms/{realm}/clients-registrations/openid-connect";

            // Rewrite JWKS URI to internal Keycloak host if discovery returned public issuer host
            var fetchJwksUri = RewriteToInternalIfNeeded(jwksUri, internalBase, realm);
            using var jwksResp = await client.GetAsync(fetchJwksUri, ct);
            jwksResp.EnsureSuccessStatusCode();
            var jwksJson = await jwksResp.Content.ReadAsStringAsync(ct);

            _cachedKeys = new JsonWebKeySet(jwksJson);
            _cachedTokenEndpoint = RewriteToInternalIfNeeded(tokenEp, internalBase, realm);
            // Browser-facing authorization URL must always use the configured public issuer
            _cachedAuthorizationEndpoint = $"{_auth.Issuer.TrimEnd('/')}/protocol/openid-connect/auth";
            _cachedRegistrationEndpoint = RewriteToInternalIfNeeded(regEp, internalBase, realm);
            _expiresAt = now.AddMinutes(Math.Clamp(_auth.JwksCacheMinutes, 1, 60));

            return (_cachedKeys, _cachedTokenEndpoint, _cachedAuthorizationEndpoint, _cachedRegistrationEndpoint);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private static string RewriteToInternalIfNeeded(string endpointUrl, string internalBase, string realm)
    {
        var marker = $"/realms/{realm}/";
        var idx = endpointUrl.IndexOf(marker, StringComparison.Ordinal);
        if (idx >= 0)
        {
            return $"{internalBase}{endpointUrl[idx..]}";
        }
        return endpointUrl;
    }
}
