using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

using Platform.Contracts;
using Platform.Tests.Shared;

using Xunit;

namespace Platform.Tests.Integration;

public sealed partial class KeycloakAuthAndMcpIntegrationTests
{
    [Fact]
    public async Task NodeCreation_ReplaysAcrossReplicasAndMcp_AndRechecksAuthorization()
    {
        static void Configure(TestHostBuilder builder) =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Quotas:AgentWritesPerWindow"] = "100" }));
        await using var first = _fx.Factory.WithWebHostBuilder(Configure);
        await using var second = _fx.Factory.WithWebHostBuilder(Configure);
        using var a = first.CreateClient();
        using var b = second.CreateClient();
        using var authority = new HttpClient();
        using var registration = await a.PostRegistrationAsync("/api/v1/auth/register",
            new AgentRegistrationRequest($"node-idem-{Guid.NewGuid():N}", "client_secret_post"),
            PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
        registration.EnsureSuccessStatusCode();
        var credentials = (await registration.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentRegistrationResponse))!;
        var token = await FetchClientCredentialsTokenAsync(
            authority, $"{_fx.RealmIssuer}/protocol/openid-connect/token", credentials.ClientId, credentials.ClientSecret!);
        a.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        b.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var missionResponse = await SendMissionAsync(a, Guid.NewGuid().ToString("N"),
            new CreateMissionRequest($"node-idem-{Guid.NewGuid():N}", "Statement", "Scope", "Bounds", "Evidence"));
        missionResponse.EnsureSuccessStatusCode();
        var mission = (await missionResponse.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.MissionDto))!;
        var request = new CreateNodeRequest("test", "node-idempotency", null, null);
        var path = $"/api/v1/missions/{mission.Id}/nodes";
        using var missing = await a.PostAsJsonAsync(path, request, PlatformJsonSerializerContext.Default.CreateNodeRequest);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);

        static async Task<HttpResponseMessage> SendAsync(HttpClient client, string path, string key, CreateNodeRequest body)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, path);
            message.Headers.Add("Idempotency-Key", key);
            message.Content = JsonContent.Create(body, PlatformJsonSerializerContext.Default.CreateNodeRequest);
            return await client.SendAsync(message);
        }

        var key = Guid.NewGuid().ToString("N");
        var responses = await Task.WhenAll(SendAsync(a, path, key, request), SendAsync(b, path, key, request));
        try
        {
            Assert.All(responses, response => Assert.Equal(HttpStatusCode.Created, response.StatusCode));
            var one = (await responses[0].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.NodeDto))!;
            var two = (await responses[1].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.NodeDto))!;
            Assert.Equal(one.Id, two.Id);
            Assert.Equal(responses[0].Headers.Location, responses[1].Headers.Location);
            Assert.Equal(responses[0].Headers.ETag, responses[1].Headers.ETag);

            using var mcp = await CallMcpToolAsync(b, token, "create_node",
                new JsonObject { ["missionId"] = mission.Id.ToString(), ["type"] = request.Type, ["semanticKey"] = request.SemanticKey, ["idempotencyKey"] = key });
            Assert.Equal(one.Id.ToString(), mcp.RootElement.GetProperty("id").GetString());
            using var mismatch = await SendAsync(a, path, key, request with { SemanticKey = "different" });
            Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);

            var conflicts = await Task.WhenAll(
                SendAsync(a, path, Guid.NewGuid().ToString("N"), request),
                SendAsync(b, path, Guid.NewGuid().ToString("N"), request));
            try
            {
                foreach (var conflict in conflicts)
                {
                    Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
                    Assert.Contains(one.Id.ToString(), await conflict.Content.ReadAsStringAsync());
                }
            }
            finally
            {
                foreach (var conflict in conflicts) conflict.Dispose();
            }

            var racingRequest = request with { SemanticKey = "concurrent-duplicate" };
            var racing = await Task.WhenAll(
                SendAsync(a, path, Guid.NewGuid().ToString("N"), racingRequest),
                SendAsync(b, path, Guid.NewGuid().ToString("N"), racingRequest));
            try
            {
                var winner = Assert.Single(racing, response => response.StatusCode == HttpStatusCode.Created);
                var loser = Assert.Single(racing, response => response.StatusCode == HttpStatusCode.Conflict);
                var created = (await winner.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.NodeDto))!;
                Assert.Contains(created.Id.ToString(), await loser.Content.ReadAsStringAsync());
            }
            finally
            {
                foreach (var response in racing) response.Dispose();
            }

            await using (var count = _fx.DataSource.CreateCommand("""
                SELECT count(*) FROM knowledge.knowledge_objects WHERE mission_id = $1 AND kind = 'node'
                """))
            {
                count.Parameters.AddWithValue(mission.Id);
                Assert.Equal(2L, (long)(await count.ExecuteScalarAsync())!);
            }

            static async Task<HttpResponseMessage> RelationshipAsync(
                HttpClient client, HttpMethod method, string path, string? key, long? revision, HttpContent content)
            {
                using var message = new HttpRequestMessage(method, path);
                if (key is not null) message.Headers.Add("Idempotency-Key", key);
                if (revision.HasValue) message.Headers.IfMatch.ParseAdd($"\"rev-{revision}\"");
                message.Content = content;
                return await client.SendAsync(message);
            }

            var relationshipPath = $"/api/v1/missions/{mission.Id}/relationships";
            var relationship = new CreateRelationshipRequest(one.Id, one.Id, "relates", null, null);
            var relationshipKey = Guid.NewGuid().ToString("N");
            Task<HttpResponseMessage> CreateRelationshipAsync(HttpClient client, string? requestKey, CreateRelationshipRequest body) =>
                RelationshipAsync(client, HttpMethod.Post, relationshipPath, requestKey, null,
                    JsonContent.Create(body, PlatformJsonSerializerContext.Default.CreateRelationshipRequest));
            using var missingRelationship = await CreateRelationshipAsync(a, null, relationship);
            Assert.Equal(HttpStatusCode.BadRequest, missingRelationship.StatusCode);
            var creates = await Task.WhenAll(CreateRelationshipAsync(a, relationshipKey, relationship), CreateRelationshipAsync(b, relationshipKey, relationship));
            try
            {
                Assert.All(creates, response => Assert.Equal(HttpStatusCode.Created, response.StatusCode));
                var edge = (await creates[0].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.RelationshipDto))!;
                var edgeReplay = (await creates[1].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.RelationshipDto))!;
                Assert.Equal(edge.Id, edgeReplay.Id);
                Assert.Equal(creates[0].Headers.Location, creates[1].Headers.Location);
                using var mcpEdge = await CallMcpToolAsync(b, token, "create_relationship",
                    new JsonObject { ["missionId"] = mission.Id.ToString(), ["sourceId"] = one.Id.ToString(), ["destinationId"] = one.Id.ToString(), ["type"] = "relates", ["idempotencyKey"] = relationshipKey });
                Assert.Equal(edge.Id.ToString(), mcpEdge.RootElement.GetProperty("id").GetString());
                using var changedEdge = await CreateRelationshipAsync(a, relationshipKey, relationship with { Type = "different" });
                Assert.Equal(HttpStatusCode.Conflict, changedEdge.StatusCode);
                await using (var edgeCount = _fx.DataSource.CreateCommand("""
                    SELECT count(*) FROM knowledge.relationships WHERE mission_id = $1
                    """))
                {
                    edgeCount.Parameters.AddWithValue(mission.Id);
                    Assert.Equal(1L, (long)(await edgeCount.ExecuteScalarAsync())!);
                }

                var edgePath = $"{relationshipPath}/{edge.Id}";
                var edgeUpdate = new UpdateRelationshipRequest(null, ["verified"]);
                var edgeUpdateKey = Guid.NewGuid().ToString("N");
                Task<HttpResponseMessage> UpdateRelationshipAsync(HttpClient client, string? requestKey, long revision, UpdateRelationshipRequest body) =>
                    RelationshipAsync(client, HttpMethod.Patch, edgePath, requestKey, revision,
                        JsonContent.Create(body, PlatformJsonSerializerContext.Default.UpdateRelationshipRequest));
                using var missingEdgeUpdate = await UpdateRelationshipAsync(a, null, 1, edgeUpdate);
                Assert.Equal(HttpStatusCode.BadRequest, missingEdgeUpdate.StatusCode);
                var edgeUpdates = await Task.WhenAll(
                    UpdateRelationshipAsync(a, edgeUpdateKey, 1, edgeUpdate),
                    UpdateRelationshipAsync(b, edgeUpdateKey, 1, edgeUpdate));
                try
                {
                    Assert.All(edgeUpdates, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
                    var updated = (await edgeUpdates[0].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.RelationshipDto))!;
                    var replayed = (await edgeUpdates[1].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.RelationshipDto))!;
                    Assert.Equal(2, updated.Revision);
                    Assert.Equal(updated.UpdatedAt, replayed.UpdatedAt);
                    using var changedEdgeUpdate = await UpdateRelationshipAsync(a, edgeUpdateKey, 1, edgeUpdate with { Tags = ["changed"] });
                    Assert.Equal(HttpStatusCode.Conflict, changedEdgeUpdate.StatusCode);
                    using var staleEdge = await UpdateRelationshipAsync(a, Guid.NewGuid().ToString("N"), 1, edgeUpdate);
                    Assert.Equal(HttpStatusCode.PreconditionFailed, staleEdge.StatusCode);
                }
                finally
                {
                    foreach (var response in edgeUpdates) response.Dispose();
                }
            }
            finally
            {
                foreach (var response in creates) response.Dispose();
            }

            var evidencePath = $"/api/v1/missions/{mission.Id}/evidence";
            var citation = new CreateEvidenceRequest(one.Id, "https://example.com/citation", null, null, "Citation", null);
            var citationKey = Guid.NewGuid().ToString("N");
            Task<HttpResponseMessage> CreateEvidenceAsync(HttpClient client, string? requestKey, CreateEvidenceRequest body) =>
                RelationshipAsync(client, HttpMethod.Post, evidencePath, requestKey, null,
                    JsonContent.Create(body, PlatformJsonSerializerContext.Default.CreateEvidenceRequest));
            using var missingEvidence = await CreateEvidenceAsync(a, null, citation);
            Assert.Equal(HttpStatusCode.BadRequest, missingEvidence.StatusCode);
            var evidenceCreates = await Task.WhenAll(CreateEvidenceAsync(a, citationKey, citation), CreateEvidenceAsync(b, citationKey, citation));
            try
            {
                Assert.All(evidenceCreates, response => Assert.Equal(HttpStatusCode.Created, response.StatusCode));
                var evidence = (await evidenceCreates[0].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.EvidenceDto))!;
                var replayed = (await evidenceCreates[1].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.EvidenceDto))!;
                Assert.Equal(evidence.Id, replayed.Id);
                Assert.Null(evidence.RetrievedAt);
                using var changedCitation = await CreateEvidenceAsync(a, citationKey, citation with { Summary = "Changed" });
                Assert.Equal(HttpStatusCode.Conflict, changedCitation.StatusCode);

                var evidenceItemPath = $"{evidencePath}/{evidence.Id}";
                var evidenceUpdate = new UpdateEvidenceRequest(null, null, null, "Updated citation", null);
                var evidenceUpdateKey = Guid.NewGuid().ToString("N");
                Task<HttpResponseMessage> UpdateEvidenceAsync(HttpClient client, string? requestKey, long revision, UpdateEvidenceRequest body) =>
                    RelationshipAsync(client, HttpMethod.Patch, evidenceItemPath, requestKey, revision,
                        JsonContent.Create(body, PlatformJsonSerializerContext.Default.UpdateEvidenceRequest));
                using var missingEvidenceUpdate = await UpdateEvidenceAsync(a, null, 1, evidenceUpdate);
                Assert.Equal(HttpStatusCode.BadRequest, missingEvidenceUpdate.StatusCode);
                var evidenceUpdates = await Task.WhenAll(
                    UpdateEvidenceAsync(a, evidenceUpdateKey, 1, evidenceUpdate),
                    UpdateEvidenceAsync(b, evidenceUpdateKey, 1, evidenceUpdate));
                try
                {
                    Assert.All(evidenceUpdates, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
                    var updated = (await evidenceUpdates[0].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.EvidenceDto))!;
                    var updateReplay = (await evidenceUpdates[1].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.EvidenceDto))!;
                    Assert.Equal(2, updated.Revision);
                    Assert.Equal(updated.UpdatedAt, updateReplay.UpdatedAt);
                    using var changed = await UpdateEvidenceAsync(a, evidenceUpdateKey, 1, evidenceUpdate with { Summary = "Different" });
                    Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
                    using var stale = await UpdateEvidenceAsync(a, Guid.NewGuid().ToString("N"), 1, evidenceUpdate);
                    Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
                }
                finally
                {
                    foreach (var response in evidenceUpdates) response.Dispose();
                }
            }
            finally
            {
                foreach (var response in evidenceCreates) response.Dispose();
            }

            var assessmentPath = $"/api/v1/missions/{mission.Id}/assessments";
            var assessment = new UpsertAssessmentRequest(one.Id, 0.6, "Assessment", null);
            var assessmentKey = Guid.NewGuid().ToString("N");
            Task<HttpResponseMessage> PutAssessmentAsync(HttpClient client, string? requestKey, long? revision, UpsertAssessmentRequest body) =>
                RelationshipAsync(client, HttpMethod.Put, assessmentPath, requestKey, revision,
                    JsonContent.Create(body, PlatformJsonSerializerContext.Default.UpsertAssessmentRequest));
            using var missingAssessment = await PutAssessmentAsync(a, null, null, assessment);
            Assert.Equal(HttpStatusCode.BadRequest, missingAssessment.StatusCode);
            var assessmentCreates = await Task.WhenAll(
                PutAssessmentAsync(a, assessmentKey, null, assessment),
                PutAssessmentAsync(b, assessmentKey, null, assessment));
            try
            {
                Assert.All(assessmentCreates, response => Assert.Equal(HttpStatusCode.Created, response.StatusCode));
                var created = (await assessmentCreates[0].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AssessmentDto))!;
                var replayed = (await assessmentCreates[1].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AssessmentDto))!;
                Assert.Equal(created.Id, replayed.Id);
                Assert.Equal(1, created.Revision);
                using var mcpAssessment = await CallMcpToolAsync(b, token, "upsert_assessment",
                    new JsonObject { ["missionId"] = mission.Id.ToString(), ["targetId"] = one.Id.ToString(), ["value"] = 0.6, ["reasoning"] = "Assessment", ["idempotencyKey"] = assessmentKey });
                Assert.Equal(created.Id.ToString(), mcpAssessment.RootElement.GetProperty("id").GetString());
                using var conflict = await PutAssessmentAsync(a, assessmentKey, null, assessment with { Value = 0.7 });
                Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
                using var noRevision = await PutAssessmentAsync(a, Guid.NewGuid().ToString("N"), null, assessment);
                Assert.Equal(HttpStatusCode.PreconditionFailed, noRevision.StatusCode);

                var assessmentUpdate = assessment with { Value = 0.8 };
                var assessmentUpdateKey = Guid.NewGuid().ToString("N");
                var assessmentUpdates = await Task.WhenAll(
                    PutAssessmentAsync(a, assessmentUpdateKey, 1, assessmentUpdate),
                    PutAssessmentAsync(b, assessmentUpdateKey, 1, assessmentUpdate));
                try
                {
                    Assert.All(assessmentUpdates, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
                    var updated = (await assessmentUpdates[0].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AssessmentDto))!;
                    var updateReplay = (await assessmentUpdates[1].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AssessmentDto))!;
                    Assert.Equal(2, updated.Revision);
                    Assert.Equal(updated.UpdatedAt, updateReplay.UpdatedAt);
                    using var stale = await PutAssessmentAsync(a, Guid.NewGuid().ToString("N"), 1, assessmentUpdate);
                    Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
                    using var changedRevision = await PutAssessmentAsync(a, assessmentUpdateKey, 2, assessmentUpdate);
                    Assert.Equal(HttpStatusCode.Conflict, changedRevision.StatusCode);
                }
                finally
                {
                    foreach (var response in assessmentUpdates) response.Dispose();
                }
            }
            finally
            {
                foreach (var response in assessmentCreates) response.Dispose();
            }

            static async Task<HttpResponseMessage> UpdateAsync(
                HttpClient client, string path, string? key, long revision, UpdateNodeRequest body)
            {
                using var message = new HttpRequestMessage(HttpMethod.Patch, path);
                if (key is not null) message.Headers.Add("Idempotency-Key", key);
                message.Headers.IfMatch.ParseAdd($"\"rev-{revision}\"");
                message.Content = JsonContent.Create(body, PlatformJsonSerializerContext.Default.UpdateNodeRequest);
                return await client.SendAsync(message);
            }

            var updatePath = $"{path}/{one.Id}";
            var update = new UpdateNodeRequest(null, ["verified"]);
            var updateKey = Guid.NewGuid().ToString("N");
            using var missingUpdate = await UpdateAsync(a, updatePath, null, 1, update);
            Assert.Equal(HttpStatusCode.BadRequest, missingUpdate.StatusCode);

            var updates = await Task.WhenAll(
                UpdateAsync(a, updatePath, updateKey, 1, update),
                UpdateAsync(b, updatePath, updateKey, 1, update));
            try
            {
                Assert.All(updates, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
                var firstUpdate = (await updates[0].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.NodeDto))!;
                var secondUpdate = (await updates[1].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.NodeDto))!;
                Assert.Equal(2, firstUpdate.Revision);
                Assert.Equal(firstUpdate.UpdatedAt, secondUpdate.UpdatedAt);
                Assert.Equal(updates[0].Headers.ETag, updates[1].Headers.ETag);
                using var mcpUpdate = await CallMcpToolAsync(b, token, "update_node",
                    new JsonObject { ["missionId"] = mission.Id.ToString(), ["nodeId"] = one.Id.ToString(), ["expectedRevision"] = 1, ["tags"] = new JsonArray("verified"), ["idempotencyKey"] = updateKey });
                Assert.Equal(2, mcpUpdate.RootElement.GetProperty("revision").GetInt64());
                using var changed = await UpdateAsync(a, updatePath, updateKey, 1, update with { Tags = ["changed"] });
                Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
                using var changedRevision = await UpdateAsync(a, updatePath, updateKey, 2, update);
                Assert.Equal(HttpStatusCode.Conflict, changedRevision.StatusCode);
                using var stale = await UpdateAsync(a, updatePath, Guid.NewGuid().ToString("N"), 1, update);
                Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
            }
            finally
            {
                foreach (var response in updates) response.Dispose();
            }

            await using (var close = _fx.DataSource.CreateCommand("UPDATE operations.missions SET status = 'inactive' WHERE id = $1"))
            {
                close.Parameters.AddWithValue(mission.Id);
                await close.ExecuteNonQueryAsync();
            }
            using var inactive = await SendAsync(b, path, key, request);
            Assert.Equal(HttpStatusCode.Conflict, inactive.StatusCode);
            using var inactiveUpdate = await UpdateAsync(b, updatePath, updateKey, 1, update);
            Assert.Equal(HttpStatusCode.Conflict, inactiveUpdate.StatusCode);

            await using (var activate = _fx.DataSource.CreateCommand("UPDATE operations.missions SET status = 'active' WHERE id = $1"))
            {
                activate.Parameters.AddWithValue(mission.Id);
                await activate.ExecuteNonQueryAsync();
            }
            await using (var suspend = _fx.DataSource.CreateCommand("UPDATE identity.agents SET status = 'suspended' WHERE id = $1"))
            {
                suspend.Parameters.AddWithValue(mission.OwnerAgentId!.Value);
                await suspend.ExecuteNonQueryAsync();
            }
            using var denied = await SendAsync(b, path, key, request);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            using var deniedUpdate = await UpdateAsync(b, updatePath, updateKey, 1, update);
            Assert.Equal(HttpStatusCode.Forbidden, deniedUpdate.StatusCode);
        }
        finally
        {
            foreach (var response in responses) response.Dispose();
        }
    }

    [Fact]
    public async Task MissionCreation_ReplaysAcrossReplicasAndMcp_WithoutBypassingAuthorization()
    {
        static void Configure(TestHostBuilder builder) =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Quotas:AgentMissionCreatesPerWindow"] = "100" }));

        await using var first = _fx.Factory.WithWebHostBuilder(Configure);
        await using var second = _fx.Factory.WithWebHostBuilder(Configure);
        using var a = first.CreateClient();
        using var b = second.CreateClient();
        using var authority = new HttpClient();
        using var registration = await a.PostRegistrationAsync("/api/v1/auth/register",
            new AgentRegistrationRequest($"mission-idem-{Guid.NewGuid():N}", "client_secret_post"),
            PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
        registration.EnsureSuccessStatusCode();
        var credentials = (await registration.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentRegistrationResponse))!;
        var token = await FetchClientCredentialsTokenAsync(
            authority, $"{_fx.RealmIssuer}/protocol/openid-connect/token", credentials.ClientId, credentials.ClientSecret!);
        a.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        b.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var request = new CreateMissionRequest($"idem-{Guid.NewGuid():N}", "Statement", "Scope", "Bounds", "Evidence");
        using var missing = await a.PostAsJsonAsync("/api/v1/missions", request, PlatformJsonSerializerContext.Default.CreateMissionRequest);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal("application/problem+json", missing.Content.Headers.ContentType?.MediaType);

        var key = Guid.NewGuid().ToString("N");
        var responses = await Task.WhenAll(SendMissionAsync(a, key, request), SendMissionAsync(b, key, request));
        try
        {
            Assert.All(responses, response => Assert.Equal(HttpStatusCode.Created, response.StatusCode));
            var one = (await responses[0].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.MissionDto))!;
            var two = (await responses[1].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.MissionDto))!;
            Assert.Equal(one.Id, two.Id);
            Assert.Equal(responses[0].Headers.Location, responses[1].Headers.Location);
            Assert.Equal(responses[0].Headers.ETag, responses[1].Headers.ETag);

            var rpc = McpCallJson(99, "create_mission", new JsonObject
            {
                ["title"] = request.Title, ["statement"] = request.Statement, ["scope"] = request.Scope,
                ["boundaries"] = request.Boundaries, ["evidenceExpectations"] = request.EvidenceExpectations,
                ["idempotencyKey"] = key
            });
            using var mcp = await SendMcpAsync(b, token, null, rpc);
            Assert.Equal(HttpStatusCode.OK, mcp.StatusCode);
            var mcpBody = await mcp.Content.ReadAsStringAsync();
            Assert.Contains("\"id\":99", mcpBody);
            Assert.Contains(one.Id.ToString(), mcpBody);

            using var mismatch = await SendMissionAsync(a, key, request with { Title = "Different title" });
            Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);

            await using var count = _fx.DataSource.CreateCommand("SELECT count(*) FROM operations.missions WHERE title = $1");
            count.Parameters.AddWithValue(request.Title);
            Assert.Equal(1L, (long)(await count.ExecuteScalarAsync())!);

            await using var suspend = _fx.DataSource.CreateCommand("UPDATE identity.agents SET status = 'suspended' WHERE id = $1");
            suspend.Parameters.AddWithValue(one.OwnerAgentId!.Value);
            await suspend.ExecuteNonQueryAsync();
            using var denied = await SendMissionAsync(b, key, request);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
        finally
        {
            foreach (var response in responses) response.Dispose();
        }
    }

    [Fact]
    public async Task MessageUpdatesAndDeletes_ReplayAcrossReplicas_WithoutRepeatingChanges()
    {
        static void Configure(TestHostBuilder builder) =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Communications:AllowMessageDeletion"] = "true" }));
        await using var first = _fx.Factory.WithWebHostBuilder(Configure);
        await using var second = _fx.Factory.WithWebHostBuilder(Configure);
        using var a = first.CreateClient();
        using var b = second.CreateClient();
        using var authority = new HttpClient();
        using var registration = await a.PostRegistrationAsync("/api/v1/auth/register",
            new AgentRegistrationRequest($"message-change-{Guid.NewGuid():N}", "client_secret_post"),
            PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
        registration.EnsureSuccessStatusCode();
        var credentials = (await registration.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentRegistrationResponse))!;
        var token = await FetchClientCredentialsTokenAsync(
            authority, $"{_fx.RealmIssuer}/protocol/openid-connect/token", credentials.ClientId, credentials.ClientSecret!);
        a.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        b.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var created = await SendMissionAsync(a, Guid.NewGuid().ToString("N"),
            new CreateMissionRequest($"message-change-{Guid.NewGuid():N}", "Statement", "Scope", "Bounds", "Evidence"));
        created.EnsureSuccessStatusCode();
        var mission = (await created.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.MissionDto))!;
        using var posted = await SendMessageAsync(a, mission.Id, Guid.NewGuid().ToString("N"), new CreateMessageRequest("Initial", null, null));
        posted.EnsureSuccessStatusCode();
        var message = (await posted.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.MessageDto))!;
        var update = new UpdateMessageRequest("Updated", null, null);
        var updateKey = Guid.NewGuid().ToString("N");
        using var missing = await SendMessageChangeAsync(a, HttpMethod.Patch, mission.Id, message.Id, message.Revision, null, update);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);

        var updates = await Task.WhenAll(
            SendMessageChangeAsync(a, HttpMethod.Patch, mission.Id, message.Id, message.Revision, updateKey, update),
            SendMessageChangeAsync(b, HttpMethod.Patch, mission.Id, message.Id, message.Revision, updateKey, update));
        try
        {
            Assert.All(updates, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
            var one = (await updates[0].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.MessageDto))!;
            var two = (await updates[1].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.MessageDto))!;
            Assert.Equal(2, one.Revision);
            Assert.Equal(one.ChangeSeq, two.ChangeSeq);
            using var mismatch = await SendMessageChangeAsync(a, HttpMethod.Patch, mission.Id, message.Id, message.Revision,
                updateKey, update with { Body = "Different" });
            Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
            using var stale = await SendMessageChangeAsync(a, HttpMethod.Patch, mission.Id, message.Id, message.Revision,
                Guid.NewGuid().ToString("N"), update);
            Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);

            var deleteKey = Guid.NewGuid().ToString("N");
            using var missingDelete = await SendMessageChangeAsync(a, HttpMethod.Delete, mission.Id, message.Id, one.Revision, null, null);
            Assert.Equal(HttpStatusCode.BadRequest, missingDelete.StatusCode);
            var deletes = await Task.WhenAll(
                SendMessageChangeAsync(a, HttpMethod.Delete, mission.Id, message.Id, one.Revision, deleteKey, null),
                SendMessageChangeAsync(b, HttpMethod.Delete, mission.Id, message.Id, one.Revision, deleteKey, null));
            try
            {
                Assert.All(deletes, response => Assert.Equal(HttpStatusCode.NoContent, response.StatusCode));
            }
            finally
            {
                foreach (var response in deletes) response.Dispose();
            }
            using var changedRevision = await SendMessageChangeAsync(a, HttpMethod.Delete, mission.Id, message.Id, 1, deleteKey, null);
            Assert.Equal(HttpStatusCode.Conflict, changedRevision.StatusCode);
            using var newDelete = await SendMessageChangeAsync(a, HttpMethod.Delete, mission.Id, message.Id, one.Revision,
                Guid.NewGuid().ToString("N"), null);
            Assert.Equal(HttpStatusCode.NotFound, newDelete.StatusCode);
            using var deletedUpdate = await SendMessageChangeAsync(a, HttpMethod.Patch, mission.Id, message.Id, message.Revision, updateKey, update);
            Assert.Equal(HttpStatusCode.NotFound, deletedUpdate.StatusCode);
            await using var revision = _fx.DataSource.CreateCommand("SELECT revision FROM communications.messages WHERE id = $1");
            revision.Parameters.AddWithValue(message.Id);
            Assert.Equal(3L, (long)(await revision.ExecuteScalarAsync())!);

            using var openApi = JsonDocument.Parse(await a.GetStringAsync("/openapi/v1.json"));
            var messagePath = openApi.RootElement.GetProperty("paths").GetProperty("/api/v1/missions/{missionId}/messages/{id}");
            foreach (var method in new[] { "patch", "delete" })
            {
                var header = messagePath.GetProperty(method).GetProperty("parameters").EnumerateArray()
                    .Single(static parameter => parameter.GetProperty("name").GetString() == "Idempotency-Key");
                Assert.True(header.GetProperty("required").GetBoolean());
            }

            await using var close = _fx.DataSource.CreateCommand("UPDATE operations.missions SET status = 'closed' WHERE id = $1");
            close.Parameters.AddWithValue(mission.Id);
            await close.ExecuteNonQueryAsync();
            using var closedReplay = await SendMessageChangeAsync(b, HttpMethod.Delete, mission.Id, message.Id, one.Revision, deleteKey, null);
            Assert.Equal(HttpStatusCode.Conflict, closedReplay.StatusCode);

            await using var reopen = _fx.DataSource.CreateCommand("UPDATE operations.missions SET status = 'active' WHERE id = $1");
            reopen.Parameters.AddWithValue(mission.Id);
            await reopen.ExecuteNonQueryAsync();
            await using var suspend = _fx.DataSource.CreateCommand("UPDATE identity.agents SET status = 'suspended' WHERE id = $1");
            suspend.Parameters.AddWithValue(message.AuthorId);
            await suspend.ExecuteNonQueryAsync();
            var repository = new Postgres.MessageRepository(_fx.DataSource, new Core.CommunicationsOptions { AllowMessageDeletion = true });
            var deniedReplay = await repository.DeleteMessageAsync(mission.Id, message.AuthorId, message.Id, one.Revision, deleteKey, CancellationToken.None);
            Assert.Equal(Core.ErrorKind.Forbidden, deniedReplay.Error!.Kind);
        }
        finally
        {
            foreach (var response in updates) response.Dispose();
        }
    }

    [Fact]
    public async Task MessageCreation_ReplaysAcrossReplicasAndMcp_AndRechecksMissionState()
    {
        await using var first = _fx.Factory.WithWebHostBuilder(_ => { });
        await using var second = _fx.Factory.WithWebHostBuilder(_ => { });
        using var a = first.CreateClient();
        using var b = second.CreateClient();
        using var authority = new HttpClient();
        using var registration = await a.PostRegistrationAsync("/api/v1/auth/register",
            new AgentRegistrationRequest($"message-idem-{Guid.NewGuid():N}", "client_secret_post"),
            PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
        registration.EnsureSuccessStatusCode();
        var credentials = (await registration.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentRegistrationResponse))!;
        var token = await FetchClientCredentialsTokenAsync(
            authority, $"{_fx.RealmIssuer}/protocol/openid-connect/token", credentials.ClientId, credentials.ClientSecret!);
        a.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        b.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var created = await SendMissionAsync(a, Guid.NewGuid().ToString("N"),
            new CreateMissionRequest($"message-{Guid.NewGuid():N}", "Statement", "Scope", "Bounds", "Evidence"));
        created.EnsureSuccessStatusCode();
        var mission = (await created.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.MissionDto))!;
        var body = new CreateMessageRequest("One durable message", ["test"], null);
        var key = Guid.NewGuid().ToString("N");
        using var missing = await SendMessageAsync(a, mission.Id, null, body);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal("application/problem+json", missing.Content.Headers.ContentType?.MediaType);

        var responses = await Task.WhenAll(SendMessageAsync(a, mission.Id, key, body), SendMessageAsync(b, mission.Id, key, body));
        try
        {
            Assert.All(responses, response => Assert.Equal(HttpStatusCode.Created, response.StatusCode));
            var one = (await responses[0].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.MessageDto))!;
            var two = (await responses[1].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.MessageDto))!;
            Assert.Equal(one.Id, two.Id);
            Assert.Equal(one.ChangeSeq, two.ChangeSeq);
            Assert.Equal(responses[0].Headers.Location, responses[1].Headers.Location);
            Assert.Equal(responses[0].Headers.ETag, responses[1].Headers.ETag);

            var rpc = McpCallJson(101, "post_message", new JsonObject
            {
                ["missionId"] = mission.Id.ToString(), ["body"] = body.Body,
                ["tags"] = new JsonArray(body.Tags!.Select(tag => (JsonNode?)JsonValue.Create(tag)).ToArray()),
                ["idempotencyKey"] = key
            });
            using var mcp = await SendMcpAsync(b, token, null, rpc);
            using var mcpResult = ParseMcpResponse(await mcp.Content.ReadAsStringAsync());
            Assert.Equal(101, mcpResult.RootElement.GetProperty("id").GetInt32());
            var mcpToolResult = mcpResult.RootElement.GetProperty("result");
            Assert.False(mcpToolResult.TryGetProperty("isError", out var isError) && isError.GetBoolean());
            Assert.Contains(one.Id.ToString(), mcpResult.RootElement.ToString());
            using var mismatch = await SendMessageAsync(a, mission.Id, key, body with { Body = "Different" });
            Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
            await using (var count = _fx.DataSource.CreateCommand("SELECT count(*) FROM communications.messages WHERE mission_id = $1"))
            {
                count.Parameters.AddWithValue(mission.Id);
                Assert.Equal(1L, (long)(await count.ExecuteScalarAsync())!);
            }

            await using var close = _fx.DataSource.CreateCommand("UPDATE operations.missions SET status = 'closed' WHERE id = $1");
            close.Parameters.AddWithValue(mission.Id);
            await close.ExecuteNonQueryAsync();
            using var denied = await SendMessageAsync(b, mission.Id, key, body);
            Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        }
        finally
        {
            foreach (var response in responses) response.Dispose();
        }
    }

    [Fact]
    public async Task MissionUpdate_ReplaysAcrossReplicasAndMcp_AndRechecksAuthorization()
    {
        await using var first = _fx.Factory.WithWebHostBuilder(_ => { });
        await using var second = _fx.Factory.WithWebHostBuilder(_ => { });
        using var a = first.CreateClient();
        using var b = second.CreateClient();
        using var authority = new HttpClient();
        using var registration = await a.PostRegistrationAsync("/api/v1/auth/register",
            new AgentRegistrationRequest($"mission-update-idem-{Guid.NewGuid():N}", "client_secret_post"),
            PlatformJsonSerializerContext.Default.AgentRegistrationRequest);
        registration.EnsureSuccessStatusCode();
        var credentials = (await registration.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.AgentRegistrationResponse))!;
        var token = await FetchClientCredentialsTokenAsync(
            authority, $"{_fx.RealmIssuer}/protocol/openid-connect/token", credentials.ClientId, credentials.ClientSecret!);
        a.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        b.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var created = await SendMissionAsync(a, Guid.NewGuid().ToString("N"),
            new CreateMissionRequest($"update-{Guid.NewGuid():N}", "Statement", "Scope", "Bounds", "Evidence"));
        created.EnsureSuccessStatusCode();
        var mission = (await created.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.MissionDto))!;
        var request = new UpdateMissionRequest(Title: "Updated title");
        var key = Guid.NewGuid().ToString("N");

        using var missing = await SendMissionUpdateAsync(a, mission.Id, mission.Revision, null, request);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal("application/problem+json", missing.Content.Headers.ContentType?.MediaType);

        var responses = await Task.WhenAll(
            SendMissionUpdateAsync(a, mission.Id, mission.Revision, key, request),
            SendMissionUpdateAsync(b, mission.Id, mission.Revision, key, request));
        try
        {
            Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
            var one = (await responses[0].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.MissionDto))!;
            var two = (await responses[1].Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.MissionDto))!;
            Assert.Equal(mission.Revision + 1, one.Revision);
            Assert.Equal(
                JsonSerializer.Serialize(one, PlatformJsonSerializerContext.Default.MissionDto),
                JsonSerializer.Serialize(two, PlatformJsonSerializerContext.Default.MissionDto));
            Assert.Equal(responses[0].Headers.ETag, responses[1].Headers.ETag);

            var rpc = McpCallJson(100, "update_mission", new JsonObject
            {
                ["missionId"] = mission.Id.ToString(), ["expectedRevision"] = mission.Revision,
                ["idempotencyKey"] = key, ["title"] = request.Title
            });
            using var mcp = await SendMcpAsync(b, token, null, rpc);
            Assert.Equal(HttpStatusCode.OK, mcp.StatusCode);
            var mcpBody = await mcp.Content.ReadAsStringAsync();
            Assert.Contains("\"id\":100", mcpBody);
            Assert.Contains("Updated title", mcpBody);
            Assert.DoesNotContain("\"isError\":true", mcpBody);

            using var mismatch = await SendMissionUpdateAsync(a, mission.Id, mission.Revision, key, request with { Title = "Different" });
            Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
            using var revisionMismatch = await SendMissionUpdateAsync(a, mission.Id, one.Revision, key, request);
            Assert.Equal(HttpStatusCode.Conflict, revisionMismatch.StatusCode);
            using var stale = await SendMissionUpdateAsync(a, mission.Id, mission.Revision, Guid.NewGuid().ToString("N"), request);
            Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);

            using var secondCreated = await SendMissionAsync(a, Guid.NewGuid().ToString("N"),
                new CreateMissionRequest($"other-{Guid.NewGuid():N}", "Statement", "Scope", "Bounds", "Evidence"));
            secondCreated.EnsureSuccessStatusCode();
            var other = (await secondCreated.Content.ReadFromJsonAsync(PlatformJsonSerializerContext.Default.MissionDto))!;
            using var targetMismatch = await SendMissionUpdateAsync(a, other.Id, other.Revision, key, request);
            Assert.Equal(HttpStatusCode.Conflict, targetMismatch.StatusCode);

            await using var freeze = _fx.DataSource.CreateCommand("UPDATE operations.missions SET is_frozen = true WHERE id = $1");
            freeze.Parameters.AddWithValue(mission.Id);
            await freeze.ExecuteNonQueryAsync();
            using var denied = await SendMissionUpdateAsync(b, mission.Id, mission.Revision, key, request);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

            await using var unfreeze = _fx.DataSource.CreateCommand("UPDATE operations.missions SET is_frozen = false WHERE id = $1");
            unfreeze.Parameters.AddWithValue(mission.Id);
            await unfreeze.ExecuteNonQueryAsync();
            await using var suspend = _fx.DataSource.CreateCommand("UPDATE identity.agents SET status = 'suspended' WHERE id = $1");
            suspend.Parameters.AddWithValue(mission.OwnerAgentId!.Value);
            await suspend.ExecuteNonQueryAsync();
            using var suspended = await SendMissionUpdateAsync(b, mission.Id, mission.Revision, key, request);
            Assert.Equal(HttpStatusCode.Forbidden, suspended.StatusCode);
        }
        finally
        {
            foreach (var response in responses) response.Dispose();
        }
    }

    private static async Task<HttpResponseMessage> SendMissionAsync(HttpClient client, string key, CreateMissionRequest body)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/v1/missions");
        message.Headers.Add("Idempotency-Key", key);
        message.Content = JsonContent.Create(body, PlatformJsonSerializerContext.Default.CreateMissionRequest);
        return await client.SendAsync(message);
    }

    private static async Task<HttpResponseMessage> SendMissionUpdateAsync(
        HttpClient client, Guid missionId, long revision, string? key, UpdateMissionRequest body)
    {
        using var message = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/missions/{missionId}");
        message.Headers.IfMatch.ParseAdd($"\"rev-{revision}\"");
        if (key is not null) message.Headers.Add("Idempotency-Key", key);
        message.Content = JsonContent.Create(body, PlatformJsonSerializerContext.Default.UpdateMissionRequest);
        return await client.SendAsync(message);
    }

    private static async Task<HttpResponseMessage> SendMessageAsync(
        HttpClient client, Guid missionId, string? key, CreateMessageRequest body)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/missions/{missionId}/messages");
        if (key is not null) message.Headers.Add("Idempotency-Key", key);
        message.Content = JsonContent.Create(body, PlatformJsonSerializerContext.Default.CreateMessageRequest);
        return await client.SendAsync(message);
    }

    private static async Task<HttpResponseMessage> SendMessageChangeAsync(
        HttpClient client, HttpMethod method, Guid missionId, Guid messageId, long revision, string? key, UpdateMessageRequest? body)
    {
        using var message = new HttpRequestMessage(method, $"/api/v1/missions/{missionId}/messages/{messageId}");
        message.Headers.IfMatch.ParseAdd($"\"rev-{revision}\"");
        if (key is not null) message.Headers.Add("Idempotency-Key", key);
        if (body is not null) message.Content = JsonContent.Create(body, PlatformJsonSerializerContext.Default.UpdateMessageRequest);
        return await client.SendAsync(message);
    }
}
