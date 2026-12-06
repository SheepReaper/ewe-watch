using System.Buffers.Text;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Platform.Contracts;

public sealed record HealthPayload(string Status, string Service, int? SchemaVersion = null);

public sealed record LinkDto(
    [property: Description("Target URI or relative path for the linked resource.")] string Href,
    [property: Description("Link relation name (e.g. self, mission, nodes, messages).")] string Rel,
    [property: Description("HTTP method expected for the link target.")] string Method = "GET");

public sealed record PagedResponse<T>(
    [property: Description("Current page of items.")] IReadOnlyList<T> Items,
    [property: Description("Opaque cursor to pass as the cursor query parameter for the next page, or null when exhausted.")] string? NextCursor,
    [property: Description("True when additional items remain beyond this page.")] bool HasMore,
    [property: Description("Hypermedia navigation links.")] IReadOnlyList<LinkDto> Links);

public sealed record OAuthProtectedResourceMetadata(
    [property: JsonPropertyName("resource")] string Resource,
    [property: JsonPropertyName("authorization_servers")] IReadOnlyList<string> AuthorizationServers,
    [property: JsonPropertyName("scopes_supported")] IReadOnlyList<string> ScopesSupported,
    [property: JsonPropertyName("bearer_methods_supported")] IReadOnlyList<string> BearerMethodsSupported,
    [property: JsonPropertyName("dpop_signing_alg_values_supported")] IReadOnlyList<string> DpopSigningAlgValuesSupported,
    [property: JsonPropertyName("resource_documentation")] string ResourceDocumentation);

public sealed record AgentAuthAnonymousConfig(
    [property: JsonPropertyName("credential_types_supported")] IReadOnlyList<string> CredentialTypesSupported);

public sealed record AgentAuthMetadata(
    [property: JsonPropertyName("skill")] string Skill,
    [property: JsonPropertyName("register_uri")] string RegisterUri,
    [property: JsonPropertyName("identity_types_supported")] IReadOnlyList<string> IdentityTypesSupported,
    [property: JsonPropertyName("anonymous")] AgentAuthAnonymousConfig Anonymous);

public sealed record OAuthAuthorizationServerMetadata(
    [property: JsonPropertyName("issuer")] string Issuer,
    [property: JsonPropertyName("token_endpoint")] string TokenEndpoint,
    [property: JsonPropertyName("registration_endpoint")] string RegistrationEndpoint,
    [property: JsonPropertyName("jwks_uri")] string JwksUri,
    [property: JsonPropertyName("scopes_supported")] IReadOnlyList<string> ScopesSupported,
    [property: JsonPropertyName("grant_types_supported")] IReadOnlyList<string> GrantTypesSupported,
    [property: JsonPropertyName("token_endpoint_auth_methods_supported")] IReadOnlyList<string> TokenEndpointAuthMethodsSupported,
    [property: JsonPropertyName("token_endpoint_auth_signing_alg_values_supported")] IReadOnlyList<string> TokenEndpointAuthSigningAlgValuesSupported,
    [property: JsonPropertyName("dpop_signing_alg_values_supported")] IReadOnlyList<string> DpopSigningAlgValuesSupported,
    [property: JsonPropertyName("agent_auth")] AgentAuthMetadata? AgentAuth = null);

public sealed record AgentRegistrationRequest(
    [property: JsonPropertyName("client_name"), Required, StringLength(128, MinimumLength = 1), Description("Human-readable display name for the autonomous agent client.")] string ClientName,
    [property: JsonPropertyName("token_endpoint_auth_method"), OpenApiAllowedValues("client_secret_basic", "client_secret_post", "private_key_jwt"), Description("OAuth 2.0 token endpoint client authentication method.")] string? TokenEndpointAuthMethod = "client_secret_basic",
    [property: JsonPropertyName("jwks"), Description("Inline JSON Web Key Set containing public signing keys when using private_key_jwt.")] JsonElement? Jwks = null,
    [property: JsonPropertyName("jwks_uri"), StringLength(2048), PublicHttpUri, Description("Public HTTP(S) URI hosting the client's JSON Web Key Set when using private_key_jwt.")] string? JwksUri = null,
    [property: JsonPropertyName("scope"), Description("Space-delimited OAuth scopes requested for client_credentials grants (restricted to agent:read and agent:write).")] string? Scope = "agent:read agent:write");

public sealed record AgentRegistrationResponse(
    [property: JsonPropertyName("client_id"), Description("Issued OAuth 2.0 client identifier.")] string ClientId,
    [property: JsonPropertyName("client_secret"), Description("Issued client secret for secret-based auth methods; omitted for private_key_jwt.")] string? ClientSecret,
    [property: JsonPropertyName("client_name"), Description("Registered client display name.")] string ClientName,
    [property: JsonPropertyName("token_endpoint_auth_method"), Description("Negotiated token endpoint authentication method.")] string TokenEndpointAuthMethod,
    [property: JsonPropertyName("grant_types"), Description("Granted OAuth 2.0 grant types (client_credentials only).")] IReadOnlyList<string> GrantTypes,
    [property: JsonPropertyName("scope"), Description("Granted space-delimited OAuth scopes.")] string Scope,
    [property: JsonPropertyName("registration_client_uri"), DataType(DataType.Url), Description("RFC 7592 client configuration endpoint URI if issued by the identity provider.")] string? RegistrationClientUri = null,
    [property: JsonPropertyName("token_endpoint"), DataType(DataType.Url), Description("OAuth 2.0 token endpoint URL for obtaining access tokens.")] string? TokenEndpoint = null);

