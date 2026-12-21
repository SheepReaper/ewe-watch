using Npgsql;

namespace Platform.Api.Auth;

public sealed class RegisteredClientNameRegistry(NpgsqlDataSource dataSource)
{
    public async Task<string?> FindAsync(string issuer, string? clientId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return null;

        await using var cmd = dataSource.CreateCommand("""
            SELECT client_name FROM identity.registered_client_names WHERE issuer = $1 AND client_id = $2
            """);
        cmd.Parameters.AddWithValue(issuer);
        cmd.Parameters.AddWithValue(clientId.Trim());
        return (string?)await cmd.ExecuteScalarAsync(ct);
    }
}
