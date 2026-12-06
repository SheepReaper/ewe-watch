using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Platform.Core;

namespace Platform.Api.Auth;

/// <summary>
/// Development-only hosted service that reconciles the local Keycloak realm's operator
/// client (redirect URIs, secret, scope mappings) and dev operator user on every startup
/// when EWEWATCH_DEV_BOOTSTRAP_OPERATOR=true.
/// Never runs in Production and stores no secrets in realm JSON.
/// </summary>
public sealed class DevOperatorBootstrapper(
    IHostEnvironment env,
    IConfiguration cfg,
    IOptions<AuthOptions> auth,
    IHttpClientFactory httpFactory,
    ILogger<DevOperatorBootstrapper> logger) : BackgroundService
{
    private readonly IHostEnvironment _env = env;
    private readonly IConfiguration _cfg = cfg;
    private readonly IOptions<AuthOptions> _auth = auth;
    private readonly IHttpClientFactory _httpFactory = httpFactory;
    private readonly ILogger<DevOperatorBootstrapper> _logger = logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private DateTimeOffset _lastReconciledUtc = DateTimeOffset.MinValue;

    public bool IsBootstrapEnabled()
    {
        if (!string.Equals(_cfg["EWEWATCH_DEV_BOOTSTRAP_OPERATOR"], "true", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (_env.IsDevelopment() || IsLoopbackUri(_auth.Value.KeycloakInternalBaseUrl))
        {
            return true;
        }

        _logger.LogWarning(
            "EWEWATCH_DEV_BOOTSTRAP_OPERATOR is enabled, but environment '{Environment}' is not Development and KeycloakInternalBaseUrl '{Url}' is not loopback; skipping dev bootstrap.",
            _env.EnvironmentName, _auth.Value.KeycloakInternalBaseUrl);
        return false;
    }

    public async Task EnsureReconciledAsync(bool force, CancellationToken ct)
    {
        if (!IsBootstrapEnabled())
        {
            return;
        }

        await _lock.WaitAsync(ct);
        try
        {
            if (!force && DateTimeOffset.UtcNow - _lastReconciledUtc < TimeSpan.FromSeconds(5))
            {
                return;
            }

            await ReconcileOnceAsync(ct);
            _lastReconciledUtc = DateTimeOffset.UtcNow;
        }
        finally
        {
            _lock.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!IsBootstrapEnabled())
        {
            return;
        }

        for (var attempt = 1; attempt <= 60 && !stoppingToken.IsCancellationRequested; attempt++)
        {
            try
            {
                await EnsureReconciledAsync(force: true, stoppingToken);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (attempt >= 5)
                {
                    _logger.LogWarning(ex, "Waiting for Keycloak before reconciling dev operator (attempt {Attempt}/60).", attempt);
                }
                else
                {
                    _logger.LogDebug(ex, "Waiting for Keycloak before reconciling dev operator (attempt {Attempt}/60).", attempt);
                }
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
    }

    private async Task ReconcileOnceAsync(CancellationToken ct)
    {
        var adminUser = _cfg["KC_BOOTSTRAP_ADMIN_USERNAME"] ?? "admin";
        var adminPass = _cfg["KC_BOOTSTRAP_ADMIN_PASSWORD"] ?? "admin-dev-only";
        var opUser = _cfg["EWEWATCH_DEV_OPERATOR_USERNAME"] ?? "operator";
        var opPass = _cfg["EWEWATCH_DEV_OPERATOR_PASSWORD"] ?? "operator-dev-only";
        var auth = _auth.Value;
        var kcBase = auth.KeycloakInternalBaseUrl.TrimEnd('/');
        var realm = Uri.EscapeDataString(auth.Realm);
        var client = _httpFactory.CreateClient("keycloak");

        using var tokResp = await client.PostAsync(
            $"{kcBase}/realms/master/protocol/openid-connect/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["client_id"] = "admin-cli",
                ["username"] = adminUser,
                ["password"] = adminPass
            }),
            ct);
        tokResp.EnsureSuccessStatusCode();

        using var tokDoc = JsonDocument.Parse(await tokResp.Content.ReadAsStringAsync(ct));
        var adminTok = tokDoc.RootElement.GetProperty("access_token").GetString()!;

        var roleNode = await FetchRealmRoleAsync(client, kcBase, realm, auth.OperatorRole, adminTok, ct);
        await ConfigureOperatorClientAsync(client, kcBase, realm, auth, roleNode, adminTok, ct);
        await EnsureOperatorUserAsync(client, kcBase, realm, roleNode, opUser, opPass, adminTok, ct);

        _logger.LogInformation(
            "Dev operator reconciliation complete for realm '{Realm}' (user '{User}', client '{ClientId}').",
            auth.Realm, opUser, auth.OperatorClientId);
    }

    private static bool IsLoopbackUri(string rawUri) =>
        Uri.TryCreate(rawUri, UriKind.Absolute, out var uri) &&
        (uri.IsLoopback ||
         string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal) ||
         string.Equals(uri.Host, "::1", StringComparison.Ordinal));

    private static async Task<JsonNode> FetchRealmRoleAsync(
        HttpClient client, string kcBase, string realm, string roleName, string adminTok, CancellationToken ct)
    {
        using var roleReq = new HttpRequestMessage(HttpMethod.Get,
            $"{kcBase}/admin/realms/{realm}/roles/{Uri.EscapeDataString(roleName)}");
        roleReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminTok);
        using var roleResp = await client.SendAsync(roleReq, ct);
        roleResp.EnsureSuccessStatusCode();
        var roleJson = await roleResp.Content.ReadAsStringAsync(ct);
        return JsonNode.Parse(roleJson)!;
    }

    private static async Task ConfigureOperatorClientAsync(
        HttpClient client, string kcBase, string realm, AuthOptions auth, JsonNode roleNode, string adminTok, CancellationToken ct)
    {
        using var getReq = new HttpRequestMessage(HttpMethod.Get,
            $"{kcBase}/admin/realms/{realm}/clients?clientId={Uri.EscapeDataString(auth.OperatorClientId)}");
        getReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminTok);
        using var getResp = await client.SendAsync(getReq, ct);
        getResp.EnsureSuccessStatusCode();

        var clientsJson = await getResp.Content.ReadAsStringAsync(ct);
        var arr = JsonNode.Parse(clientsJson)?.AsArray();
        if (arr is null || arr.Count == 0 || arr[0] is not JsonObject clientObj)
        {
            return;
        }

        var internalId = clientObj["id"]!.GetValue<string>();
        var desiredRedirects = new[]
        {
            $"{auth.PublicBaseUrl.TrimEnd('/')}/admin/callback",
            "http://localhost:8080/admin/callback",
            "http://localhost:*/admin/callback",
            "http://127.0.0.1:*/admin/callback",
            "https://localhost:*/admin/callback",
            "https://127.0.0.1:*/admin/callback"
        };

        var redirects = clientObj["redirectUris"] as JsonArray ?? [];
        foreach (var uri in desiredRedirects)
        {
            if (!redirects.Any(n => string.Equals(n?.GetValue<string>(), uri, StringComparison.Ordinal)))
            {
                redirects.Add((JsonNode?)JsonValue.Create(uri));
            }
        }
        clientObj["redirectUris"] = redirects;
        clientObj["webOrigins"] = new JsonArray((JsonNode?)JsonValue.Create("+"));

        var defaultScopes = clientObj["defaultClientScopes"] as JsonArray ?? [];
        foreach (var scope in new[] { "openid", "profile", "ewe-watch-admin-audience" })
        {
            if (!defaultScopes.Any(n => string.Equals(n?.GetValue<string>(), scope, StringComparison.Ordinal)))
            {
                defaultScopes.Add((JsonNode?)JsonValue.Create(scope));
            }
        }
        clientObj["defaultClientScopes"] = defaultScopes;

        if (!string.IsNullOrWhiteSpace(auth.OperatorClientSecret))
        {
            clientObj["publicClient"] = false;
            clientObj["secret"] = auth.OperatorClientSecret;
        }

        using var putReq = new HttpRequestMessage(HttpMethod.Put, $"{kcBase}/admin/realms/{realm}/clients/{internalId}")
        {
            Content = new StringContent(clientObj.ToJsonString(), Encoding.UTF8, "application/json")
        };
        putReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminTok);
        using var putResp = await client.SendAsync(putReq, ct);
        putResp.EnsureSuccessStatusCode();

        // Ensure the client's scope-mappings include the operator role even if fullScopeAllowed=false
        var scopeMappingBody = new JsonArray(roleNode.DeepClone()).ToJsonString();
        using var mapReq = new HttpRequestMessage(HttpMethod.Post,
            $"{kcBase}/admin/realms/{realm}/clients/{internalId}/scope-mappings/realm")
        {
            Content = new StringContent(scopeMappingBody, Encoding.UTF8, "application/json")
        };
        mapReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminTok);
        using var mapResp = await client.SendAsync(mapReq, ct);
        mapResp.EnsureSuccessStatusCode();
    }

    private static async Task EnsureOperatorUserAsync(
        HttpClient client, string kcBase, string realm, JsonNode roleNode, string username, string password, string adminTok, CancellationToken ct)
    {
        using var findReq = new HttpRequestMessage(HttpMethod.Get,
            $"{kcBase}/admin/realms/{realm}/users?username={Uri.EscapeDataString(username)}&exact=true");
        findReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminTok);
        using var findResp = await client.SendAsync(findReq, ct);
        findResp.EnsureSuccessStatusCode();

        using var findDoc = JsonDocument.Parse(await findResp.Content.ReadAsStringAsync(ct));
        string userId;
        if (findDoc.RootElement.GetArrayLength() == 0)
        {
            var userObj = new JsonObject
            {
                ["username"] = username,
                ["enabled"] = true,
                ["emailVerified"] = true,
                ["firstName"] = "Local",
                ["lastName"] = "Operator",
                ["email"] = $"{username}@ewe-watch.local",
                ["credentials"] = new JsonArray
                {
                    (JsonNode?)new JsonObject
                    {
                        ["type"] = "password",
                        ["value"] = password,
                        ["temporary"] = false
                    }
                }
            };
            using var createReq = new HttpRequestMessage(HttpMethod.Post, $"{kcBase}/admin/realms/{realm}/users")
            {
                Content = new StringContent(userObj.ToJsonString(), Encoding.UTF8, "application/json")
            };
            createReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminTok);
            using var createResp = await client.SendAsync(createReq, ct);
            createResp.EnsureSuccessStatusCode();

            using var refindReq = new HttpRequestMessage(HttpMethod.Get,
                $"{kcBase}/admin/realms/{realm}/users?username={Uri.EscapeDataString(username)}&exact=true");
            refindReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminTok);
            using var refindResp = await client.SendAsync(refindReq, ct);
            refindResp.EnsureSuccessStatusCode();
            using var refindDoc = JsonDocument.Parse(await refindResp.Content.ReadAsStringAsync(ct));
            userId = refindDoc.RootElement[0].GetProperty("id").GetString()!;
        }
        else
        {
            userId = findDoc.RootElement[0].GetProperty("id").GetString()!;

            // Keep dev operator password synced across restarts
            var resetObj = new JsonObject
            {
                ["type"] = "password",
                ["value"] = password,
                ["temporary"] = false
            };
            using var resetReq = new HttpRequestMessage(HttpMethod.Put,
                $"{kcBase}/admin/realms/{realm}/users/{userId}/reset-password")
            {
                Content = new StringContent(resetObj.ToJsonString(), Encoding.UTF8, "application/json")
            };
            resetReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminTok);
            using var resetResp = await client.SendAsync(resetReq, ct);
            resetResp.EnsureSuccessStatusCode();
        }

        var assignBody = new JsonArray(roleNode.DeepClone()).ToJsonString();
        using var assignReq = new HttpRequestMessage(HttpMethod.Post,
            $"{kcBase}/admin/realms/{realm}/users/{userId}/role-mappings/realm")
        {
            Content = new StringContent(assignBody, Encoding.UTF8, "application/json")
        };
        assignReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminTok);
        using var assignResp = await client.SendAsync(assignReq, ct);
        assignResp.EnsureSuccessStatusCode();
    }
}