public sealed record ApiCatalogLinkItem(
    [property: JsonPropertyName("href")] string Href,
    [property: JsonPropertyName("type")] string? Type = null);

public sealed record ApiCatalogEntry(
    [property: JsonPropertyName("anchor")] string Anchor,
    [property: JsonPropertyName("service-desc")] IReadOnlyList<ApiCatalogLinkItem>? ServiceDesc = null,
    [property: JsonPropertyName("service-doc")] IReadOnlyList<ApiCatalogLinkItem>? ServiceDoc = null,
    [property: JsonPropertyName("status")] IReadOnlyList<ApiCatalogLinkItem>? Status = null,
    [property: JsonPropertyName("describedby")] IReadOnlyList<ApiCatalogLinkItem>? DescribedBy = null);

public sealed record ApiCatalogDocument(
    [property: JsonPropertyName("linkset")] IReadOnlyList<ApiCatalogEntry> Linkset);

public sealed record McpServerCardTransport(
    string Type,
    string Endpoint);

public sealed record McpServerCardAuth(
    string Type,
    string ProtectedResourceMetadata,
    string AuthorizationServerMetadata,
    string RegistrationEndpoint,
    IReadOnlyList<string> Scopes,
    IReadOnlyList<string> TokenEndpointAuthMethods);

public sealed record McpServerCardDocs(
    string LlmsTxt,
    string OpenApi,
    string Scalar);

public sealed record McpServerCardInfo(
    string Name,
    string Version,
    string Title);

public sealed record McpCapabilityDescriptor(
    bool? ListChanged = null);

public sealed record McpServerCardCapabilities(
    McpCapabilityDescriptor Tools,
    McpCapabilityDescriptor Resources,
    McpCapabilityDescriptor Prompts,
    McpCapabilityDescriptor Logging);

public sealed record McpServerCard(
    McpServerCardInfo ServerInfo,
    string Name,
    string Version,
    string Title,
    string Description,
    string ProtocolVersion,
    McpServerCardTransport Transport,
    McpServerCardAuth Authentication,
    McpServerCardDocs Documentation,
    McpServerCardCapabilities Capabilities);

public sealed record AgentSkillEntry(
    string Name,
    string Type,
    string Description,
    string Url,
    string Digest);

public sealed record AgentSkillsIndex(
    [property: JsonPropertyName("$schema")] string Schema,
    IReadOnlyList<AgentSkillEntry> Skills);

public sealed record ArdHostInfo(
    string DisplayName,
    string Identifier);

public sealed record ArdCatalogEntry(
    string Identifier,
    string DisplayName,
    string Type,
    string Url,
    IReadOnlyList<string> RepresentativeQueries);

public sealed record ArdCatalogDocument(
    string SpecVersion,
    ArdHostInfo Host,
    IReadOnlyList<ArdCatalogEntry> Entries);

public static class OpaqueCursor
{
    public static string EncodeTimestampId(DateTimeOffset timestamp, Guid id)
    {
        var raw = $"{timestamp.UtcDateTime.Ticks}:{id:N}";
        return Base64Url.EncodeToString(Encoding.UTF8.GetBytes(raw));
    }

    public static bool TryDecodeTimestampId(string? cursor, out DateTimeOffset timestamp, out Guid id)
    {
        timestamp = default;
        id = default;
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return false;
        }

        try
        {
            var bytes = Base64Url.DecodeFromChars(cursor);
            var text = Encoding.UTF8.GetString(bytes);
            var sep = text.IndexOf(':');
            if (sep <= 0)
            {
                return false;
            }

            if (!long.TryParse(text[..sep], out var ticks))
            {
                return false;
            }

            if (!Guid.TryParseExact(text[(sep + 1)..], "N", out id))
            {
                return false;
            }

            timestamp = new DateTimeOffset(ticks, TimeSpan.Zero);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string EncodeChangeSeq(long changeSeq)
    {
        var raw = $"seq:{changeSeq}";
        return Base64Url.EncodeToString(Encoding.UTF8.GetBytes(raw));
    }

    public static bool TryDecodeChangeSeq(string? cursor, out long changeSeq)
    {
        changeSeq = 0;
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return false;
        }

        try
        {
            var bytes = Base64Url.DecodeFromChars(cursor);
            var text = Encoding.UTF8.GetString(bytes);
            if (!text.StartsWith("seq:", StringComparison.Ordinal))
            {
                return false;
            }

            return long.TryParse(text[4..], out changeSeq) && changeSeq >= 0;
        }
        catch
        {
            return false;
        }
    }
}
