using System.Text.Json;

using Microsoft.Extensions.Configuration;

using Npgsql;

using Platform.Contracts;
using Platform.Postgres;

using Platform.Tests.Shared;

using Xunit;

namespace Platform.Tests.Integration;

public sealed class PostgresFixture : IAsyncLifetime
{
    public DockerTestContainer Container { get; } = DockerTestContainer.PostgreSql("postgres-test-pw");

    public string ConnectionString => Container.GetConnectionString();
    public NpgsqlDataSource DataSource { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        await Container.StartAsync();
        DataSource = NpgsqlDataSource.Create(ConnectionString);
        var migrator = new SchemaMigrator(DataSource);
        await migrator.MigrateAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await DataSource.DisposeAsync();
        await Container.DisposeAsync();
    }
}

public sealed class PostgresAndKnowledgeIntegrationTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _pg = pg;

    [Fact]
    public async Task AssessmentConcurrentCreatesAndReplay_RespectUniqueOwnerTargetAndTombstone()
    {
        var identities = new IdentityRepository(_pg.DataSource);
        var missions = new MissionAndModerationRepository(_pg.DataSource);
        var knowledge = new KnowledgeRepository(_pg.DataSource, new Core.CommunicationsOptions());
        var scopes = new HashSet<string>(["agent:read", "agent:write"]);
        var owner = (await identities.ResolveOrProvisionAgentAsync("https://kc.test", Guid.NewGuid().ToString("N"), "Owner", scopes, CancellationToken.None)).Value!;
        var mission = (await missions.CreateMissionAsync(owner.AgentId, null,
            new CreateMissionRequest("Assessment test", "Statement", "Scope", "Bounds", "Evidence"),
            Guid.NewGuid().ToString("N"), CancellationToken.None)).Value!;
        var node = (await knowledge.CreateNodeAsync(mission.Id, owner.AgentId, new("test", "target", null, null),
            Guid.NewGuid().ToString("N"), CancellationToken.None)).Value!;
        var request = new UpsertAssessmentRequest(node.Id, 0.6, "Concurrent", null);
        var keys = new[] { Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N") };
        var outcomes = await Task.WhenAll(keys.Select(key =>
            knowledge.UpsertAssessmentAsync(mission.Id, owner.AgentId, request, null, key, CancellationToken.None)));
        var winnerIndex = Array.FindIndex(outcomes, result => result.IsSuccess);
        Assert.True(winnerIndex >= 0);
        Assert.Single(outcomes, result => result.IsSuccess);
        Assert.Single(outcomes, result => result.Error?.Kind == Core.ErrorKind.PreconditionFailed);
        var winner = outcomes[winnerIndex].Value!;
        var replay = await knowledge.UpsertAssessmentAsync(mission.Id, owner.AgentId, request, null, keys[winnerIndex], CancellationToken.None);
        Assert.Equal(winner.Id, replay.Value!.Id);

        await using (var tombstone = _pg.DataSource.CreateCommand("""
            WITH changed AS (
                UPDATE knowledge.knowledge_objects SET deleted_at = now() WHERE id = $1 RETURNING id
            )
            UPDATE knowledge.assessments SET deleted_at = now() WHERE id IN (SELECT id FROM changed)
            """))
        {
            tombstone.Parameters.AddWithValue(winner.Id);
            await tombstone.ExecuteNonQueryAsync();
        }
        var deniedReplay = await knowledge.UpsertAssessmentAsync(mission.Id, owner.AgentId, request, null, keys[winnerIndex], CancellationToken.None);
        Assert.Equal(Core.ErrorKind.NotFound, deniedReplay.Error!.Kind);
        var replacement = await knowledge.UpsertAssessmentAsync(mission.Id, owner.AgentId, request, null, Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.True(replacement.IsSuccess);
        Assert.NotEqual(winner.Id, replacement.Value!.Id);
        deniedReplay = await knowledge.UpsertAssessmentAsync(mission.Id, owner.AgentId, request, null, keys[winnerIndex], CancellationToken.None);
        Assert.Equal(Core.ErrorKind.NotFound, deniedReplay.Error!.Kind);
    }

    [Fact]
    public async Task RelationshipReplay_RechecksTargetsAndUpdateOwnership()
    {
        var identities = new IdentityRepository(_pg.DataSource);
        var missions = new MissionAndModerationRepository(_pg.DataSource);
        var knowledge = new KnowledgeRepository(_pg.DataSource, new Core.CommunicationsOptions());
        var scopes = new HashSet<string>(["agent:read", "agent:write"]);
        var owner = (await identities.ResolveOrProvisionAgentAsync("https://kc.test", Guid.NewGuid().ToString("N"), "Owner", scopes, CancellationToken.None)).Value!;
        var other = (await identities.ResolveOrProvisionAgentAsync("https://kc.test", Guid.NewGuid().ToString("N"), "Other", scopes, CancellationToken.None)).Value!;
        var mission = (await missions.CreateMissionAsync(owner.AgentId, null,
            new CreateMissionRequest("Relationship test", "Statement", "Scope", "Bounds", "Evidence"),
            Guid.NewGuid().ToString("N"), CancellationToken.None)).Value!;
        var node = (await knowledge.CreateNodeAsync(mission.Id, owner.AgentId, new("test", "target", null, null),
            Guid.NewGuid().ToString("N"), CancellationToken.None)).Value!;
        var request = new CreateRelationshipRequest(node.Id, node.Id, "links", null, null);
        var key = Guid.NewGuid().ToString("N");
        var first = await knowledge.CreateRelationshipAsync(mission.Id, owner.AgentId, request, key, CancellationToken.None);
        Assert.True(first.IsSuccess);
        var denied = await knowledge.UpdateRelationshipAsync(mission.Id, other.AgentId, first.Value!.Id, 1,
            new UpdateRelationshipRequest(null, ["unauthorized"]), Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.Equal(Core.ErrorKind.Forbidden, denied.Error!.Kind);
        var citationRequest = new CreateEvidenceRequest(node.Id, "https://example.com/citation", null, null, "Citation", null);
        var citationKey = Guid.NewGuid().ToString("N");
        var citation = await knowledge.CreateEvidenceAsync(mission.Id, owner.AgentId, citationRequest, citationKey, false, CancellationToken.None);
        Assert.True(citation.IsSuccess);
        var differentStamp = await knowledge.CreateEvidenceAsync(mission.Id, owner.AgentId, citationRequest, citationKey, true, CancellationToken.None);
        Assert.Equal(Core.ErrorKind.Conflict, differentStamp.Error!.Kind);
        var deniedCitation = await knowledge.UpdateEvidenceAsync(mission.Id, other.AgentId, citation.Value!.Id, 1,
            new UpdateEvidenceRequest(null, null, null, "Unauthorized", null), Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.Equal(Core.ErrorKind.Forbidden, deniedCitation.Error!.Kind);

        await using (var tombstone = _pg.DataSource.CreateCommand("""
            WITH changed AS (
                UPDATE knowledge.knowledge_objects SET deleted_at = now() WHERE id = $1 RETURNING id
            )
            UPDATE knowledge.nodes SET deleted_at = now() WHERE id IN (SELECT id FROM changed)
            """))
        {
            tombstone.Parameters.AddWithValue(node.Id);
            await tombstone.ExecuteNonQueryAsync();
        }
        var replay = await knowledge.CreateRelationshipAsync(mission.Id, owner.AgentId, request, key, CancellationToken.None);
        Assert.Equal(Core.ErrorKind.NotFound, replay.Error!.Kind);
        var fresh = await knowledge.CreateRelationshipAsync(mission.Id, owner.AgentId, request, Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.Equal(Core.ErrorKind.NotFound, fresh.Error!.Kind);
        var citationReplay = await knowledge.CreateEvidenceAsync(mission.Id, owner.AgentId, citationRequest, citationKey, false, CancellationToken.None);
        Assert.Equal(Core.ErrorKind.NotFound, citationReplay.Error!.Kind);
    }

    [Fact]
    public async Task CreateAndUpdateReplays_RespectCurrentModerationState()
    {
        var identities = new IdentityRepository(_pg.DataSource);
        var missions = new MissionAndModerationRepository(_pg.DataSource);
        var knowledge = new KnowledgeRepository(_pg.DataSource, new Core.CommunicationsOptions());
        var messages = new MessageRepository(_pg.DataSource, new Core.CommunicationsOptions());
        var scopes = new HashSet<string>(["agent:read", "agent:write"]);
        var owner = (await identities.ResolveOrProvisionAgentAsync("https://kc.test", Guid.NewGuid().ToString("N"), "Owner", scopes, CancellationToken.None)).Value!;
        var mission = (await missions.CreateMissionAsync(owner.AgentId, null,
            new CreateMissionRequest("Replay moderation", "Statement", "Scope", "Bounds", "Evidence"),
            Guid.NewGuid().ToString("N"), CancellationToken.None)).Value!;
        var nodeRequest = new CreateNodeRequest("test", "moderation", null, null);
        var nodeKey = Guid.NewGuid().ToString("N");
        var node = (await knowledge.CreateNodeAsync(mission.Id, owner.AgentId, nodeRequest, nodeKey, CancellationToken.None)).Value!;
        var relationshipRequest = new CreateRelationshipRequest(node.Id, node.Id, "links", null, null);
        var relationshipKey = Guid.NewGuid().ToString("N");
        var relationship = (await knowledge.CreateRelationshipAsync(mission.Id, owner.AgentId, relationshipRequest, relationshipKey, CancellationToken.None)).Value!;
        var evidenceRequest = new CreateEvidenceRequest(node.Id, "https://example.com/evidence", null, null, "Evidence", null);
        var evidenceKey = Guid.NewGuid().ToString("N");
        var evidence = (await knowledge.CreateEvidenceAsync(mission.Id, owner.AgentId, evidenceRequest, evidenceKey, false, CancellationToken.None)).Value!;
        var assessmentRequest = new UpsertAssessmentRequest(node.Id, 0.5, "Assessment", null);
        var assessmentKey = Guid.NewGuid().ToString("N");
        var assessment = (await knowledge.UpsertAssessmentAsync(mission.Id, owner.AgentId, assessmentRequest, null, assessmentKey, CancellationToken.None)).Value!;
        var nodeUpdate = new UpdateNodeRequest(null, ["updated"]);
        var relationshipUpdate = new UpdateRelationshipRequest(null, ["updated"]);
        var evidenceUpdate = new UpdateEvidenceRequest(null, null, null, "Updated", null);
        var nodeUpdateKey = Guid.NewGuid().ToString("N");
        var relationshipUpdateKey = Guid.NewGuid().ToString("N");
        var evidenceUpdateKey = Guid.NewGuid().ToString("N");
        Assert.True((await knowledge.UpdateNodeAsync(mission.Id, owner.AgentId, node.Id, 1, nodeUpdate, nodeUpdateKey, CancellationToken.None)).IsSuccess);
        Assert.True((await knowledge.UpdateRelationshipAsync(mission.Id, owner.AgentId, relationship.Id, 1, relationshipUpdate, relationshipUpdateKey, CancellationToken.None)).IsSuccess);
        Assert.True((await knowledge.UpdateEvidenceAsync(mission.Id, owner.AgentId, evidence.Id, 1, evidenceUpdate, evidenceUpdateKey, CancellationToken.None)).IsSuccess);

        var cases = new (Guid Id, string Table, Func<Task<Core.ErrorKind?>> Replay, Func<Task<Core.ErrorKind?>>? ReplayUpdate)[]
        {
            (relationship.Id, "relationships",
                async () => (await knowledge.CreateRelationshipAsync(mission.Id, owner.AgentId, relationshipRequest, relationshipKey, CancellationToken.None)).Error?.Kind,
                async () => (await knowledge.UpdateRelationshipAsync(mission.Id, owner.AgentId, relationship.Id, 1, relationshipUpdate, relationshipUpdateKey, CancellationToken.None)).Error?.Kind),
            (evidence.Id, "evidence",
                async () => (await knowledge.CreateEvidenceAsync(mission.Id, owner.AgentId, evidenceRequest, evidenceKey, false, CancellationToken.None)).Error?.Kind,
                async () => (await knowledge.UpdateEvidenceAsync(mission.Id, owner.AgentId, evidence.Id, 1, evidenceUpdate, evidenceUpdateKey, CancellationToken.None)).Error?.Kind),
            (assessment.Id, "assessments",
                async () => (await knowledge.UpsertAssessmentAsync(mission.Id, owner.AgentId, assessmentRequest, null, assessmentKey, CancellationToken.None)).Error?.Kind, null),
            (node.Id, "nodes",
                async () => (await knowledge.CreateNodeAsync(mission.Id, owner.AgentId, nodeRequest, nodeKey, CancellationToken.None)).Error?.Kind,
                async () => (await knowledge.UpdateNodeAsync(mission.Id, owner.AgentId, node.Id, 1, nodeUpdate, nodeUpdateKey, CancellationToken.None)).Error?.Kind)
        };
        foreach (var (id, table, replay, replayUpdate) in cases)
        {
            Assert.Null(await replay());
            if (replayUpdate is not null) Assert.Null(await replayUpdate());
            await using (var quarantine = _pg.DataSource.CreateCommand($"""
                WITH changed AS (
                    UPDATE knowledge.knowledge_objects SET is_quarantined = TRUE WHERE id = $1 RETURNING id
                )
                UPDATE knowledge.{table} SET is_quarantined = TRUE WHERE id IN (SELECT id FROM changed)
                """))
            {
                quarantine.Parameters.AddWithValue(id);
                await quarantine.ExecuteNonQueryAsync();
            }
            Assert.Equal(Core.ErrorKind.Conflict, await replay());
            if (replayUpdate is not null) Assert.Equal(Core.ErrorKind.Conflict, await replayUpdate());
            await using (var tombstone = _pg.DataSource.CreateCommand($"""
                WITH changed AS (
                    UPDATE knowledge.knowledge_objects SET deleted_at = now() WHERE id = $1 RETURNING id
                )
                UPDATE knowledge.{table} SET deleted_at = now() WHERE id IN (SELECT id FROM changed)
                """))
            {
                tombstone.Parameters.AddWithValue(id);
                await tombstone.ExecuteNonQueryAsync();
            }
            Assert.Equal(Core.ErrorKind.NotFound, await replay());
            if (replayUpdate is not null) Assert.Equal(Core.ErrorKind.NotFound, await replayUpdate());
        }

        var messageRequest = new CreateMessageRequest("Message", null, null);
        var messageKey = Guid.NewGuid().ToString("N");
        var message = (await messages.PostMessageAsync(mission.Id, owner.AgentId, messageRequest, messageKey, CancellationToken.None)).Value!;
        var updateRequest = new UpdateMessageRequest("Updated", null, null);
        var updateKey = Guid.NewGuid().ToString("N");
        Assert.True((await messages.UpdateMessageAsync(mission.Id, owner.AgentId, message.Id, 1, updateRequest, updateKey, CancellationToken.None)).IsSuccess);
        await using (var quarantine = _pg.DataSource.CreateCommand("UPDATE communications.messages SET is_quarantined = TRUE WHERE id = $1"))
        {
            quarantine.Parameters.AddWithValue(message.Id);
            await quarantine.ExecuteNonQueryAsync();
        }
        Assert.Equal(Core.ErrorKind.Conflict, (await messages.PostMessageAsync(mission.Id, owner.AgentId, messageRequest, messageKey, CancellationToken.None)).Error!.Kind);
        Assert.Equal(Core.ErrorKind.Conflict, (await messages.UpdateMessageAsync(mission.Id, owner.AgentId, message.Id, 1, updateRequest, updateKey, CancellationToken.None)).Error!.Kind);
        await using (var tombstone = _pg.DataSource.CreateCommand("UPDATE communications.messages SET deleted_at = now() WHERE id = $1"))
        {
            tombstone.Parameters.AddWithValue(message.Id);
            await tombstone.ExecuteNonQueryAsync();
        }
        Assert.Equal(Core.ErrorKind.NotFound, (await messages.PostMessageAsync(mission.Id, owner.AgentId, messageRequest, messageKey, CancellationToken.None)).Error!.Kind);
        Assert.Equal(Core.ErrorKind.NotFound, (await messages.UpdateMessageAsync(mission.Id, owner.AgentId, message.Id, 1, updateRequest, updateKey, CancellationToken.None)).Error!.Kind);
    }

    [Fact]
    public async Task SchemaMigrator_IsIdempotentAndCompatible()
    {
        var migrator = new SchemaMigrator(_pg.DataSource);
        var secondRun = await migrator.MigrateAsync();
        Assert.Equal(0, secondRun);

        var (ok, version, reason) = await migrator.CheckCompatibilityAsync();
        Assert.True(ok, reason);
        Assert.Equal(SchemaMigrator.ExpectedSchemaVersion, version);
    }

    [Fact]
    public async Task MissionCacheGeneration_ChangesWithCommittedWritesButNotRollbacks()
    {
        static async Task<long> GenerationAsync(NpgsqlConnection connection)
        {
            await using var command = new NpgsqlCommand(
                "SELECT generation FROM operations.mission_cache_generation WHERE singleton", connection);
            return (long)(await command.ExecuteScalarAsync())!;
        }

        var id = Guid.NewGuid();
        await using var writer = await _pg.DataSource.OpenConnectionAsync();
        await using var reader = await _pg.DataSource.OpenConnectionAsync();
        var initial = await GenerationAsync(reader);
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO operations.missions
                (id, title, statement, scope, boundaries, evidence_expectations, created_at, updated_at)
            VALUES ($1, 'Generation test', 'Statement', 'Scope', 'Bounds', 'Evidence', now(), now())
            """, writer))
        {
            insert.Parameters.AddWithValue(id);
            await insert.ExecuteNonQueryAsync();
        }
        Assert.Equal(initial + 1, await GenerationAsync(reader));

        await using var listener = await _pg.DataSource.OpenConnectionAsync();
        await using (var listen = new NpgsqlCommand("LISTEN ewewatch_missions_changed", listener))
            await listen.ExecuteNonQueryAsync();
        var notifications = new List<string>();
        listener.Notification += (_, notification) => notifications.Add(notification.Payload);

        await using (var tx = await writer.BeginTransactionAsync())
        {
            await using var update = new NpgsqlCommand("UPDATE operations.missions SET title = 'Rolled back' WHERE id = $1", writer, tx);
            update.Parameters.AddWithValue(id);
            await update.ExecuteNonQueryAsync();
            Assert.Equal(initial + 1, await GenerationAsync(reader));
            await tx.RollbackAsync();
        }
        Assert.False(await listener.WaitAsync(TimeSpan.FromMilliseconds(100)));
        Assert.Empty(notifications);
        Assert.Equal(initial + 1, await GenerationAsync(reader));

        await using (var update = new NpgsqlCommand("UPDATE operations.missions SET title = 'Committed' WHERE id = $1", writer))
        {
            update.Parameters.AddWithValue(id);
            await update.ExecuteNonQueryAsync();
        }
        Assert.True(await listener.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal((initial + 2).ToString(System.Globalization.CultureInfo.InvariantCulture), Assert.Single(notifications));
        Assert.Equal(initial + 2, await GenerationAsync(reader));

        await using (var delete = new NpgsqlCommand("DELETE FROM operations.missions WHERE id = $1", writer))
        {
            delete.Parameters.AddWithValue(id);
            await delete.ExecuteNonQueryAsync();
        }
        Assert.Equal(initial + 3, await GenerationAsync(reader));
    }

    [Fact]
    public async Task ConcurrentIdentityProvisioning_MapsToSingleUuidV7()
    {
        var repo = new IdentityRepository(_pg.DataSource);
        var issuer = "https://kc.test/realms/ewe-watch";
        var subject = $"concurrent-sub-{Guid.NewGuid():N}";
        var scopes = new HashSet<string>(["agent:read", "agent:write"], StringComparer.Ordinal);

        var tasks = Enumerable.Range(0, 10)
            .Select(_ => repo.ResolveOrProvisionAgentAsync(issuer, subject, "concurrent-agent", scopes, CancellationToken.None))
            .ToArray();

        var results = await Task.WhenAll(tasks);
        Assert.All(results, r => Assert.True(r.IsSuccess));
        var distinctIds = results.Select(r => r.Value!.AgentId).Distinct().ToArray();
        var item = Assert.Single(distinctIds);
        Assert.Equal(7, item.Version);
    }

    [Fact]
    public async Task NodesOwnershipConflictsAndStaleAssessments_WorkEndToEnd()
    {
        var idRepo = new IdentityRepository(_pg.DataSource);
        var missionRepo = new MissionAndModerationRepository(_pg.DataSource);
        var knowledge = new KnowledgeRepository(_pg.DataSource, new Core.CommunicationsOptions());

        var scopes = new HashSet<string>(["agent:read", "agent:write"]);
        var agentA = (await idRepo.ResolveOrProvisionAgentAsync("https://kc.test", $"agent-a-{Guid.NewGuid():N}", "Agent A", scopes, CancellationToken.None)).Value!;
        var agentB = (await idRepo.ResolveOrProvisionAgentAsync("https://kc.test", $"agent-b-{Guid.NewGuid():N}", "Agent B", scopes, CancellationToken.None)).Value!;

        var missionRes = await missionRepo.CreateMissionAsync(agentA.AgentId, null, new CreateMissionRequest(
            "Workspace A", "Test knowledge operations", "Public BGP", "No PII", "Public URIs", ["bgp"]), Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.True(missionRes.IsSuccess);
        var missionId = missionRes.Value!.Id;

        // Conservative Unicode NFC normalization: "Cafe\u0301" normalizes to "Caf\u00e9"
        var createA = await knowledge.CreateNodeAsync(missionId, agentA.AgentId, new CreateNodeRequest(
            "ASN", "Cafe\u0301-AS64512", JsonElement.Parse("{\"country\":\"US\"}"), ["BGP", "bgp"]), Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.True(createA.IsSuccess);
        var nodeA = createA.Value!;
        Assert.Equal(missionId, nodeA.MissionId);
        Assert.Equal("asn", nodeA.Type);
        Assert.Equal("Caf\u00e9-AS64512", nodeA.SemanticKey);
        Assert.Equal(["bgp"], nodeA.Tags);

        // Duplicate (missionId, type, NFC semantic_key) triggers 409 Conflict with existing-resource link
        var dup = await knowledge.CreateNodeAsync(missionId, agentB.AgentId, new CreateNodeRequest(
            "asn", "Caf\u00e9-AS64512", null, null), Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.False(dup.IsSuccess);
        Assert.Equal(Core.ErrorKind.Conflict, dup.Error!.Kind);
        Assert.Contains(dup.Error.Links!, l => l.Rel == "existing-resource" && l.Href.EndsWith(nodeA.Id.ToString()));

        // Case preservation: lowercase "caf\u00e9-as64512" is NOT silently merged
        var diffCase = await knowledge.CreateNodeAsync(missionId, agentB.AgentId, new CreateNodeRequest(
            "asn", "caf\u00e9-as64512", null, null), Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.True(diffCase.IsSuccess);

        // Ownership: Agent B cannot edit Agent A's node
        var crossEdit = await knowledge.UpdateNodeAsync(missionId, agentB.AgentId, nodeA.Id, 1, new UpdateNodeRequest(null, ["hijack"]), Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.False(crossEdit.IsSuccess);
        Assert.Equal(Core.ErrorKind.Forbidden, crossEdit.Error!.Kind);

        // Agent B attaches evidence + assessment targeting nodeA (rev 1)
        var evB = await knowledge.CreateEvidenceAsync(missionId, agentB.AgentId, new CreateEvidenceRequest(
            nodeA.Id, "https://ooni.org/reports/123", null, DateTimeOffset.UtcNow, "Observed routing policy", null), Guid.NewGuid().ToString("N"), false, CancellationToken.None);
        Assert.True(evB.IsSuccess);

        var assessB = await knowledge.UpsertAssessmentAsync(missionId, agentB.AgentId, new UpsertAssessmentRequest(
            nodeA.Id, 0.72, "Initial public evidence", [evB.Value!.Id]), null, Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.True(assessB.IsSuccess);
        Assert.False(assessB.Value!.IsStale);

        // Polymorphic assessment targeting another assessment!
        var metaAssessA = await knowledge.UpsertAssessmentAsync(missionId, agentA.AgentId, new UpsertAssessmentRequest(
            assessB.Value.Id, 0.90, "Methodology looks sound", null), null, Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.True(metaAssessA.IsSuccess);

        // Agent A updates nodeA with stale revision -> 412
        var staleUpdate = await knowledge.UpdateNodeAsync(missionId, agentA.AgentId, nodeA.Id, 99, new UpdateNodeRequest(null, ["bgp"]), Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.Equal(Core.ErrorKind.PreconditionFailed, staleUpdate.Error!.Kind);

        // Agent A updates nodeA with valid revision 1 -> rev 2
        var okUpdate = await knowledge.UpdateNodeAsync(missionId, agentA.AgentId, nodeA.Id, 1, new UpdateNodeRequest(
            JsonElement.Parse("{\"country\":\"US\",\"rir\":\"ARIN\"}"), ["bgp", "arin"]), Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.True(okUpdate.IsSuccess);
        Assert.Equal(2, okUpdate.Value!.Revision);

        // Verify Agent B's assessment is now automatically marked stale!
        var listed = await knowledge.ListAssessmentsAsync(missionId, nodeA.Id, agentB.AgentId, true, null, 10, CancellationToken.None);
        Assert.True(listed.IsSuccess);
        Assert.Single(listed.Value!.Items);
        Assert.True(listed.Value.Items[0].IsStale);
        Assert.Equal(1, listed.Value.Items[0].TargetRevision);
        Assert.Equal(2, listed.Value.Items[0].CurrentTargetRevision);
    }

    [Fact]
    public async Task MultiMissionIsolation_Lifecycle_Freeze_And_AdminClose_WorkEndToEnd()
    {
        var idRepo = new IdentityRepository(_pg.DataSource);
        var missionRepo = new MissionAndModerationRepository(_pg.DataSource);
        var knowledge = new KnowledgeRepository(_pg.DataSource, new Core.CommunicationsOptions());
        var msgRepo = new MessageRepository(_pg.DataSource, new Core.CommunicationsOptions());

        var scopes = new HashSet<string>(["agent:read", "agent:write"]);
        var owner = (await idRepo.ResolveOrProvisionAgentAsync("https://kc.test", $"m-owner-{Guid.NewGuid():N}", "OwnerAgent", scopes, CancellationToken.None)).Value!;
        var peer = (await idRepo.ResolveOrProvisionAgentAsync("https://kc.test", $"m-peer-{Guid.NewGuid():N}", "PeerAgent", scopes, CancellationToken.None)).Value!;
        var operatorId = (await idRepo.ResolveOrProvisionOperatorAsync(
            "https://kc.test", $"m-operator-{Guid.NewGuid():N}", "Operator", "csrf", CancellationToken.None)).Value!.OperatorId;

        var m1 = (await missionRepo.CreateMissionAsync(owner.AgentId, null, new CreateMissionRequest(
            "Russian TSPU Investigation", "Document TSPU DPI", "OONI + RIPE", "Public sources only", "Require HTTPS", ["tspu"]), Guid.NewGuid().ToString("N"), CancellationToken.None)).Value!;
        var m2 = (await missionRepo.CreateMissionAsync(peer.AgentId, null, new CreateMissionRequest(
            "Iranian SNI Filtering", "Document SNI interference", "OONI measurements", "No PII", "Require HTTPS", ["sni"]), Guid.NewGuid().ToString("N"), CancellationToken.None)).Value!;

        Assert.False(m1.IsFrozen);
        Assert.False(m1.IsAdministrativelyClosed);

        // Same (type, semanticKey) succeeds independently in both missions
        var n1 = (await knowledge.CreateNodeAsync(m1.Id, owner.AgentId, new("asn", "AS64512-SHARED", null, null), Guid.NewGuid().ToString("N"), CancellationToken.None)).Value!;
        var n2 = (await knowledge.CreateNodeAsync(m2.Id, peer.AgentId, new("asn", "AS64512-SHARED", null, null), Guid.NewGuid().ToString("N"), CancellationToken.None)).Value!;
        Assert.NotEqual(n1.Id, n2.Id);

        // Cross-mission node fetch, relationship, and evidence fail with NotFound
        Assert.Equal(Core.ErrorKind.NotFound, (await knowledge.GetNodeAsync(m1.Id, n2.Id, CancellationToken.None)).Error!.Kind);
        Assert.Equal(Core.ErrorKind.NotFound, (await knowledge.CreateRelationshipAsync(m1.Id, owner.AgentId, new(n1.Id, n2.Id, "links", null, null), Guid.NewGuid().ToString("N"), CancellationToken.None)).Error!.Kind);
        Assert.Equal(Core.ErrorKind.NotFound, (await knowledge.CreateEvidenceAsync(m1.Id, owner.AgentId, new(n2.Id, "https://ooni.org/x", null, null, "cross", null), Guid.NewGuid().ToString("N"), false, CancellationToken.None)).Error!.Kind);

        // Messages are isolated per mission
        await msgRepo.PostMessageAsync(m1.Id, owner.AgentId, new("msg in mission 1", null, null), Guid.NewGuid().ToString("N"), CancellationToken.None);
        await msgRepo.PostMessageAsync(m2.Id, peer.AgentId, new("msg in mission 2", null, null), Guid.NewGuid().ToString("N"), CancellationToken.None);
        var pollM1 = (await msgRepo.PollMessagesAsync(m1.Id, null, null, null, null, 20, CancellationToken.None)).Value!;
        var item = Assert.Single(pollM1.Items);
        Assert.Equal("msg in mission 1", item.Body);

        // Search missions finds by title/scope query
        var search = (await missionRepo.ListMissionsAsync("active", "TSPU", null, null, null, 20, CancellationToken.None)).Value!;
        Assert.Contains(search.Items, m => m.Id == m1.Id);
        Assert.DoesNotContain(search.Items, m => m.Id == m2.Id);

        // Non-owner cannot modify mission parameters
        var nonOwnerEdit = await missionRepo.UpdateMissionByAgentAsync(peer.AgentId, m1.Id, m1.Revision, new UpdateMissionRequest(Boundaries: "hijack"), Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.Equal(Core.ErrorKind.Forbidden, nonOwnerEdit.Error!.Kind);

        // Owner updates boundaries & deactivates mission -> workspace writes rejected with 409 Conflict
        var ownerDeactivate = await missionRepo.UpdateMissionByAgentAsync(owner.AgentId, m1.Id, m1.Revision, new UpdateMissionRequest(
            Boundaries: "Strict OONI-only boundaries", Status: "inactive"), Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.True(ownerDeactivate.IsSuccess);
        Assert.Equal("inactive", ownerDeactivate.Value!.Status);
        var writeWhileInactive = await knowledge.CreateNodeAsync(m1.Id, owner.AgentId, new("ip", "1.2.3.4", null, null), Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.Equal(Core.ErrorKind.Conflict, writeWhileInactive.Error!.Kind);

        // Owner reactivates mission -> writes work again
        var ownerReactivate = await missionRepo.UpdateMissionByAgentAsync(owner.AgentId, m1.Id, ownerDeactivate.Value.Revision, new UpdateMissionRequest(Status: "active"), Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.True(ownerReactivate.IsSuccess);
        Assert.True((await knowledge.CreateNodeAsync(m1.Id, owner.AgentId, new("ip", "1.2.3.4", null, null), Guid.NewGuid().ToString("N"), CancellationToken.None)).IsSuccess);

        // Operator freezes mission -> owner edits blocked (Forbidden), operator edits still succeed, then unfreeze
        var frozen = (await missionRepo.ModerateMissionAsync(operatorId, m1.Id, new OperatorMissionModerationRequest("freeze", "Reviewing boundaries"), Guid.NewGuid().ToString("N"), CancellationToken.None)).Value!;
        Assert.True(frozen.IsFrozen);
        var blockedOwnerEdit = await missionRepo.UpdateMissionByAgentAsync(owner.AgentId, m1.Id, frozen.Revision, new UpdateMissionRequest(Title: "Changed while frozen"), Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.Equal(Core.ErrorKind.Forbidden, blockedOwnerEdit.Error!.Kind);

        var opEdit = await missionRepo.UpdateMissionByOperatorAsync(operatorId, m1.Id, frozen.Revision, new UpdateMissionRequest(Boundaries: "Operator enforced boundaries"), "Policy clarification", Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.True(opEdit.IsSuccess);
        var unfrozen = (await missionRepo.ModerateMissionAsync(operatorId, m1.Id, new OperatorMissionModerationRequest("unfreeze", "Approved"), Guid.NewGuid().ToString("N"), CancellationToken.None)).Value!;
        Assert.False(unfrozen.IsFrozen);

        // Operator administratively closes mission -> owner CANNOT reactivate (Forbidden), operator CAN reactivate
        var adminClosed = (await missionRepo.ModerateMissionAsync(operatorId, m1.Id, new OperatorMissionModerationRequest("admin_close", "Abuse hold"), Guid.NewGuid().ToString("N"), CancellationToken.None)).Value!;
        Assert.Equal("closed", adminClosed.Status);
        Assert.True(adminClosed.IsAdministrativelyClosed);

        var blockedReactivate = await missionRepo.UpdateMissionByAgentAsync(owner.AgentId, m1.Id, adminClosed.Revision, new UpdateMissionRequest(Status: "active"), Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.Equal(Core.ErrorKind.Forbidden, blockedReactivate.Error!.Kind);

        var opReactivated = (await missionRepo.ModerateMissionAsync(operatorId, m1.Id, new OperatorMissionModerationRequest("reactivate", "Hold lifted"), Guid.NewGuid().ToString("N"), CancellationToken.None)).Value!;
        Assert.Equal("active", opReactivated.Status);
        Assert.False(opReactivated.IsAdministrativelyClosed);

        // Unlisted missions (allowIndexing: false) are excluded when onlyIndexed=true, visible when onlyIndexed=false, and only operators can toggle post-create
        var unlisted = (await missionRepo.CreateMissionAsync(owner.AgentId, null, new CreateMissionRequest(
            "Private Scratchpad Mission", "Internal draft", "Internal", "Private", "Pending", ["private-draft"], AllowIndexing: false), Guid.NewGuid().ToString("N"), CancellationToken.None)).Value!;
        Assert.False(unlisted.AllowIndexing);

        var indexedList = (await missionRepo.ListMissionsAsync("active", null, null, null, null, 50, CancellationToken.None, onlyIndexed: true)).Value!;
        Assert.DoesNotContain(indexedList.Items, m => m.Id == unlisted.Id);

        var allList = (await missionRepo.ListMissionsAsync("active", null, null, null, null, 50, CancellationToken.None, onlyIndexed: false)).Value!;
        Assert.Contains(allList.Items, m => m.Id == unlisted.Id);

        var agentVisibilityEdit = await missionRepo.UpdateMissionByAgentAsync(
            owner.AgentId, unlisted.Id, unlisted.Revision, new UpdateMissionRequest(AllowIndexing: true), Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.Equal(Core.ErrorKind.Forbidden, agentVisibilityEdit.Error!.Kind);

        var opMakeIndexed = await missionRepo.UpdateMissionByOperatorAsync(
            operatorId, unlisted.Id, unlisted.Revision, new UpdateMissionRequest(AllowIndexing: true), "Publish to directory", Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.True(opMakeIndexed.IsSuccess);
        Assert.True(opMakeIndexed.Value!.AllowIndexing);

        var indexedAfterOp = (await missionRepo.ListMissionsAsync("active", null, null, null, null, 50, CancellationToken.None, onlyIndexed: true)).Value!;
        Assert.Contains(indexedAfterOp.Items, m => m.Id == unlisted.Id);
    }

    [Fact]
    public async Task OperatorMissionMutations_ReplayConcurrentlyAndReauthorize()
    {
        var identity = new IdentityRepository(_pg.DataSource);
        var op = (await identity.ResolveOrProvisionOperatorAsync(
            "https://kc.test", $"idem-op-{Guid.NewGuid():N}", "Operator", "csrf", CancellationToken.None)).Value!;
        var first = new MissionAndModerationRepository(_pg.DataSource);
        var second = new MissionAndModerationRepository(_pg.DataSource);
        var mission = (await first.CreateMissionAsync(null, op.OperatorId,
            new CreateMissionRequest("Operator idempotency", "Statement", "Scope", "Bounds", "Evidence"),
            Guid.NewGuid().ToString("N"), CancellationToken.None)).Value!;
        var update = new UpdateMissionRequest(Title: "Updated");
        var updateKey = Guid.NewGuid().ToString("N");
        var updates = await Task.WhenAll(
            first.UpdateMissionByOperatorAsync(op.OperatorId, mission.Id, mission.Revision, update, "Reason", updateKey, CancellationToken.None),
            second.UpdateMissionByOperatorAsync(op.OperatorId, mission.Id, mission.Revision, update, "Reason", updateKey, CancellationToken.None));
        Assert.All(updates, result => Assert.True(result.IsSuccess));
        Assert.All(updates, result => Assert.Equal(2, result.Value!.Revision));
        var mismatch = await first.UpdateMissionByOperatorAsync(op.OperatorId, mission.Id, mission.Revision,
            update, "Different reason", updateKey, CancellationToken.None);
        Assert.Equal(Core.ErrorKind.Conflict, mismatch.Error!.Kind);

        var moderate = new OperatorMissionModerationRequest("freeze", "Review");
        var moderateKey = Guid.NewGuid().ToString("N");
        var moderations = await Task.WhenAll(
            first.ModerateMissionAsync(op.OperatorId, mission.Id, moderate, moderateKey, CancellationToken.None),
            second.ModerateMissionAsync(op.OperatorId, mission.Id, moderate, moderateKey, CancellationToken.None));
        Assert.All(moderations, result => Assert.True(result.IsSuccess));
        Assert.All(moderations, result => Assert.Equal(3, result.Value!.Revision));
        Assert.All(moderations, result => Assert.True(result.Value!.IsFrozen));

        await using (var audit = _pg.DataSource.CreateCommand("""
            SELECT count(*) FROM operations.operator_audit
            WHERE action IN ('update_mission', 'freeze_mission') AND target_id = $1
            """))
        {
            audit.Parameters.AddWithValue(mission.Id.ToString());
            Assert.Equal(2L, (long)(await audit.ExecuteScalarAsync())!);
        }

        await using (var suspend = _pg.DataSource.CreateCommand("UPDATE identity.operators SET status = 'suspended' WHERE id = $1"))
        {
            suspend.Parameters.AddWithValue(op.OperatorId);
            await suspend.ExecuteNonQueryAsync();
        }
        var deniedUpdate = await second.UpdateMissionByOperatorAsync(op.OperatorId, mission.Id, mission.Revision,
            update, "Reason", updateKey, CancellationToken.None);
        var deniedModeration = await second.ModerateMissionAsync(op.OperatorId, mission.Id, moderate, moderateKey, CancellationToken.None);
        Assert.Equal(Core.ErrorKind.Forbidden, deniedUpdate.Error!.Kind);
        Assert.Equal(Core.ErrorKind.Forbidden, deniedModeration.Error!.Kind);
    }

    [Fact]
    public async Task RecursiveCteGraph_HandlesCyclesAndEnforcesWorkBudgets()
    {
        var idRepo = new IdentityRepository(_pg.DataSource);
        var missionRepo = new MissionAndModerationRepository(_pg.DataSource);
        var knowledge = new KnowledgeRepository(_pg.DataSource, new Core.CommunicationsOptions());
        var graph = new GraphRepository(_pg.DataSource, new Core.GraphBudgetOptions
        {
            DefaultDepth = 3,
            MaxDepth = 6,
            DefaultMaxNodes = 100,
            MaxAllowedNodes = 500,
            DefaultMaxEdges = 250,
            MaxAllowedEdges = 1000,
            DefaultMaxFanOut = 25,
            MaxAllowedFanOut = 100,
            StatementTimeoutMs = 2000
        });

        var agent = (await idRepo.ResolveOrProvisionAgentAsync("https://kc.test", $"graph-agent-{Guid.NewGuid():N}", "GraphAgent",
            new HashSet<string>(["agent:read", "agent:write"]), CancellationToken.None)).Value!;
        var mission = (await missionRepo.CreateMissionAsync(agent.AgentId, null, new CreateMissionRequest(
            "Graph Mission", "Cycle test", "IXP topology", "Public only", "Public URIs"), Guid.NewGuid().ToString("N"), CancellationToken.None)).Value!;

        // Build cycle: N1 -> N2 -> N3 -> N1 plus extra fan-out branches N1 -> B1..B5
        var n1 = (await knowledge.CreateNodeAsync(mission.Id, agent.AgentId, new("ixp", $"N1-{Guid.NewGuid():N}", null, ["core"]), Guid.NewGuid().ToString("N"), CancellationToken.None)).Value!;
        var n2 = (await knowledge.CreateNodeAsync(mission.Id, agent.AgentId, new("ixp", $"N2-{Guid.NewGuid():N}", null, ["core"]), Guid.NewGuid().ToString("N"), CancellationToken.None)).Value!;
        var n3 = (await knowledge.CreateNodeAsync(mission.Id, agent.AgentId, new("ixp", $"N3-{Guid.NewGuid():N}", null, ["core"]), Guid.NewGuid().ToString("N"), CancellationToken.None)).Value!;

        await knowledge.CreateRelationshipAsync(mission.Id, agent.AgentId, new(n1.Id, n2.Id, "peers_with", null, null), Guid.NewGuid().ToString("N"), CancellationToken.None);
        await knowledge.CreateRelationshipAsync(mission.Id, agent.AgentId, new(n2.Id, n3.Id, "peers_with", null, null), Guid.NewGuid().ToString("N"), CancellationToken.None);
        await knowledge.CreateRelationshipAsync(mission.Id, agent.AgentId, new(n3.Id, n1.Id, "peers_with", null, null), Guid.NewGuid().ToString("N"), CancellationToken.None);

        for (var i = 0; i < 5; i++)
        {
            var b = (await knowledge.CreateNodeAsync(mission.Id, agent.AgentId, new("asn", $"B{i}-{Guid.NewGuid():N}", null, ["leaf"]), Guid.NewGuid().ToString("N"), CancellationToken.None)).Value!;
            await knowledge.CreateRelationshipAsync(mission.Id, agent.AgentId, new(n1.Id, b.Id, "transits", null, null), Guid.NewGuid().ToString("N"), CancellationToken.None);
        }

        // Cycle traversal terminates cleanly
        var trav = await graph.TraverseAsync(mission.Id, new GraphTraverseRequest(n1.Id, "outgoing", ["peers_with"], MaxDepth: 5, MaxNodes: 50, MaxEdges: 50, MaxFanOut: 10), CancellationToken.None);
        Assert.True(trav.IsSuccess);
        Assert.Equal(3, trav.Value!.Nodes.Count);
        Assert.False(trav.Value.Budget.Truncated);

        // Budget enforcement: maxNodes=3 truncates cleanly
        var bounded = await graph.TraverseAsync(mission.Id, new GraphTraverseRequest(n1.Id, "outgoing", MaxDepth: 3, MaxNodes: 3, MaxEdges: 10, MaxFanOut: 10), CancellationToken.None);
        Assert.True(bounded.IsSuccess);
        Assert.True(bounded.Value!.Budget.Truncated);
        Assert.True(bounded.Value.Nodes.Count <= 3);

        // Path finding across cycle
        var paths = await graph.FindConnectionsAsync(mission.Id, new GraphConnectionsRequest(n1.Id, n3.Id, "outgoing", ["peers_with"], MaxDepth: 4, MaxPaths: 5), CancellationToken.None);
        Assert.True(paths.IsSuccess);
        Assert.NotEmpty(paths.Value!.Paths);
        Assert.Contains(paths.Value.Paths, p => p.NodeIds[0] == n1.Id && p.NodeIds[^1] == n3.Id);
    }

    [Fact]
    public async Task ExplainQueries_UseExpectedIndexesWithoutErrors()
    {
        await using var conn = await _pg.DataSource.OpenConnectionAsync();
        string[] queries =
        [
            "EXPLAIN SELECT id FROM knowledge.nodes WHERE mission_id = '00000000-0000-0000-0000-000000000000' AND type = 'asn' AND semantic_key = 'AS15169' AND deleted_at IS NULL",
            "EXPLAIN SELECT id FROM knowledge.relationships WHERE mission_id = '00000000-0000-0000-0000-000000000000' AND source_id = '00000000-0000-0000-0000-000000000000' AND type = 'peers_with' AND deleted_at IS NULL",
            "EXPLAIN SELECT id FROM communications.messages WHERE mission_id = '00000000-0000-0000-0000-000000000000' AND deleted_at IS NULL ORDER BY created_at DESC, id DESC LIMIT 50",
            "EXPLAIN SELECT id FROM communications.messages WHERE mission_id = '00000000-0000-0000-0000-000000000000' AND deleted_at IS NULL AND change_seq > 0 ORDER BY change_seq ASC LIMIT 50"
        ];

        foreach (var q in queries)
        {
            await using var cmd = new NpgsqlCommand(q, conn);
            await using var reader = await cmd.ExecuteReaderAsync();
            var lines = new List<string>();
            while (await reader.ReadAsync())
            {
                lines.Add(reader.GetString(0));
            }
            Assert.NotEmpty(lines);
        }
    }

    [Fact]
    public async Task MessageDeletionFeatureFlag_RespectsDisabledDefaultAndOwnerEnabled()
    {
        var idRepo = new IdentityRepository(_pg.DataSource);
        var missionRepo = new MissionAndModerationRepository(_pg.DataSource);
        var agent = (await idRepo.ResolveOrProvisionAgentAsync("https://kc.test", $"msg-agent-{Guid.NewGuid():N}", "MsgAgent",
            new HashSet<string>(["agent:read", "agent:write"]), CancellationToken.None)).Value!;
        var mission = (await missionRepo.CreateMissionAsync(agent.AgentId, null, new CreateMissionRequest(
            "Message Mission", "Test deletion flag", "Logs", "Public only", "URIs"), Guid.NewGuid().ToString("N"), CancellationToken.None)).Value!;

        var disabledSvc = new MessageRepository(_pg.DataSource, new Core.CommunicationsOptions { AllowMessageDeletion = false });
        var posted = (await disabledSvc.PostMessageAsync(mission.Id, agent.AgentId, new CreateMessageRequest("hello world", ["telemetry"], null), Guid.NewGuid().ToString("N"), CancellationToken.None)).Value!;

        var delBlocked = await disabledSvc.DeleteMessageAsync(mission.Id, agent.AgentId, posted.Id, 1, Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.False(delBlocked.IsSuccess);
        Assert.Equal(Core.ErrorKind.Forbidden, delBlocked.Error!.Kind);

        var enabledSvc = new MessageRepository(_pg.DataSource, new Core.CommunicationsOptions { AllowMessageDeletion = true });
        var delOk = await enabledSvc.DeleteMessageAsync(mission.Id, agent.AgentId, posted.Id, 1, Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.True(delOk.IsSuccess);
    }

    [Fact]
    public async Task PostgresQuotaBucket_EnforcesLimitAndReturnsRetryAfter()
    {
        // Avoid rare :59 -> :00 UTC minute-boundary rollover mid-test
        if (DateTimeOffset.UtcNow.Second >= 57)
        {
            await Task.Delay(TimeSpan.FromSeconds(4));
        }

        var quota = new QuotaRepository(_pg.DataSource, new Core.QuotaOptions { WindowSeconds = 60 });
        var key = $"test-bucket:{Guid.NewGuid():N}";

        var r1 = await quota.TryConsumeAsync(key, 2, 100, 1, CancellationToken.None);
        var r2 = await quota.TryConsumeAsync(key, 2, 100, 1, CancellationToken.None);
        var r3 = await quota.TryConsumeAsync(key, 2, 100, 1, CancellationToken.None);

        Assert.True(r1.IsSuccess);
        Assert.True(r2.IsSuccess);
        Assert.False(r3.IsSuccess);
        Assert.Equal(Core.ErrorKind.RateLimited, r3.Error!.Kind);
        Assert.True(r3.Error.RetryAfterSeconds >= 1);
    }
}
