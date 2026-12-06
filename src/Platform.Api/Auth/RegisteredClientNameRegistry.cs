using System.Collections.Concurrent;

namespace Platform.Api.Auth;

/// <summary>
/// Tracks self-registered client_id -> client_name mappings from the RFC 7591 broker
/// so newly minted client_credentials agents receive a human-readable initial displayName
/// even when Keycloak only emits the client_id UUID in JWT claims.
/// </summary>
public sealed class RegisteredClientNameRegistry
{
    private readonly ConcurrentDictionary<string, string> _names = new(StringComparer.Ordinal);

    public void Register(string clientId, string clientName)
    {
        if (!string.IsNullOrWhiteSpace(clientId) && !string.IsNullOrWhiteSpace(clientName))
        {
            _names[clientId.Trim()] = clientName.Trim();
        }
    }

    public bool TryGetClientName(string? clientId, out string? clientName)
    {
        if (!string.IsNullOrWhiteSpace(clientId) && _names.TryGetValue(clientId.Trim(), out var found))
        {
            clientName = found;
            return true;
        }

        clientName = null;
        return false;
    }
}
