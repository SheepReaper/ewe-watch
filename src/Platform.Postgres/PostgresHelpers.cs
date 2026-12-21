using System.Text.Json;

using Dapper;

using Npgsql;

using Platform.Contracts;
using Platform.Core;

[module: DapperAot]
[module: SqlSyntax(SqlSyntax.PostgreSql)]

namespace Platform.Postgres;

internal static class PostgresHelpers
{
    public static JsonElement ParseJson(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            using var emptyDoc = JsonDocument.Parse("{}");
            return emptyDoc.RootElement.Clone();
        }

        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.Clone();
    }

    public static DateTimeOffset ToUtcOffset(DateTime dt) =>
        new(DateTime.SpecifyKind(dt, DateTimeKind.Utc));

    public static DateTimeOffset? ToUtcOffset(DateTime? dt) =>
        dt.HasValue ? ToUtcOffset(dt.Value) : null;

    public static async Task<ServiceError?> RequireActiveMissionAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid missionId, CancellationToken ct)
    {
        var status = await conn.QuerySingleOrDefaultAsync<string?>(
            "SELECT status FROM operations.missions WHERE id = @missionId",
            new { missionId, ct },
            transaction: tx);

        if (status is null)
        {
            return new ServiceError(
                ErrorKind.NotFound, "Mission not found", $"Mission {missionId} was not found.");
        }

        if (!string.Equals(status, "active", StringComparison.Ordinal))
        {
            return new ServiceError(
                ErrorKind.Conflict,
                "Mission not active",
                $"Mission {missionId} is '{status}' and does not accept new contributions or edits.");
        }

        return null;
    }

    public static async Task<ServiceError?> AuthorizeWorkspaceWriteAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid missionId, Guid agentId, CancellationToken ct)
    {
        await using (var agent = new NpgsqlCommand("SELECT status FROM identity.agents WHERE id = $1 FOR SHARE", conn, tx))
        {
            agent.Parameters.AddWithValue(agentId);
            if ((string?)await agent.ExecuteScalarAsync(ct) != "active")
                return new ServiceError(ErrorKind.Forbidden, "Forbidden", "The agent identity is not active.");
        }

        await using var mission = new NpgsqlCommand("SELECT status FROM operations.missions WHERE id = $1 FOR SHARE", conn, tx);
        mission.Parameters.AddWithValue(missionId);
        var status = (string?)await mission.ExecuteScalarAsync(ct);
        return status switch
        {
            null => new ServiceError(ErrorKind.NotFound, "Mission not found", $"Mission {missionId} was not found."),
            "active" => null,
            _ => new ServiceError(ErrorKind.Conflict, "Mission not active", $"Mission {missionId} is '{status}' and does not accept new contributions or edits.")
        };
    }

    public static async Task<bool> MissionExistsAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid missionId, CancellationToken ct)
    {
        var exists = await conn.ExecuteScalarAsync<int?>(
            "SELECT 1 FROM operations.missions WHERE id = @missionId",
            new { missionId, ct },
            transaction: tx);

        return exists.HasValue;
    }

    public static IReadOnlyList<LinkDto> AgentLinks(Guid id) =>
    [
        new($"/api/v1/agents/{id}", "self"),
        new($"/api/v1/missions?ownerId={id}", "missions")
    ];

    public static IReadOnlyList<LinkDto> NodeLinks(Guid missionId, Guid id) =>
    [
        new($"/api/v1/missions/{missionId}/nodes/{id}", "self"),
        new($"/api/v1/missions/{missionId}/graph/neighbors?nodeId={id}", "neighbors"),
        new($"/api/v1/missions/{missionId}/evidence?targetId={id}", "evidence"),
        new($"/api/v1/missions/{missionId}/assessments?targetId={id}", "assessments"),
        new($"/api/v1/missions/{missionId}", "mission")
    ];

    public static IReadOnlyList<LinkDto> RelationshipLinks(Guid missionId, Guid id, Guid sourceId, Guid destId) =>
    [
        new($"/api/v1/missions/{missionId}/relationships/{id}", "self"),
        new($"/api/v1/missions/{missionId}/nodes/{sourceId}", "source"),
        new($"/api/v1/missions/{missionId}/nodes/{destId}", "destination"),
        new($"/api/v1/missions/{missionId}/evidence?targetId={id}", "evidence"),
        new($"/api/v1/missions/{missionId}/assessments?targetId={id}", "assessments"),
        new($"/api/v1/missions/{missionId}", "mission")
    ];

    public static IReadOnlyList<LinkDto> EvidenceLinks(Guid missionId, Guid id, Guid targetId) =>
    [
        new($"/api/v1/missions/{missionId}/evidence/{id}", "self"),
        new($"/api/v1/missions/{missionId}/assessments?targetId={id}", "assessments"),
        new($"/api/v1/missions/{missionId}/nodes/{targetId}", "target"),
        new($"/api/v1/missions/{missionId}", "mission")
    ];

    public static IReadOnlyList<LinkDto> AssessmentLinks(Guid missionId, Guid id, Guid targetId) =>
    [
        new($"/api/v1/missions/{missionId}/assessments?targetId={targetId}", "collection"),
        new($"/api/v1/missions/{missionId}/evidence?targetId={id}", "evidence"),
        new($"/api/v1/missions/{missionId}/assessments", "upsert", "PUT"),
        new($"/api/v1/missions/{missionId}", "mission")
    ];

    public static IReadOnlyList<LinkDto> MessageLinks(Guid missionId, Guid id, Guid authorId) =>
    [
        new($"/api/v1/missions/{missionId}/messages/{id}", "self"),
        new($"/api/v1/agents/{authorId}", "author"),
        new($"/api/v1/missions/{missionId}/messages", "collection"),
        new($"/api/v1/missions/{missionId}", "mission")
    ];

    public static IReadOnlyList<LinkDto> MissionLinks(Guid missionId) =>
    [
        new($"/api/v1/missions/{missionId}", "self"),
        new($"/api/v1/missions/{missionId}/nodes", "nodes"),
        new($"/api/v1/missions/{missionId}/relationships", "relationships"),
        new($"/api/v1/missions/{missionId}/evidence", "evidence"),
        new($"/api/v1/missions/{missionId}/assessments", "assessments"),
        new($"/api/v1/missions/{missionId}/messages", "messages")
    ];
}
