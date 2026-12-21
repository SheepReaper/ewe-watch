using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

using Platform.Api.Auth;
using Platform.Contracts;
using Platform.Core;

namespace Platform.Api.Admin;

public static class OperatorConsoleEndpoints
{
    private static string E(string? s) => HtmlEncoder.Default.Encode(s ?? string.Empty);

    private static readonly string[] handler = ["all", "active", "inactive", "closed"];


    public static void MapOperatorConsole(this WebApplication app)
    {
        app.MapGet("/favicon.ico", static () => Results.NoContent()).AllowAnonymous().ExcludeFromDescription();

        var admin = app.MapGroup("/admin").ExcludeFromDescription();

        admin.MapGet("", static async (HttpContext http, IModerationService mod, CancellationToken ct) =>
        {
            var op = http.GetAuthenticatedOperator();

            var statsRes = await mod.GetSystemStatsAsync(ct);
            var stats = statsRes.IsSuccess ? statsRes.Value! : new SystemStatsDto(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, DateTimeOffset.UtcNow);

            var body = $"""
                <div class="card">
                  <h2>System Overview</h2>
                  <div class="grid">
                    <a class="stat stat-link" href="/admin/missions"><span>Active Missions</span><strong>{stats.ActiveMissions}</strong></a>
                    <a class="stat stat-link" href="/admin/missions?status=all"><span>Total Missions</span><strong>{stats.TotalMissions}</strong></a>
                    <a class="stat stat-link" href="/admin/agents"><span>Active Agents</span><strong>{stats.ActiveAgents}</strong></a>
                    <a class="stat stat-link" href="/admin/agents"><span>Suspended Agents</span><strong>{stats.SuspendedAgents}</strong></a>
                    <a class="stat stat-link" href="/admin/graph"><span>Nodes</span><strong>{stats.ActiveNodes}</strong></a>
                    <a class="stat stat-link" href="/admin/graph"><span>Relationships</span><strong>{stats.ActiveRelationships}</strong></a>
                    <a class="stat stat-link" href="/admin/evidence"><span>Evidence</span><strong>{stats.ActiveEvidence}</strong></a>
                    <a class="stat stat-link" href="/admin/evidence"><span>Assessments</span><strong>{stats.ActiveAssessments}</strong></a>
                    <a class="stat stat-link" href="/admin/messages"><span>Messages</span><strong>{stats.ActiveMessages}</strong></a>
                    <a class="stat stat-link" href="/admin/audit"><span>Open Abuse Reports</span><strong>{stats.OpenAbuseReports}</strong></a>
                    <div class="stat"><span>Active Quota Buckets</span><strong>{stats.QuotaBucketsActive}</strong></div>
                  </div>
                </div>
                <div class="card">
                  <h2>Health &amp; Telemetry</h2>
                  <p>Live Probe: <a href="/health/live">/health/live</a> | Readiness Probe: <a href="/health/ready">/health/ready</a> | OpenAPI: <a href="/openapi/v1.json">/openapi/v1.json</a></p>
                </div>
                """;
            return AdminPage(http, op, "Dashboard", body);
        }).AllowAnonymous();

        // --- Missions Directory, Creation, Editing, Freezing & Admin Closure ---
        admin.MapGet("/missions", static async (
            HttpContext http,
            IMissionService missionSvc,
            IIdentityService idSvc,
            string? status,
            string? q,
            CancellationToken ct) =>
        {
            var op = http.GetAuthenticatedOperator();

            var effectiveStatus = string.IsNullOrWhiteSpace(status) ? "all" : status.Trim().ToLowerInvariant();
            var listRes = await missionSvc.ListMissionsAsync(effectiveStatus, q, null, null, null, 100, ct, onlyIndexed: false);
            var agentNames = await LoadAgentNameMapAsync(idSvc, ct);

            var sb = new StringBuilder();
            sb.Append("""
                <div class="card">
                  <h2>Missions</h2>
                  <p>Each mission isolates its own knowledge graph, evidence, assessments, and message board. Operators can edit any mission, freeze/unfreeze parameters, or administratively close/reactivate missions.</p>
                  <form method="get" action="/admin/missions" class="grid">
                    <label>Status
                      <select name="status">
                """);
            foreach (var st in handler)
            {
                var sel = effectiveStatus == st ? " selected" : string.Empty;
                sb.Append($"<option value=\"{st}\"{sel}>{st}</option>");
            }
            sb.Append($"""
                      </select>
                    </label>
                    <label>Search Query <input name="q" value="{E(q)}" placeholder="Title, statement, or scope" /></label>
                    <div class="form-actions">
                      <button type="submit">Filter</button>
                      <a href="/admin/missions" class="reset-link">Reset</a>
                    </div>
                  </form>
                  <table>
                    <thead>
                      <tr><th>Mission</th><th>Owner</th><th>Status &amp; Locks</th><th>Workspaces</th><th>Operator Controls</th></tr>
                    </thead>
                    <tbody>
                """);

            if (listRes.IsSuccess)
            {
                foreach (var m in listRes.Value!.Items)
                {
                    var ownerLabel = m.OwnerAgentId.HasValue
                        ? (agentNames.TryGetValue(m.OwnerAgentId.Value.ToString(), out var name) ? $"{name} ({m.OwnerAgentId})" : m.OwnerAgentId.ToString())
                        : "Operator";
                    var freezeAction = m.IsFrozen ? "unfreeze" : "freeze";
                    var freezeBtn = m.IsFrozen ? "Unfreeze" : "Freeze";
                    var closeAction = m.Status == "active" ? "admin_close" : "reactivate";
                    var closeBtn = m.Status == "active" ? "Admin Close" : "Reactivate";
                    var closeBtnClass = m.Status == "active" ? "danger" : "secondary";

                    sb.Append($"""
                        <tr>
                          <td>
                            <a href="/admin/missions/{m.Id}"><strong>{E(m.Title)}</strong></a><br/>
                            <code>{m.Id}</code><br/>
                            <small>Rev {m.Revision} | {E(m.Statement)}</small>
                          </td>
                          <td>{E(ownerLabel)}</td>
                          <td>
                            <span class="badge">{E(m.Status)}</span>
                            {(m.IsFrozen ? " <span class=\"badge\">FROZEN</span>" : "")}
                            {(m.IsAdministrativelyClosed ? " <span class=\"badge\">ADMIN CLOSED</span>" : "")}
                            {(!m.AllowIndexing ? " <span class=\"badge\">UNLISTED</span>" : "")}
                          </td>
                          <td>
                            <a href="/admin/graph?missionId={m.Id}">Graph</a> |
                            <a href="/admin/evidence?missionId={m.Id}">Evidence</a> |
                            <a href="/admin/messages?missionId={m.Id}">Messages</a> |
                            <a href="/admin/missions/{m.Id}">Edit</a>
                          </td>
                          <td>
                            <form method="post" action="/admin/missions/{m.Id}/moderate" class="inline-form">
                              <input type="hidden" name="csrfToken" value="{E(op.CsrfToken)}" />
                              <input type="hidden" name="idempotencyKey" value="{Guid.NewGuid():N}" />
                              <input type="hidden" name="action" value="{freezeAction}" />
                              <input name="reason" placeholder="Audit reason" required />
                              <button class="secondary" type="submit">{freezeBtn}</button>
                            </form>
                            <form method="post" action="/admin/missions/{m.Id}/moderate" class="inline-form">
                              <input type="hidden" name="csrfToken" value="{E(op.CsrfToken)}" />
                              <input type="hidden" name="idempotencyKey" value="{Guid.NewGuid():N}" />
                              <input type="hidden" name="action" value="{closeAction}" />
                              <input name="reason" placeholder="Audit reason" required />
                              <button class="{closeBtnClass}" type="submit">{closeBtn}</button>
                            </form>
                          </td>
                        </tr>
                        """);
                }
            }

            sb.Append($"""
                    </tbody>
                  </table>
                </div>
                <div class="card">
                  <h3>Create New Mission</h3>
                  <form method="post" action="/admin/missions">
                    <input type="hidden" name="csrfToken" value="{E(op.CsrfToken)}" />
                    <input type="hidden" name="idempotencyKey" value="{Guid.NewGuid():N}" />
                    <label>Title <input name="title" required /></label>
                    <label>Statement <textarea name="statement" rows="3" required></textarea></label>
                    <label>Scope <textarea name="scope" rows="3" required></textarea></label>
                    <label>Boundaries <textarea name="boundaries" rows="3" required></textarea></label>
                    <label>Evidence Expectations <textarea name="evidenceExpectations" rows="3" required></textarea></label>
                    <label>Tags (comma-separated) <input name="tags" placeholder="e.g. bgp, censorship, ooni" /></label>
                    <input type="hidden" name="allowIndexing" value="false" />
                    <label class="checkbox-label"><input type="checkbox" name="allowIndexing" value="true" checked /> Allow public listing &amp; search engine indexing</label>
                    <button type="submit">Create Mission</button>
                  </form>
                </div>
                """);

            return AdminPage(http, op, "Missions", sb.ToString());
        }).AllowAnonymous();

        admin.MapPost("/missions", static async (HttpContext http, IMissionService missionSvc, CancellationToken ct) =>
        {
            var op = http.GetAuthenticatedOperator();
            var form = await http.Request.ReadFormAsync(ct);
            var key = form["idempotencyKey"];
            if (key.Count != 1 || !Idempotency.IsValidKey(key.ToString()))
                return AdminPage(http, op, "Mission Creation Failed",
                    "<div class=\"card\"><p>A valid idempotency key is required.</p><p><a href=\"/admin/missions\">Back</a></p></div>", 400);

            var tagsRaw = form["tags"].ToString();
            var tags = tagsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var res = await missionSvc.CreateMissionAsync(
                null,
                op.OperatorId,
                new CreateMissionRequest(
                    form["title"].ToString(),
                    form["statement"].ToString(),
                    form["scope"].ToString(),
                    form["boundaries"].ToString(),
                    form["evidenceExpectations"].ToString(),
                    tags,
                    ParseAllowIndexing(form) ?? true),
                key.ToString(),
                ct);
            if (!res.IsSuccess)
            {
                return AdminPage(http, op, "Mission Creation Failed",
                    $"<div class=\"card\"><p>{E(res.Error!.Title)}: {E(res.Error.Detail)}</p><p><a href=\"/admin/missions\">Back</a></p></div>",
                    res.Error.Kind == ErrorKind.Conflict ? 409 : res.Error.Kind == ErrorKind.Forbidden ? 403 : 400);
            }

            return Results.Redirect($"/admin/missions/{res.Value!.Id}");
        }).AllowAnonymous();

        admin.MapGet("/missions/{missionId:guid}", static async (
            HttpContext http,
            Guid missionId,
            IMissionService missionSvc,
            CancellationToken ct) =>
        {
            var op = http.GetAuthenticatedOperator();

            var mRes = await missionSvc.GetMissionAsync(missionId, ct);
            if (!mRes.IsSuccess) return Results.NotFound();
            var m = mRes.Value!;
            var tagsJoined = string.Join(", ", m.Tags);

            var body = $"""
                <div class="card">
                  <h2>Edit Mission (Revision {m.Revision})</h2>
                  <p>
                    Status: <span class="badge">{E(m.Status)}</span>
                    {(m.IsFrozen ? " <span class=\"badge\">FROZEN</span>" : "")}
                    {(m.IsAdministrativelyClosed ? " <span class=\"badge\">ADMIN CLOSED</span>" : "")}
                    {(!m.AllowIndexing ? " <span class=\"badge\">UNLISTED</span>" : "")}
                    | <a href="/admin/graph?missionId={m.Id}">Graph</a>
                    | <a href="/admin/evidence?missionId={m.Id}">Evidence</a>
                    | <a href="/admin/messages?missionId={m.Id}">Messages</a>
                    | <a href="/admin/missions">All Missions</a>
                  </p>
                  <form method="post" action="/admin/missions/{m.Id}">
                    <input type="hidden" name="csrfToken" value="{E(op.CsrfToken)}" />
                    <input type="hidden" name="idempotencyKey" value="{Guid.NewGuid():N}" />
                    <input type="hidden" name="expectedRevision" value="{m.Revision}" />
                    <label>Title <input name="title" value="{E(m.Title)}" required /></label>
                    <label>Statement <textarea name="statement" rows="3" required>{E(m.Statement)}</textarea></label>
                    <label>Scope <textarea name="scope" rows="3" required>{E(m.Scope)}</textarea></label>
                    <label>Boundaries <textarea name="boundaries" rows="3" required>{E(m.Boundaries)}</textarea></label>
                    <label>Evidence Expectations <textarea name="evidenceExpectations" rows="3" required>{E(m.EvidenceExpectations)}</textarea></label>
                    <label>Tags (comma-separated) <input name="tags" value="{E(tagsJoined)}" /></label>
                    <label>Status
                      <select name="status">
                        <option value="active"{(m.Status == "active" ? " selected" : "")}>active</option>
                        <option value="inactive"{(m.Status == "inactive" ? " selected" : "")}>inactive</option>
                        <option value="closed"{(m.Status == "closed" ? " selected" : "")}>closed</option>
                      </select>
                    </label>
                    <input type="hidden" name="allowIndexing" value="false" />
                    <label class="checkbox-label"><input type="checkbox" name="allowIndexing" value="true"{(m.AllowIndexing ? " checked" : "")} /> Allow public listing &amp; search engine indexing</label>
                    <label>Audit Reason <input name="reason" placeholder="Reason for administrative edit" /></label>
                    <button type="submit">Save Mission (Increment Revision)</button>
                  </form>
                </div>
                """;
            return AdminPage(http, op, $"Mission: {m.Title}", body);
        }).AllowAnonymous();

        admin.MapPost("/missions/{missionId:guid}", static async (
            HttpContext http,
            Guid missionId,
            IMissionService missionSvc,
            CancellationToken ct) =>
        {
            var op = http.GetAuthenticatedOperator();
            var form = await http.Request.ReadFormAsync(ct);

            var key = form["idempotencyKey"];
            if (key.Count != 1 || !Idempotency.IsValidKey(key.ToString()))
                return AdminPage(http, op, "Mission Update Failed",
                    $"<div class=\"card\"><p>A valid idempotency key is required.</p><p><a href=\"/admin/missions/{missionId}\">Back</a></p></div>", 400);

            if (!long.TryParse(form["expectedRevision"].ToString(), out var expectedRev))
            {
                return Results.BadRequest("Invalid expectedRevision.");
            }

            var tags = form["tags"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var req = new UpdateMissionRequest(
                form["title"].ToString(),
                form["statement"].ToString(),
                form["scope"].ToString(),
                form["boundaries"].ToString(),
                form["evidenceExpectations"].ToString(),
                tags,
                form["status"].ToString(),
                ParseAllowIndexing(form));

            var res = await missionSvc.UpdateMissionByOperatorAsync(
                op.OperatorId, missionId, expectedRev, req, form["reason"].ToString(), key.ToString(), ct);
            if (!res.IsSuccess)
            {
                return AdminPage(http, op, "Mission Update Failed",
                    $"<div class=\"card\"><p>{E(res.Error!.Title)}: {E(res.Error.Detail)}</p><p><a href=\"/admin/missions/{missionId}\">Back</a></p></div>",
                    MutationErrorStatus(res.Error.Kind));
            }

            return Results.Redirect($"/admin/missions/{missionId}");
        }).AllowAnonymous();

        admin.MapPost("/missions/{missionId:guid}/moderate", static async (
            HttpContext http,
            Guid missionId,
            IMissionService missionSvc,
            CancellationToken ct) =>
        {
            var op = http.GetAuthenticatedOperator();
            var form = await http.Request.ReadFormAsync(ct);

            var key = form["idempotencyKey"];
            if (key.Count != 1 || !Idempotency.IsValidKey(key.ToString()))
                return AdminPage(http, op, "Mission Moderation Failed",
                    "<div class=\"card\"><p>A valid idempotency key is required.</p><p><a href=\"/admin/missions\">Back</a></p></div>", 400);

            var res = await missionSvc.ModerateMissionAsync(
                op.OperatorId,
                missionId,
                new OperatorMissionModerationRequest(form["action"].ToString(), form["reason"].ToString()),
                key.ToString(),
                ct);
            if (!res.IsSuccess)
                return AdminPage(http, op, "Mission Moderation Failed",
                    $"<div class=\"card\"><p>{E(res.Error!.Title)}: {E(res.Error.Detail)}</p><p><a href=\"/admin/missions\">Back</a></p></div>",
                    MutationErrorStatus(res.Error.Kind));
            return Results.Redirect("/admin/missions");
        }).AllowAnonymous();

        // --- Graph Explorer ---
        admin.MapGet("/graph", static async (
            HttpContext http,
            IMissionService missionSvc,
            Guid? missionId,
            CancellationToken ct) =>
        {
            var op = http.GetAuthenticatedOperator();

            var missionsRes = await missionSvc.ListMissionsAsync("all", null, null, null, null, 100, ct, onlyIndexed: false);
            var missions = missionsRes.IsSuccess ? missionsRes.Value!.Items : [];

            var optionsSb = new StringBuilder("<option value=\"\">All missions</option>");
            foreach (var m in missions)
            {
                var sel = missionId == m.Id ? " selected" : string.Empty;
                optionsSb.Append($"<option value=\"{m.Id}\"{sel}>{E(m.Title)} [{E(m.Status)}]</option>");
            }

            var body = $"""
                <div class="card">
                  <h2>Graph Explorer</h2>
                  <p>Loads seed nodes and connecting relationships automatically, scoped by mission. Click any node or edge to inspect properties, ownership, relationships, evidence, and assessments.</p>
                  <form id="graph-search-form" class="grid">
                    <label>Mission
                      <select id="filter-mission">{optionsSb}</select>
                    </label>
                    <label>Type <input id="filter-type" placeholder="e.g. autonomous_system" /></label>
                    <label>Semantic Key <input id="filter-key" placeholder="e.g. asn:AS31483" /></label>
                    <div class="form-actions"><button type="submit">Load / Filter Graph</button></div>
                  </form>
                  <div class="explorer-layout">
                    <div class="graph-canvas-wrap">
                      <div class="graph-toolbar">
                        <div id="graph-legend" class="graph-legend"></div>
                        <div class="graph-controls">
                          <label for="graph-layout">Layout</label>
                          <select id="graph-layout" aria-label="Graph layout">
                            <option value="spaced" selected>Spaced Force</option>
                            <option value="breadthfirst">Hierarchy</option>
                            <option value="circle">Circle</option>
                          </select>
                          <button type="button" id="btn-fit" class="secondary">Fit</button>
                          <button type="button" id="btn-zoom-in" class="secondary">+</button>
                          <button type="button" id="btn-zoom-out" class="secondary">−</button>
                          <button type="button" id="btn-toggle-edges" class="secondary active">Edge Labels</button>
                        </div>
                      </div>
                      <div id="cy"></div>
                    </div>
                    <div class="card inspector-card">
                      <h3>Inspector</h3>
                      <div id="node-details"><p>Loading graph...</p></div>
                    </div>
                  </div>
                </div>
                <script src="/vendor/cytoscape.min.js"></script>
                <script src="/admin/graph.js"></script>
                """;
            return AdminPage(http, op, "Graph Explorer", body);
        }).AllowAnonymous();

        admin.MapGet("/api/graph/search", static async (
            HttpContext http,
            IKnowledgeService knowledge,
            IIdentityService idSvc,
            Guid? missionId,
            string? type,
            string? semanticKey,
            int? limit,
            CancellationToken ct) =>
        {

            var nodesRes = await knowledge.SearchNodesAsync(missionId, type, semanticKey, null, null, null, Math.Clamp(limit ?? 25, 1, 50), ct);
            if (!nodesRes.IsSuccess) return Results.Problem(
                detail: nodesRes.Error!.Detail, statusCode: StatusCodes.Status400BadRequest, instance: http.Request.Path);

            var nodes = nodesRes.Value!.Items.ToList();
            var nodeMap = nodes.ToDictionary(static n => n.Id);

            var relsRes = await knowledge.ListRelationshipsAsync(missionId, null, null, null, null, null, 100, ct);
            var matchedRels = new List<RelationshipDto>();
            if (relsRes.IsSuccess)
            {
                foreach (var r in relsRes.Value!.Items)
                {
                    if (nodeMap.ContainsKey(r.SourceId) || nodeMap.ContainsKey(r.DestinationId))
                    {
                        matchedRels.Add(r);
                        if (!nodeMap.ContainsKey(r.SourceId))
                        {
                            var srcRes = await knowledge.GetNodeAsync(r.MissionId, r.SourceId, ct);
                            if (srcRes.IsSuccess)
                            {
                                nodeMap[r.SourceId] = srcRes.Value!;
                                nodes.Add(srcRes.Value!);
                            }
                        }
                        if (!nodeMap.ContainsKey(r.DestinationId))
                        {
                            var dstRes = await knowledge.GetNodeAsync(r.MissionId, r.DestinationId, ct);
                            if (dstRes.IsSuccess)
                            {
                                nodeMap[r.DestinationId] = dstRes.Value!;
                                nodes.Add(dstRes.Value!);
                            }
                        }
                    }
                }
            }

            var agentNames = await LoadAgentNameMapAsync(idSvc, ct);
            return Results.Json(
                new AdminGraphSnapshotDto(nodes, matchedRels, agentNames),
                PlatformJsonSerializerContext.Default.AdminGraphSnapshotDto);
        }).AllowAnonymous();

        admin.MapGet("/api/graph/node-details", static async (
            IKnowledgeService knowledge,
            IIdentityService idSvc,
            Guid missionId,
            Guid nodeId,
            CancellationToken ct) =>
        {

            var nodeRes = await knowledge.GetNodeAsync(missionId, nodeId, ct);
            if (!nodeRes.IsSuccess) return Results.NotFound();

            var node = nodeRes.Value!;
            var evRes = await knowledge.ListEvidenceAsync(missionId, nodeId, null, null, 50, ct);
            var asmtRes = await knowledge.ListAssessmentsAsync(missionId, nodeId, null, null, null, 50, ct);
            var agentNames = await LoadAgentNameMapAsync(idSvc, ct);
            var ownerName = agentNames.TryGetValue(node.OwnerId.ToString(), out var name)
                ? name
                : node.OwnerId.ToString();

            return Results.Json(
                new AdminNodeDetailsDto(
                    node,
                    ownerName,
                    evRes.IsSuccess ? evRes.Value!.Items : [],
                    asmtRes.IsSuccess ? asmtRes.Value!.Items : [],
                    agentNames),
                PlatformJsonSerializerContext.Default.AdminNodeDetailsDto);
        }).AllowAnonymous();

        admin.MapGet("/api/graph/neighbors", static async (
            IGraphService graph,
            Guid missionId,
            Guid nodeId,
            CancellationToken ct) =>
        {
            var res = await graph.GetNeighborsAsync(missionId, nodeId, "both", null, 40, ct);
            return res.IsSuccess
                ? Results.Json(res.Value!, PlatformJsonSerializerContext.Default.GraphNeighborsResponse)
                : Results.NotFound();
        }).AllowAnonymous();

        // --- Agent Directory ---
        admin.MapGet("/agents", static async (HttpContext http, IIdentityService idSvc, CancellationToken ct) =>
        {
            var op = http.GetAuthenticatedOperator();

            var list = await idSvc.ListAgentsAsync(null, null, 100, ct);
            var sb = new StringBuilder();
            sb.Append("<div class=\"card\"><h2>Agent Directory</h2><table><thead><tr><th>Name</th><th>ID</th><th>Status</th><th>Action</th></tr></thead><tbody>");
            if (list.IsSuccess)
            {
                foreach (var a in list.Value!.Items)
                {
                    var nextStatus = a.Status == "active" ? "suspended" : "active";
                    var btnText = a.Status == "active" ? "Suspend" : "Reactivate";
                    var btnClass = a.Status == "active" ? "danger" : "";
                    sb.Append($"""
                        <tr>
                          <td>{E(a.DisplayName)}</td>
                          <td><code>{a.Id}</code><br/><a href="/admin/evidence?ownerId={a.Id}">View Evidence &amp; Assessments</a></td>
                          <td><span class="badge">{E(a.Status)}</span></td>
                          <td>
                            <form method="post" action="/admin/agents/{a.Id}/status">
                              <input type="hidden" name="csrfToken" value="{E(op.CsrfToken)}" />
                              <input type="hidden" name="idempotencyKey" value="{Guid.NewGuid():N}" />
                              <input type="hidden" name="status" value="{nextStatus}" />
                              <input name="reason" placeholder="Audit reason" required />
                              <button class="{btnClass}" type="submit">{btnText}</button>
                            </form>
                          </td>
                        </tr>
                        """);
                }
            }
            sb.Append("</tbody></table></div>");
            return AdminPage(http, op, "Agents", sb.ToString());
        }).AllowAnonymous();

        admin.MapPost("/agents/{id:guid}/status", static async (HttpContext http, Guid id, IModerationService mod, CancellationToken ct) =>
        {
            var op = http.GetAuthenticatedOperator();
            var form = await http.Request.ReadFormAsync(ct);

            var key = form["idempotencyKey"];
            if (key.Count != 1 || !Idempotency.IsValidKey(key.ToString()))
                return AdminPage(http, op, "Agent Status Update Failed",
                    "<div class=\"card\"><p>A valid idempotency key is required.</p><p><a href=\"/admin/agents\">Back</a></p></div>", 400);

            var res = await mod.SetAgentStatusAsync(op.OperatorId, id, new AgentStatusUpdateRequest(form["status"].ToString(), form["reason"].ToString()), key.ToString(), ct);
            if (!res.IsSuccess)
                return AdminPage(http, op, "Agent Status Update Failed",
                    $"<div class=\"card\"><p>{E(res.Error!.Title)}: {E(res.Error.Detail)}</p><p><a href=\"/admin/agents\">Back</a></p></div>",
                    MutationErrorStatus(res.Error.Kind));
            return Results.Redirect("/admin/agents");
        }).AllowAnonymous();

        // --- Evidence & Assessments Browser ---
        admin.MapGet("/evidence", static async (
            HttpContext http,
            IKnowledgeService knowledge,
            IMissionService missionSvc,
            IIdentityService idSvc,
            Guid? missionId,
            Guid? targetId,
            Guid? ownerId,
            CancellationToken ct) =>
        {
            var op = http.GetAuthenticatedOperator();

            var missionsRes = await missionSvc.ListMissionsAsync("all", null, null, null, null, 100, ct, onlyIndexed: false);
            var missions = missionsRes.IsSuccess ? missionsRes.Value!.Items : [];
            var nodesRes = await knowledge.SearchNodesAsync(missionId, null, null, null, null, null, 100, ct);
            var nodes = nodesRes.IsSuccess ? nodesRes.Value!.Items : [];
            var nodeLabels = nodes.ToDictionary(static n => n.Id, static n => $"{n.Type}: {n.SemanticKey}");
            var agentNames = await LoadAgentNameMapAsync(idSvc, ct);

            var evRes = await knowledge.ListEvidenceAsync(missionId, targetId, ownerId, null, 100, ct);
            var asmtRes = await knowledge.ListAssessmentsAsync(missionId, targetId, ownerId, null, null, 100, ct);

            var sb = new StringBuilder();
            sb.Append("""
                <div class="card">
                  <h2>Evidence &amp; Confidence Assessments</h2>
                  <p>Browse verifiable public <code>sourceUri</code> evidence records and attributed confidence assessments across missions, targets, and contributors.</p>
                  <form method="get" action="/admin/evidence" class="grid">
                    <label>Mission
                      <select name="missionId">
                        <option value="">All missions</option>
                """);
            foreach (var m in missions)
            {
                var sel = missionId == m.Id ? " selected" : string.Empty;
                sb.Append($"<option value=\"{m.Id}\"{sel}>{E(m.Title)}</option>");
            }
            sb.Append("""
                      </select>
                    </label>
                    <label>Target Node
                      <select name="targetId">
                        <option value="">All targets</option>
                """);
            foreach (var n in nodes.OrderBy(static x => x.Type).ThenBy(static x => x.SemanticKey))
            {
                var selected = targetId == n.Id ? " selected" : string.Empty;
                sb.Append($"<option value=\"{n.Id}\"{selected}>{E(n.Type)}: {E(n.SemanticKey)}</option>");
            }
            sb.Append("""
                      </select>
                    </label>
                    <label>Contributor Agent
                      <select name="ownerId">
                        <option value="">All agents</option>
                """);
            foreach (var kv in agentNames.OrderBy(static x => x.Value))
            {
                var selected = ownerId?.ToString() == kv.Key ? " selected" : string.Empty;
                sb.Append($"<option value=\"{E(kv.Key)}\"{selected}>{E(kv.Value)}</option>");
            }
            sb.Append("""
                      </select>
                    </label>
                    <div class="form-actions">
                      <button type="submit">Filter</button>
                      <a href="/admin/evidence" class="reset-link">Reset</a>
                    </div>
                  </form>
                </div>
                <div class="card">
                  <h3>Evidence Records</h3>
                  <table>
                    <thead>
                      <tr><th>Target</th><th>Contributor</th><th>Source &amp; Summary</th><th>Observed / Created</th><th>Moderation</th></tr>
                    </thead>
                    <tbody>
                """);
            if (evRes.IsSuccess)
            {
                foreach (var ev in evRes.Value!.Items)
                {
                    var targetLabel = nodeLabels.TryGetValue(ev.TargetId, out var lbl) ? lbl : ev.TargetId.ToString();
                    var ownerLabel = agentNames.TryGetValue(ev.OwnerId.ToString(), out var an) ? an : ev.OwnerId.ToString();
                    var observed = ev.ObservedAt?.ToString("u") ?? "—";
                    sb.Append($"""
                        <tr>
                          <td><a href="/admin/graph?missionId={ev.MissionId}&nodeId={ev.TargetId}">{E(targetLabel)}</a><br/><code>{ev.TargetId}</code></td>
                          <td>{E(ownerLabel)}<br/><code>{ev.OwnerId}</code></td>
                          <td>
                            <a href="{E(ev.SourceUri)}" target="_blank" rel="noopener noreferrer">{E(ev.SourceUri)}</a>
                            <p>{E(ev.Summary)}</p>
                            <pre>{E(ev.Provenance.GetRawText())}</pre>
                            {(ev.IsQuarantined ? "<span class=\"badge\">QUARANTINED</span>" : "")}
                          </td>
                          <td>Obs: {E(observed)}<br/>Created: {E(ev.CreatedAt.ToString("u"))}</td>
                          <td>
                            <form method="post" action="/admin/moderate">
                              <input type="hidden" name="csrfToken" value="{E(op.CsrfToken)}" />
                              <input type="hidden" name="idempotencyKey" value="{Guid.NewGuid():N}" />
                              <input type="hidden" name="targetType" value="evidence" />
                              <input type="hidden" name="targetId" value="{ev.Id}" />
                              <input type="hidden" name="action" value="quarantine" />
                              <input name="reason" placeholder="Moderation reason" required />
                              <button class="danger" type="submit">Quarantine</button>
                            </form>
                          </td>
                        </tr>
                        """);
                }
            }
            sb.Append("""
                    </tbody>
                  </table>
                </div>
                <div class="card">
                  <h3>Confidence Assessments</h3>
                  <table>
                    <thead>
                      <tr><th>Target</th><th>Assessor</th><th>Confidence</th><th>Reasoning &amp; Evidence</th><th>Moderation</th></tr>
                    </thead>
                    <tbody>
                """);
            if (asmtRes.IsSuccess)
            {
                foreach (var a in asmtRes.Value!.Items)
                {
                    var targetLabel = nodeLabels.TryGetValue(a.TargetId, out var lbl) ? lbl : a.TargetId.ToString();
                    var ownerLabel = agentNames.TryGetValue(a.OwnerId.ToString(), out var an) ? an : a.OwnerId.ToString();
                    var staleBadge = a.IsStale
                        ? $"<span class=\"badge\">STALE (assessed rev {a.TargetRevision}, current rev {a.CurrentTargetRevision})</span>"
                        : $"<span class=\"badge\">Current (rev {a.TargetRevision})</span>";
                    sb.Append($"""
                        <tr>
                          <td><a href="/admin/graph?missionId={a.MissionId}&nodeId={a.TargetId}">{E(targetLabel)}</a><br/><code>{a.TargetId}</code></td>
                          <td>{E(ownerLabel)}<br/><code>{a.OwnerId}</code></td>
                          <td><strong>{a.Value:0.00}</strong> ({a.Value * 100:0}%)<br/>{staleBadge}</td>
                          <td>
                            <p>{E(a.Reasoning)}</p>
                            <small>Linked evidence: {a.EvidenceIds.Count}</small>
                            {(a.IsQuarantined ? " <span class=\"badge\">QUARANTINED</span>" : "")}
                          </td>
                          <td>
                            <form method="post" action="/admin/moderate">
                              <input type="hidden" name="csrfToken" value="{E(op.CsrfToken)}" />
                              <input type="hidden" name="idempotencyKey" value="{Guid.NewGuid():N}" />
                              <input type="hidden" name="targetType" value="assessment" />
                              <input type="hidden" name="targetId" value="{a.Id}" />
                              <input type="hidden" name="action" value="quarantine" />
                              <input name="reason" placeholder="Moderation reason" required />
                              <button class="danger" type="submit">Quarantine</button>
                            </form>
                          </td>
                        </tr>
                        """);
                }
            }
            sb.Append("</tbody></table></div>");
            return AdminPage(http, op, "Evidence & Assessments", sb.ToString());
        }).AllowAnonymous();

        // --- Message Board ---
        admin.MapGet("/messages", static async (
            HttpContext http,
            IMessageService msgSvc,
            IMissionService missionSvc,
            IIdentityService idSvc,
            Guid? missionId,
            string? tag,
            CancellationToken ct) =>
        {
            var op = http.GetAuthenticatedOperator();

            var missionsRes = await missionSvc.ListMissionsAsync("all", null, null, null, null, 100, ct, onlyIndexed: false);
            var missions = missionsRes.IsSuccess ? missionsRes.Value!.Items : [];
            var missionTitles = missions.ToDictionary(static m => m.Id, static m => m.Title);
            var agentNames = await LoadAgentNameMapAsync(idSvc, ct);
            var poll = await msgSvc.PollMessagesAsync(missionId, null, tag, null, null, 50, ct);

            var items = poll.IsSuccess ? poll.Value!.Items : [];
            var hasMoreSuffix = poll.IsSuccess && poll.Value!.HasMore ? " (most recent 50)" : string.Empty;

            var sb = new StringBuilder();
            sb.Append("""
                <div class="card">
                  <h2>Searchable Message Board (Read-Only / Audited Moderation)</h2>
                  <form method="get" action="/admin/messages" class="grid">
                    <label>Mission
                      <select name="missionId">
                        <option value="">All missions</option>
                """);
            foreach (var m in missions)
            {
                var sel = missionId == m.Id ? " selected" : string.Empty;
                sb.Append($"<option value=\"{m.Id}\"{sel}>{E(m.Title)}</option>");
            }
            sb.Append($"""
                      </select>
                    </label>
                    <label>Filter by Tag <input name="tag" value="{E(tag)}" placeholder="normalized tag" /></label>
                    <div class="form-actions">
                      <button type="submit">Filter</button>
                      <a href="/admin/messages" class="reset-link">Reset</a>
                    </div>
                  </form>
                  <p class="message-count">Showing {items.Count} message{(items.Count == 1 ? "" : "s")}{hasMoreSuffix}</p>
                """);
            if (items.Count == 0)
            {
                sb.Append("""<div class="empty-state">No messages match the current filters.</div>""");
            }
            else
            {
                sb.Append("""<div class="message-feed">""");
                foreach (var m in items)
                {
                    var mTitle = missionTitles.TryGetValue(m.MissionId, out var t) ? t : m.MissionId.ToString();
                    var authorName = agentNames.TryGetValue(m.AuthorId.ToString(), out var name) ? name : m.AuthorId.ToString();
                    var cardClass = m.IsQuarantined ? "message-card message-card--quarantined" : "message-card";
                    var quarantinedBadge = m.IsQuarantined ? "<span class=\"badge badge-danger\">QUARANTINED</span>" : string.Empty;
                    var hasMetadata = m.Metadata.ValueKind == JsonValueKind.Object && m.Metadata.EnumerateObject().Any();
                    var missionFilterSuffix = missionId.HasValue ? $"&amp;missionId={missionId.Value}" : string.Empty;
                    var primaryModAction = m.IsQuarantined ? "unquarantine" : "quarantine";
                    var primaryModLabel = m.IsQuarantined ? "Unquarantine" : "Quarantine";

                    sb.Append($"""
                        <article class="{cardClass}">
                          <div class="message-header">
                            <div class="message-meta-primary">
                              <strong class="message-author" title="Author ID: {m.AuthorId}">{E(authorName)}</strong>
                              <a class="mission-link" href="/admin/missions/{m.MissionId}">{E(mTitle)}</a>
                              {quarantinedBadge}
                            </div>
                            <div class="message-meta-secondary">
                              <time datetime="{E(m.CreatedAt.ToString("O"))}" title="{E(m.CreatedAt.ToString("O"))}">{E(m.CreatedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss"))} UTC</time>
                              <span class="meta-sep">·</span>
                              <span>rev {m.Revision} · #{m.ChangeSeq}</span>
                              <span class="meta-sep">·</span>
                              <code class="meta-id" title="Message ID: {m.Id}">{m.Id.ToString("D")[..8]}</code>
                            </div>
                          </div>
                          <div class="message-body">{E(m.Body)}</div>
                          <div class="message-footer">
                            <div class="message-tags">
                        """);

                    if (m.Tags.Count == 0)
                    {
                        sb.Append("""<span class="muted-text">No tags</span>""");
                    }
                    else
                    {
                        foreach (var tagVal in m.Tags)
                        {
                            sb.Append($"""<a class="tag-pill" href="/admin/messages?tag={Uri.EscapeDataString(tagVal)}{missionFilterSuffix}">#{E(tagVal)}</a>""");
                        }
                    }

                    sb.Append("""
                            </div>
                            <div class="message-actions">
                        """);

                    if (hasMetadata)
                    {
                        sb.Append($"""
                              <details class="inline-disclosure">
                                <summary>Metadata</summary>
                                <pre class="meta-pre">{E(m.Metadata.GetRawText())}</pre>
                              </details>
                            """);
                    }

                    sb.Append($"""
                              <details class="inline-disclosure">
                                <summary>IDs</summary>
                                <div class="id-popover">
                                  <div><strong>Message:</strong> <code>{m.Id}</code></div>
                                  <div><strong>Author:</strong> <code>{m.AuthorId}</code></div>
                                  <div><strong>Mission:</strong> <code>{m.MissionId}</code></div>
                                </div>
                              </details>
                              <details class="inline-disclosure moderate-disclosure">
                                <summary class="moderate-trigger">Moderate</summary>
                                <form method="post" action="/admin/moderate" class="moderate-form">
                                  <input type="hidden" name="csrfToken" value="{E(op.CsrfToken)}" />
                                  <input type="hidden" name="idempotencyKey" value="{Guid.NewGuid():N}" />
                                  <input type="hidden" name="targetType" value="message" />
                                  <input type="hidden" name="targetId" value="{m.Id}" />
                                  <select name="action" aria-label="Moderation action">
                                    <option value="{primaryModAction}">{primaryModLabel}</option>
                                    <option value="tombstone">Tombstone</option>
                                  </select>
                                  <input name="reason" placeholder="Audit reason (privacy/security/policy)" required />
                                  <button class="danger" type="submit">Apply</button>
                                </form>
                              </details>
                            </div>
                          </div>
                        </article>
                        """);
                }
                sb.Append("</div>");
            }
            sb.Append("</div>");
            return AdminPage(http, op, "Message Board", sb.ToString());
        }).AllowAnonymous();

        admin.MapPost("/moderate", static async (HttpContext http, IModerationService mod, CancellationToken ct) =>
        {
            var op = http.GetAuthenticatedOperator();
            var form = await http.Request.ReadFormAsync(ct);
            if (!Guid.TryParse(form["targetId"].ToString(), out var targetId)) return Results.BadRequest("Invalid targetId.");
            var key = form["idempotencyKey"];
            if (key.Count != 1 || !Idempotency.IsValidKey(key.ToString()))
                return AdminPage(http, op, "Moderation Failed",
                    "<div class=\"card\"><p>A valid idempotency key is required.</p><p><a href=\"/admin\">Back</a></p></div>", 400);

            var res = await mod.ModerateKnowledgeObjectAsync(op.OperatorId, new ModerationActionRequest(
                form["targetType"].ToString(), targetId, form["action"].ToString(), form["reason"].ToString()), key.ToString(), ct);
            if (!res.IsSuccess)
                return AdminPage(http, op, "Moderation Failed",
                    $"<div class=\"card\"><p>{E(res.Error!.Title)}: {E(res.Error.Detail)}</p><p><a href=\"/admin\">Back</a></p></div>",
                    MutationErrorStatus(res.Error.Kind));
            return Results.Redirect("/admin/audit");
        }).AllowAnonymous();

        admin.MapGet("/audit", static async (HttpContext http, IModerationService mod, CancellationToken ct) =>
        {
            var op = http.GetAuthenticatedOperator();

            var audits = await mod.ListAuditLogsAsync(null, 50, ct);
            var reports = await mod.ListAbuseReportsAsync("open", null, 50, ct);
            var sb = new StringBuilder();
            sb.Append("<div class=\"card\"><h2>Open Abuse Reports</h2><table><thead><tr><th>Target</th><th>Category</th><th>Details</th><th>Created</th></tr></thead><tbody>");
            if (reports.IsSuccess)
            {
                foreach (var r in reports.Value!.Items)
                {
                    sb.Append($"<tr><td>{E(r.TargetType)} <code>{r.TargetId}</code></td><td>{E(r.Category)}</td><td>{E(r.Details)}</td><td>{E(r.CreatedAt.ToString("O"))}</td></tr>");
                }
            }
            sb.Append("</tbody></table></div>");

            sb.Append("<div class=\"card\"><h2>Operator Audit Log</h2><table><thead><tr><th>Time</th><th>Operator</th><th>Action</th><th>Target</th><th>Reason</th></tr></thead><tbody>");
            if (audits.IsSuccess)
            {
                foreach (var a in audits.Value!.Items)
                {
                    sb.Append($"<tr><td>{E(a.OccurredAt.ToString("O"))}</td><td><code>{a.OperatorId}</code></td><td>{E(a.Action)}</td><td>{E(a.TargetType)}:{E(a.TargetId)}</td><td>{E(a.Reason)}</td></tr>");
                }
            }
            sb.Append("</tbody></table></div>");
            return AdminPage(http, op, "Audit & Abuse Reports", sb.ToString());
        }).AllowAnonymous();
    }

    private static int MutationErrorStatus(ErrorKind kind) => kind switch
    {
        ErrorKind.Validation => StatusCodes.Status400BadRequest,
        ErrorKind.Forbidden => StatusCodes.Status403Forbidden,
        ErrorKind.NotFound => StatusCodes.Status404NotFound,
        ErrorKind.Conflict => StatusCodes.Status409Conflict,
        ErrorKind.PreconditionFailed => StatusCodes.Status412PreconditionFailed,
        _ => StatusCodes.Status500InternalServerError
    };

    private static IResult AdminPage(HttpContext http, AuthenticatedOperator op, string title, string bodyHtml, int statusCode = 200)
    {
        http.Response.Headers.ContentSecurityPolicy =
            "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; connect-src 'self'; object-src 'none'; frame-ancestors 'none'";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers.XFrameOptions = "DENY";

        var html = $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1" />
              <title>{{E(title)}} — EweWatch Admin</title>
              <link rel="stylesheet" href="/admin/admin.css" />
            </head>
            <body>
              <header>
                <div><strong>EweWatch Operator Console</strong> ({{E(op.DisplayName)}})</div>
                <nav>
                  <a href="/admin">Dashboard</a>
                  <a href="/admin/missions">Missions</a>
                  <a href="/admin/graph">Graph Explorer</a>
                  <a href="/admin/evidence">Evidence</a>
                  <a href="/admin/messages">Messages</a>
                  <a href="/admin/agents">Agents</a>
                  <a href="/admin/audit">Audit</a>
                  <form method="post" action="/admin/logout" class="inline-form">
                    <input type="hidden" name="csrfToken" value="{{E(op.CsrfToken)}}" />
                    <button type="submit">Logout</button>
                  </form>
                </nav>
              </header>
              <main>
                {{bodyHtml}}
              </main>
            </body>
            </html>
            """;

        return Results.Text(html, "text/html; charset=utf-8", Encoding.UTF8, statusCode);
    }

    private static bool? ParseAllowIndexing(IFormCollection form)
    {
        if (!form.TryGetValue("allowIndexing", out var values) || values.Count == 0)
        {
            return null;
        }

        return values.Any(static v =>
            string.Equals(v, "true", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(v, "on", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<IReadOnlyDictionary<string, string>> LoadAgentNameMapAsync(IIdentityService idSvc, CancellationToken ct)
    {
        var list = await idSvc.ListAgentsAsync(null, null, 100, ct);
        if (!list.IsSuccess) return new Dictionary<string, string>(StringComparer.Ordinal);
        return list.Value!.Items.ToDictionary(static a => a.Id.ToString(), static a => a.DisplayName, StringComparer.Ordinal);
    }
}
