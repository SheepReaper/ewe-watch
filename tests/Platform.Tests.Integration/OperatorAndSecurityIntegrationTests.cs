using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using Platform.Api.Auth;
using Platform.Contracts;
using Platform.Core;
using Platform.Tests.Shared;

using Xunit;

namespace Platform.Tests.Integration;

public sealed partial class OperatorAndSecurityIntegrationTests(KeycloakPlatformFixture fx) : IClassFixture<KeycloakPlatformFixture>
{
    private readonly KeycloakPlatformFixture _fx = fx;

    [Fact]
    public async Task OperatorConsole_RequiresAuth_EnforcesCsrf_UpdatesMissionAndWritesAuditLog()
    {
        using var unauthClient = _fx.Factory.CreateClient(new TestClientOptions { AllowAutoRedirect = false });
        var redirectResp = await unauthClient.GetAsync("/admin");
        Assert.Equal(HttpStatusCode.Redirect, redirectResp.StatusCode);
        Assert.Contains("/admin/login", redirectResp.Headers.Location?.ToString());

        // Unauthenticated API/POST calls under /admin return 401; static assets remain accessible
        Assert.Equal(HttpStatusCode.Unauthorized, (await unauthClient.GetAsync("/admin/api/graph/search")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await unauthClient.PostAsync("/admin/missions", new FormUrlEncodedContent([]))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await unauthClient.GetAsync("/admin/admin.css")).StatusCode);

        // Provision operator session cookie directly via OperatorSessionService + IIdentityService (simulating verified OIDC callback)
        using var scope = _fx.Factory.Services.CreateScope();
        var identity = scope.ServiceProvider.GetRequiredService<IIdentityService>();
        var sessions = scope.ServiceProvider.GetRequiredService<OperatorSessionService>();

        var csrf = "test-csrf-token-12345";
        var opRes = await identity.ResolveOrProvisionOperatorAsync(
            _fx.RealmIssuer, $"op-sub-{Guid.NewGuid():N}", "operator-alice", csrf, CancellationToken.None);
        Assert.True(opRes.IsSuccess);
        var cookieVal = sessions.CreateSessionCookie(opRes.Value!);

        using var opClient = _fx.Factory.CreateClient(new TestClientOptions { AllowAutoRedirect = false });
        opClient.DefaultRequestHeaders.Add("Cookie", $"{OperatorSessionService.CookieName}={cookieVal}");

        using var invalidGraphSearch = await opClient.GetAsync("/admin/api/graph/search?type=%21%21%21");
        Assert.Equal(HttpStatusCode.BadRequest, invalidGraphSearch.StatusCode);
        Assert.Equal("application/problem+json", invalidGraphSearch.Content.Headers.ContentType?.MediaType);
        using var graphProblem = JsonDocument.Parse(await invalidGraphSearch.Content.ReadAsStringAsync());
        Assert.Equal(400, graphProblem.RootElement.GetProperty("status").GetInt32());

        // Dashboard renders with strict CSP & locally bundled graph assets
        var dashResp = await opClient.GetAsync("/admin");
        Assert.Equal(HttpStatusCode.OK, dashResp.StatusCode);
        var csp = dashResp.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("script-src 'self'", csp);

        var cyJs = await opClient.GetAsync("/vendor/cytoscape.min.js");
        Assert.Equal(HttpStatusCode.OK, cyJs.StatusCode);

        // CSRF mismatch on POST /admin/missions & /admin/logout -> 403 Forbidden
        var badCsrf = await opClient.PostAsync("/admin/missions", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["csrfToken"] = "wrong-token",
            ["title"] = "Hijacked",
            ["statement"] = "x",
            ["scope"] = "x",
            ["boundaries"] = "x",
            ["evidenceExpectations"] = "x"
        }));
        Assert.Equal(HttpStatusCode.Forbidden, badCsrf.StatusCode);

        var badLogout = await opClient.PostAsync("/admin/logout", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["csrfToken"] = "wrong-token"
        }));
        Assert.Equal(HttpStatusCode.Forbidden, badLogout.StatusCode);

        // Create a mission via /admin/missions
        var createForm = new Dictionary<string, string>
        {
            ["csrfToken"] = csrf,
            ["idempotencyKey"] = Guid.NewGuid().ToString("N"),
            ["title"] = "Initial Observatory Mission",
            ["statement"] = "Initial mission statement.",
            ["scope"] = "Public BGP and OONI datasets.",
            ["boundaries"] = "No PII.",
            ["evidenceExpectations"] = "Public HTTP(S) references required.",
            ["tags"] = "bgp, ooni"
        };
        var createPost = await opClient.PostAsync("/admin/missions", new FormUrlEncodedContent(createForm));
        Assert.Equal(HttpStatusCode.Redirect, createPost.StatusCode);
        var missionLocation = createPost.Headers.Location!.ToString();
        var missionIdStr = missionLocation.Split('/').Last();
        var missionId = Guid.Parse(missionIdStr);
        using var duplicate = await opClient.PostAsync("/admin/missions", new FormUrlEncodedContent(createForm));
        Assert.Equal(HttpStatusCode.Redirect, duplicate.StatusCode);
        Assert.Equal(createPost.Headers.Location, duplicate.Headers.Location);
        await using (var audit = _fx.DataSource.CreateCommand("""
            SELECT count(*) FROM operations.operator_audit WHERE action = 'create_mission' AND target_id = $1
            """))
        {
            audit.Parameters.AddWithValue(missionId.ToString());
            Assert.Equal(1L, (long)(await audit.ExecuteScalarAsync())!);
        }

        // Post a message into the active mission and verify /admin/messages feed layout
        var agentRes = await identity.ResolveOrProvisionAgentAsync(
            _fx.RealmIssuer,
            $"msg-agent-{Guid.NewGuid():N}",
            "test-msg-agent",
            new HashSet<string>(StringComparer.Ordinal) { "agent:read", "agent:write" },
            CancellationToken.None);
        Assert.True(agentRes.IsSuccess);
        var msgSvc = scope.ServiceProvider.GetRequiredService<IMessageService>();
        var postMsgRes = await msgSvc.PostMessageAsync(
            missionId,
            agentRes.Value!.AgentId,
            new CreateMessageRequest(
                "Observed BGP route announcement for AS31483.",
                ["bgp", "ooni"],
                JsonElement.Parse("""{"source":"ris"}""")),
            Guid.NewGuid().ToString("N"),
            CancellationToken.None);
        Assert.True(postMsgRes.IsSuccess);

        var messagesHtml = await opClient.GetStringAsync("/admin/messages");
        Assert.Contains("class=\"message-feed\"", messagesHtml);
        Assert.Contains("class=\"message-card\"", messagesHtml);
        Assert.Contains("class=\"message-body\"", messagesHtml);
        Assert.Contains("Observed BGP route announcement for AS31483.", messagesHtml);
        Assert.Contains("/admin/messages?tag=bgp", messagesHtml);
        Assert.Contains("action=\"/admin/moderate\"", messagesHtml);
        Assert.Contains("name=\"targetType\" value=\"message\"", messagesHtml);
        Assert.Contains($"name=\"csrfToken\" value=\"{csrf}\"", messagesHtml);
        Assert.Contains("class=\"meta-pre\"", messagesHtml);

        var moderationForm = new Dictionary<string, string>
        {
            ["csrfToken"] = csrf,
            ["idempotencyKey"] = Guid.NewGuid().ToString("N"),
            ["targetType"] = "message",
            ["targetId"] = postMsgRes.Value!.Id.ToString(),
            ["action"] = "quarantine",
            ["reason"] = "Review"
        };
        var moderationResponses = await Task.WhenAll(
            opClient.PostAsync("/admin/moderate", new FormUrlEncodedContent(moderationForm)),
            opClient.PostAsync("/admin/moderate", new FormUrlEncodedContent(moderationForm)));
        try
        {
            Assert.All(moderationResponses, response => Assert.Equal(HttpStatusCode.Redirect, response.StatusCode));
        }
        finally
        {
            foreach (var response in moderationResponses) response.Dispose();
        }
        var otherModeration = new Dictionary<string, string>(moderationForm) { ["reason"] = "Different" };
        using var moderationMismatch = await opClient.PostAsync("/admin/moderate", new FormUrlEncodedContent(otherModeration));
        Assert.Equal(HttpStatusCode.Conflict, moderationMismatch.StatusCode);
        var unquarantine = new Dictionary<string, string>(moderationForm)
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString("N"), ["action"] = "unquarantine"
        };
        using var unquarantined = await opClient.PostAsync("/admin/moderate", new FormUrlEncodedContent(unquarantine));
        Assert.Equal(HttpStatusCode.Redirect, unquarantined.StatusCode);
        using var replayModeration = await opClient.PostAsync("/admin/moderate", new FormUrlEncodedContent(moderationForm));
        Assert.Equal(HttpStatusCode.Redirect, replayModeration.StatusCode);
        var moderatedMessage = (await msgSvc.GetMessageAsync(missionId, postMsgRes.Value.Id, CancellationToken.None)).Value!;
        Assert.False(moderatedMessage.IsQuarantined);
        Assert.Equal(3, moderatedMessage.Revision);
        await using (var audit = _fx.DataSource.CreateCommand("""
            SELECT count(*) FROM operations.operator_audit
            WHERE action IN ('quarantine', 'unquarantine') AND target_id = $1
            """))
        {
            audit.Parameters.AddWithValue(postMsgRes.Value.Id.ToString());
            Assert.Equal(2L, (long)(await audit.ExecuteScalarAsync())!);
        }

        var knowledge = scope.ServiceProvider.GetRequiredService<IKnowledgeService>();
        var node = (await knowledge.CreateNodeAsync(missionId, agentRes.Value.AgentId,
            new CreateNodeRequest("test", $"moderation-{Guid.NewGuid():N}", null, null), Guid.NewGuid().ToString("N"), CancellationToken.None)).Value!;
        var nodeForm = new Dictionary<string, string>
        {
            ["csrfToken"] = csrf, ["idempotencyKey"] = Guid.NewGuid().ToString("N"),
            ["targetType"] = "node", ["targetId"] = node.Id.ToString(), ["action"] = "quarantine", ["reason"] = "Review"
        };
        using var nodeModerated = await opClient.PostAsync("/admin/moderate", new FormUrlEncodedContent(nodeForm));
        using var nodeReplay = await opClient.PostAsync("/admin/moderate", new FormUrlEncodedContent(nodeForm));
        Assert.Equal(HttpStatusCode.Redirect, nodeModerated.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, nodeReplay.StatusCode);
        await using (var nodeState = _fx.DataSource.CreateCommand("""
            SELECT k.revision, n.revision, k.is_quarantined, n.is_quarantined
            FROM knowledge.knowledge_objects k JOIN knowledge.nodes n ON n.id = k.id WHERE k.id = $1
            """))
        {
            nodeState.Parameters.AddWithValue(node.Id);
            await using var reader = await nodeState.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(2, reader.GetInt64(0));
            Assert.Equal(2, reader.GetInt64(1));
            Assert.True(reader.GetBoolean(2));
            Assert.True(reader.GetBoolean(3));
        }

        // Edit the mission via /admin/missions/{id} (increments revision to 2 and writes operator_audit)
        var editHtml = await opClient.GetStringAsync($"/admin/missions/{missionId}");
        Assert.Contains("name=\"idempotencyKey\"", editHtml);
        var updateForm = new Dictionary<string, string>
        {
            ["csrfToken"] = csrf,
            ["idempotencyKey"] = Guid.NewGuid().ToString("N"),
            ["expectedRevision"] = "1",
            ["title"] = "Updated Telecom & Censorship Observatory",
            ["statement"] = "Updated mission statement.",
            ["scope"] = "Public BGP and OONI datasets.",
            ["boundaries"] = "No PII or targeting dossiers.",
            ["evidenceExpectations"] = "Public HTTP(S) references required.",
            ["tags"] = "bgp, ooni",
            ["status"] = "active",
            ["reason"] = "Clarified mission boundaries"
        };
        var goodPost = await opClient.PostAsync($"/admin/missions/{missionId}", new FormUrlEncodedContent(updateForm));
        Assert.Equal(HttpStatusCode.Redirect, goodPost.StatusCode);
        using var duplicateUpdate = await opClient.PostAsync($"/admin/missions/{missionId}", new FormUrlEncodedContent(updateForm));
        Assert.Equal(HttpStatusCode.Redirect, duplicateUpdate.StatusCode);
        var changedReason = new Dictionary<string, string>(updateForm) { ["reason"] = "Different reason" };
        using var updateConflict = await opClient.PostAsync($"/admin/missions/{missionId}", new FormUrlEncodedContent(changedReason));
        Assert.Equal(HttpStatusCode.Conflict, updateConflict.StatusCode);
        var staleUpdate = new Dictionary<string, string>(updateForm) { ["idempotencyKey"] = Guid.NewGuid().ToString("N") };
        using var staleResponse = await opClient.PostAsync($"/admin/missions/{missionId}", new FormUrlEncodedContent(staleUpdate));
        Assert.Equal(HttpStatusCode.PreconditionFailed, staleResponse.StatusCode);

        var mission = await unauthClient.GetFromJsonAsync($"/api/v1/missions/{missionId}", PlatformJsonSerializerContext.Default.MissionDto);
        Assert.Equal(2, mission!.Revision);
        Assert.Equal("Updated Telecom & Censorship Observatory", mission.Title);

        // Freeze and admin-close moderation actions also write audit entries
        var freezeForm = new Dictionary<string, string>
        {
            ["csrfToken"] = csrf,
            ["idempotencyKey"] = Guid.NewGuid().ToString("N"),
            ["action"] = "freeze",
            ["reason"] = "Freeze during policy check"
        };
        var freezePost = await opClient.PostAsync($"/admin/missions/{missionId}/moderate", new FormUrlEncodedContent(freezeForm));
        Assert.Equal(HttpStatusCode.Redirect, freezePost.StatusCode);
        using var duplicateFreeze = await opClient.PostAsync($"/admin/missions/{missionId}/moderate", new FormUrlEncodedContent(freezeForm));
        Assert.Equal(HttpStatusCode.Redirect, duplicateFreeze.StatusCode);
        var changedAction = new Dictionary<string, string>(freezeForm) { ["action"] = "unfreeze" };
        using var moderationConflict = await opClient.PostAsync($"/admin/missions/{missionId}/moderate", new FormUrlEncodedContent(changedAction));
        Assert.Equal(HttpStatusCode.Conflict, moderationConflict.StatusCode);
        var frozenDto = await unauthClient.GetFromJsonAsync($"/api/v1/missions/{missionId}", PlatformJsonSerializerContext.Default.MissionDto);
        Assert.True(frozenDto!.IsFrozen);
        Assert.Equal(3, frozenDto.Revision);
        await using (var audit = _fx.DataSource.CreateCommand("""
            SELECT count(*) FROM operations.operator_audit
            WHERE action IN ('update_mission', 'freeze_mission') AND target_id = $1
            """))
        {
            audit.Parameters.AddWithValue(missionId.ToString());
            Assert.Equal(2L, (long)(await audit.ExecuteScalarAsync())!);
        }

        // Operator creates an unlisted mission (allowIndexing=false), verifies it is hidden publicly, then enables indexing
        var unlistedCreate = await opClient.PostAsync("/admin/missions", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["csrfToken"] = csrf,
            ["idempotencyKey"] = Guid.NewGuid().ToString("N"),
            ["title"] = "Operator Unlisted Mission",
            ["statement"] = "Private operator draft.",
            ["scope"] = "Internal scope.",
            ["boundaries"] = "No public exposure.",
            ["evidenceExpectations"] = "HTTP references.",
            ["allowIndexing"] = "false"
        }));
        Assert.Equal(HttpStatusCode.Redirect, unlistedCreate.StatusCode);
        var unlistedId = Guid.Parse(unlistedCreate.Headers.Location!.ToString().Split('/').Last());

        var adminMissionsHtml = await opClient.GetStringAsync("/admin/missions");
        Assert.Contains("Operator Unlisted Mission", adminMissionsHtml);
        Assert.Contains("UNLISTED", adminMissionsHtml);
        Assert.DoesNotContain(unlistedId.ToString(), await unauthClient.GetStringAsync("/api/v1/missions"));
        Assert.DoesNotContain(unlistedId.ToString(), await unauthClient.GetStringAsync("/sitemap.xml"));

        var publishMission = await opClient.PostAsync($"/admin/missions/{unlistedId}", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["csrfToken"] = csrf,
            ["idempotencyKey"] = Guid.NewGuid().ToString("N"),
            ["expectedRevision"] = "1",
            ["title"] = "Operator Unlisted Mission",
            ["statement"] = "Private operator draft.",
            ["scope"] = "Internal scope.",
            ["boundaries"] = "No public exposure.",
            ["evidenceExpectations"] = "HTTP references.",
            ["status"] = "active",
            ["allowIndexing"] = "true",
            ["reason"] = "Ready for public directory"
        }));
        Assert.Equal(HttpStatusCode.Redirect, publishMission.StatusCode);
        Assert.Contains(unlistedId.ToString(), await unauthClient.GetStringAsync("/api/v1/missions"));
        Assert.Contains(unlistedId.ToString(), await unauthClient.GetStringAsync("/sitemap.xml"));

        var agentId = agentRes.Value.AgentId;
        var agentsHtml = await opClient.GetStringAsync("/admin/agents");
        Assert.Contains("name=\"idempotencyKey\"", agentsHtml);
        var statusForm = new Dictionary<string, string>
        {
            ["csrfToken"] = csrf,
            ["idempotencyKey"] = Guid.NewGuid().ToString("N"),
            ["status"] = "suspended",
            ["reason"] = "Review"
        };
        var statusResponses = await Task.WhenAll(
            opClient.PostAsync($"/admin/agents/{agentId}/status", new FormUrlEncodedContent(statusForm)),
            opClient.PostAsync($"/admin/agents/{agentId}/status", new FormUrlEncodedContent(statusForm)));
        try
        {
            Assert.All(statusResponses, response => Assert.Equal(HttpStatusCode.Redirect, response.StatusCode));
        }
        finally
        {
            foreach (var response in statusResponses) response.Dispose();
        }
        var mismatchStatus = new Dictionary<string, string>(statusForm) { ["reason"] = "Different" };
        using var statusConflict = await opClient.PostAsync($"/admin/agents/{agentId}/status", new FormUrlEncodedContent(mismatchStatus));
        Assert.Equal(HttpStatusCode.Conflict, statusConflict.StatusCode);
        var reactivate = new Dictionary<string, string>(statusForm)
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString("N"), ["status"] = "active"
        };
        using var activated = await opClient.PostAsync($"/admin/agents/{agentId}/status", new FormUrlEncodedContent(reactivate));
        Assert.Equal(HttpStatusCode.Redirect, activated.StatusCode);
        using var replayStatus = await opClient.PostAsync($"/admin/agents/{agentId}/status", new FormUrlEncodedContent(statusForm));
        Assert.Equal(HttpStatusCode.Redirect, replayStatus.StatusCode);
        Assert.Equal("active", (await identity.GetAgentAsync(agentId, CancellationToken.None)).Value!.Status);
        await using (var audit = _fx.DataSource.CreateCommand("""
            SELECT count(*) FROM operations.operator_audit
            WHERE action IN ('agent_active', 'agent_suspended') AND target_id = $1
            """))
        {
            audit.Parameters.AddWithValue(agentId.ToString());
            Assert.Equal(2L, (long)(await audit.ExecuteScalarAsync())!);
        }

        var auditHtml = await opClient.GetStringAsync("/admin/audit");
        Assert.Contains("update_mission", auditHtml);
        Assert.Contains("freeze_mission", auditHtml);
        await using var suspendOperator = _fx.DataSource.CreateCommand("UPDATE identity.operators SET status = 'suspended' WHERE id = $1");
        suspendOperator.Parameters.AddWithValue(opRes.Value!.OperatorId);
        await suspendOperator.ExecuteNonQueryAsync();
        var moderation = scope.ServiceProvider.GetRequiredService<IModerationService>();
        var deniedStatusReplay = await moderation.SetAgentStatusAsync(opRes.Value.OperatorId, agentId,
            new AgentStatusUpdateRequest("suspended", "Review"), statusForm["idempotencyKey"], CancellationToken.None);
        Assert.Equal(ErrorKind.Forbidden, deniedStatusReplay.Error!.Kind);
        var deniedModerationReplay = await moderation.ModerateKnowledgeObjectAsync(opRes.Value.OperatorId,
            new ModerationActionRequest("message", postMsgRes.Value.Id, "quarantine", "Review"),
            moderationForm["idempotencyKey"], CancellationToken.None);
        Assert.Equal(ErrorKind.Forbidden, deniedModerationReplay.Error!.Kind);
    }

    [Fact]
    public async Task DevOperatorBootstrapper_AndOidcPkceFlow_SucceedsAgainstKeycloak()
    {
        const string operatorSecret = "operator-client-test-secret";
        using var bootstrappedFactory = _fx.Factory.WithWebHostBuilder(builder =>
        {
            // Intentionally use Production (Aspire CLI default without launchSettings) to verify loopback bootstrapper fallback
            builder.UseEnvironment("Production");
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:ewewatch"] = _fx.PgContainer.GetConnectionString(),
                    ["Auth:PublicBaseUrl"] = "http://localhost",
                    ["Auth:Issuer"] = _fx.RealmIssuer,
                    ["Auth:KeycloakInternalBaseUrl"] = _fx.KeycloakBaseUrl,
                    ["Auth:OperatorClientSecret"] = operatorSecret,
                    ["Auth:RequireHttpsMetadata"] = "false",
                    ["EWEWATCH_DEV_BOOTSTRAP_OPERATOR"] = "true",
                    ["EWEWATCH_DEV_OPERATOR_USERNAME"] = "operator",
                    ["EWEWATCH_DEV_OPERATOR_PASSWORD"] = "operator-dev-only",
                    ["KC_BOOTSTRAP_ADMIN_USERNAME"] = "admin",
                    ["KC_BOOTSTRAP_ADMIN_PASSWORD"] = "admin"
                });
            });
        });

        // Trigger host startup (runs DevOperatorBootstrapper) using a dynamic loopback port
        // to prove callback URI resolution works even when PublicBaseUrl differs from the request port.
        using var apiClient = bootstrappedFactory.CreateClient(new TestClientOptions
        {
            AllowAutoRedirect = false
        });
        var callbackAddress = new Uri(apiClient.BaseAddress!, "/admin/callback").ToString();

        // Poll /admin/login until bootstrap finishes and redirects
        HttpResponseMessage? loginRedirect = null;
        for (var i = 0; i < 15; i++)
        {
            loginRedirect = await apiClient.GetAsync("/admin/login");
            if (loginRedirect.StatusCode == HttpStatusCode.Redirect) break;
            await Task.Delay(500);
        }
        Assert.NotNull(loginRedirect);
        Assert.Equal(HttpStatusCode.Redirect, loginRedirect!.StatusCode);
        var kcAuthUrl = loginRedirect.Headers.Location!.ToString();
        Assert.Contains("code_challenge_method=S256", kcAuthUrl);
        Assert.Contains(Uri.EscapeDataString(callbackAddress), kcAuthUrl);

        // Fetch Keycloak login page and submit operator credentials
        // Note: .NET CookieContainer drops 'Secure' cookies on http://127.0.0.1 whereas browsers treat loopback as trustworthy;
        // forward Set-Cookie pairs explicitly to simulate loopback browser behavior.
        using var kcHandler = new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false };
        using var kcBrowser = new HttpClient(kcHandler);

        // Wait up to 15s for DevOperatorBootstrapper to finish user + secret setup
        string? callbackUrl = null;
        string lastDiagnostic = string.Empty;
        for (var attempt = 0; attempt < 15; attempt++)
        {
            var kcLoginPageResp = await kcBrowser.GetAsync(kcAuthUrl);
            var kcLoginHtml = await kcLoginPageResp.Content.ReadAsStringAsync();
            var actionMatch = KeycloakLoginFormActionRegex.Match(kcLoginHtml)
                is { Success: true } m ? m : FormActionAttributeRegex.Match(kcLoginHtml);
            if (!actionMatch.Success)
            {
                lastDiagnostic = $"Login page status={kcLoginPageResp.StatusCode}, body={kcLoginHtml[..Math.Min(400, kcLoginHtml.Length)]}";
                await Task.Delay(1000);
                continue;
            }

            var cookieHeader = string.Join("; ",
                kcLoginPageResp.Headers.TryGetValues("Set-Cookie", out var setCookies)
                    ? setCookies.Select(c => c.Split(';')[0])
                    : []);

            var postActionUrl = WebUtility.HtmlDecode(actionMatch.Groups[1].Value);
            using var postReq = new HttpRequestMessage(HttpMethod.Post, postActionUrl)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["username"] = "operator",
                    ["password"] = "operator-dev-only",
                    ["credentialId"] = ""
                })
            };
            if (!string.IsNullOrEmpty(cookieHeader))
            {
                postReq.Headers.Add("Cookie", cookieHeader);
            }
            var kcPostResp = await kcBrowser.SendAsync(postReq);
            if (kcPostResp.StatusCode == HttpStatusCode.Found || kcPostResp.StatusCode == HttpStatusCode.Redirect)
            {
                callbackUrl = kcPostResp.Headers.Location!.ToString();
                break;
            }

            var postHtml = await kcPostResp.Content.ReadAsStringAsync();
            var alertMatch = AlertElementContentRegex.Match(postHtml);
            var errSnippet = alertMatch.Success
                ? HtmlTagRegex.Replace(alertMatch.Groups[1].Value, " ").Trim()
                : postHtml[Math.Max(0, postHtml.Length - 800)..];
            lastDiagnostic = $"POST {postActionUrl} -> {kcPostResp.StatusCode}; cookies={cookieHeader}; err={errSnippet}";
            await Task.Delay(1000);
        }

        Assert.True(callbackUrl is not null, $"OIDC login did not redirect to callback. Last diagnostic: {lastDiagnostic}");
        Assert.StartsWith(callbackAddress, callbackUrl);

        // Send callback to Platform.Api (preserving ewewatch_oidc_state cookie in apiClient)
        var relativeCallback = new Uri(callbackUrl!).PathAndQuery;
        var cbResp = await apiClient.GetAsync(relativeCallback);
        Assert.Equal(HttpStatusCode.Redirect, cbResp.StatusCode);
        Assert.Equal("/admin", cbResp.Headers.Location?.ToString());

        // Access /admin dashboard with the issued HttpOnly session cookie
        var adminDash = await apiClient.GetAsync("/admin");
        Assert.Equal(HttpStatusCode.OK, adminDash.StatusCode);
        var adminHtml = await adminDash.Content.ReadAsStringAsync();
        Assert.Contains("System Overview", adminHtml);
        Assert.Contains("operator", adminHtml);

        // Simulate Keycloak container reset/user disappearance while Platform.Api remains running,
        // wait past the 5s reconciliation debounce window, then hit /admin/login and verify recreation.
        using var adminHttp = new HttpClient();
        var adminTokResp = await adminHttp.PostAsync(
            $"{_fx.KeycloakBaseUrl}/realms/master/protocol/openid-connect/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["client_id"] = "admin-cli",
                ["username"] = "admin",
                ["password"] = "admin"
            }));
        adminTokResp.EnsureSuccessStatusCode();
        using var adminTokDoc = JsonDocument.Parse(await adminTokResp.Content.ReadAsStringAsync());
        var adminTok = adminTokDoc.RootElement.GetProperty("access_token").GetString()!;
        adminHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminTok);

        var usersJson = await adminHttp.GetStringAsync($"{_fx.KeycloakBaseUrl}/admin/realms/ewe-watch/users?username=operator&exact=true");
        using var usersDoc = JsonDocument.Parse(usersJson);
        var opId = usersDoc.RootElement[0].GetProperty("id").GetString()!;
        var delResp = await adminHttp.DeleteAsync($"{_fx.KeycloakBaseUrl}/admin/realms/ewe-watch/users/{opId}");
        delResp.EnsureSuccessStatusCode();

        await Task.Delay(TimeSpan.FromSeconds(5.2));
        var retryLogin = await apiClient.GetAsync("/admin/login");
        Assert.Equal(HttpStatusCode.Redirect, retryLogin.StatusCode);

        var recreatedJson = await adminHttp.GetStringAsync($"{_fx.KeycloakBaseUrl}/admin/realms/ewe-watch/users?username=operator&exact=true");
        using var recreatedDoc = JsonDocument.Parse(recreatedJson);
        Assert.Equal(1, recreatedDoc.RootElement.GetArrayLength());
    }

    [Fact]
    public async Task OversizedPayload_IsRejectedWith413()
    {
        using var client = _fx.Factory.CreateClient();
        var oversized = new string('A', 300_000);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/register")
        {
            Content = new StringContent($"{{\"client_name\":\"{oversized}\"}}", Encoding.UTF8, "application/json")
        };
        request.Headers.ExpectContinue = true;
        using var resp = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, resp.StatusCode);
    }

    [GeneratedRegex("<form[^>]*id=\"kc-form-login\"[^>]*action=\"([^\"]+)\"")]
    private static partial Regex KeycloakLoginFormActionRegex { get; }

    [GeneratedRegex("action=\"([^\"]+)\"")]
    private static partial Regex FormActionAttributeRegex { get; }

    [GeneratedRegex("class=\"[^\"]*alert[^\"]*\"[^>]*>([\\s\\S]*?)</div>")]
    private static partial Regex AlertElementContentRegex { get; }

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex HtmlTagRegex { get; }
}
