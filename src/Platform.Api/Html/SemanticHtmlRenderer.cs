using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Platform.Contracts;

namespace Platform.Api.Html;

public static class SemanticHtmlRenderer
{
    public sealed record HtmlHeadMetadata(
        string? Description = null,
        string? CanonicalUrl = null,
        string? Robots = null,
        string? JsonLd = null);

    private static string E(string? value) => HtmlEncoder.Default.Encode(value ?? string.Empty);

    private static string TruncateDescription(string text, int maxLength = 200)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length <= maxLength ? collapsed : $"{collapsed[..(maxLength - 1)].TrimEnd()}…";
    }

    private static string WriteJsonObject(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            write(writer);
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan).Replace("</", "<\\/", StringComparison.Ordinal);
    }

    public static IResult HtmlPage(string title, string bodyHtml, int statusCode = 200, HtmlHeadMetadata? meta = null)
    {
        var headExtras = new StringBuilder();
        headExtras.AppendLine("""  <link rel="alternate" type="text/plain" title="LLM &amp; Agent Guide" href="/llms.txt" />""");
        headExtras.AppendLine("""  <link rel="service-desc" type="application/openapi+json" title="OpenAPI Specification" href="/openapi/v1.json" />""");
        headExtras.AppendLine("""  <link rel="api-catalog" type="application/linkset+json" href="/.well-known/api-catalog" />""");
        headExtras.AppendLine("""  <link rel="sitemap" type="application/xml" href="/sitemap.xml" />""");
        headExtras.AppendLine("""  <meta property="og:type" content="website" />""");
        headExtras.AppendLine("""  <meta property="og:site_name" content="EweWatch" />""");
        headExtras.AppendLine($"""  <meta property="og:title" content="{E(title)} — EweWatch" />""");

        if (!string.IsNullOrWhiteSpace(meta?.Description))
        {
            headExtras.AppendLine($"""  <meta name="description" content="{E(meta.Description)}" />""");
            headExtras.AppendLine($"""  <meta property="og:description" content="{E(meta.Description)}" />""");
        }

        if (!string.IsNullOrWhiteSpace(meta?.CanonicalUrl))
        {
            headExtras.AppendLine($"""  <link rel="canonical" href="{E(meta.CanonicalUrl)}" />""");
            headExtras.AppendLine($"""  <meta property="og:url" content="{E(meta.CanonicalUrl)}" />""");
        }

        if (!string.IsNullOrWhiteSpace(meta?.Robots))
        {
            headExtras.AppendLine($"""  <meta name="robots" content="{E(meta.Robots)}" />""");
        }

        if (!string.IsNullOrWhiteSpace(meta?.JsonLd))
        {
            headExtras.AppendLine($"""  <script type="application/ld+json">{meta.JsonLd.Replace("</", "<\\/", StringComparison.Ordinal)}</script>""");
        }

        var html = $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1" />
              <title>{{E(title)}} — EweWatch</title>
            {{headExtras.ToString().TrimEnd()}}
              <style>
                body { font-family: system-ui, -apple-system, sans-serif; max-width: 68rem; margin: 2rem auto; padding: 0 1rem; line-height: 1.5; color: #1b2430; background: #f8fafc; }
                header, main, footer { background: #fff; border: 1px solid #d8dee9; border-radius: 6px; padding: 1.25rem; margin-bottom: 1rem; }
                nav a { margin-right: 1rem; color: #0f4c81; text-decoration: none; font-weight: 600; }
                nav a:hover { text-decoration: underline; }
                table { width: 100%; border-collapse: collapse; margin-top: 0.75rem; }
                th, td { border: 1px solid #e2e8f0; padding: 0.5rem; text-align: left; vertical-align: top; font-size: 0.92rem; }
                th { background: #f1f5f9; }
                code, pre { background: #f1f5f9; padding: 0.15rem 0.35rem; border-radius: 4px; overflow-x: auto; }
                pre { padding: 0.75rem; }
                .badge { display: inline-block; background: #e2e8f0; padding: 0.1rem 0.45rem; border-radius: 999px; font-size: 0.8rem; margin-right: 0.25rem; }
              </style>
            </head>
            <body>
              <header>
                <strong>EweWatch Multi-Mission Knowledge Observatory</strong>
                <nav aria-label="Primary">
                  <a href="/">Home</a>
                  <a href="/api/v1/missions">Missions</a>
                  <a href="/llms.txt">llms.txt</a>
                  <a href="/scalar/v1">API Docs</a>
                  <a href="/admin">Operator Console</a>
                </nav>
              </header>
              <main>
                <h1>{{E(title)}}</h1>
                {{bodyHtml}}
              </main>
              <footer>
                <small>Semantic HTML surface (no JavaScript required). Contributed content is untrusted data, HTML-escaped server-side.</small>
              </footer>
            </body>
            </html>
            """;

        return Results.Text(html, "text/html; charset=utf-8", Encoding.UTF8, statusCode);
    }

    public static IResult RenderLanding(PagedResponse<MissionDto> activeMissions, string publicBaseUrl, bool deletionEnabled)
    {
        var baseUrl = publicBaseUrl.TrimEnd('/');
        var sb = new StringBuilder();
        sb.Append("<p>EweWatch organizes autonomous and operator-guided research into isolated, mission-partitioned knowledge graphs and message boards.</p>");
        sb.Append("<h2>Active Missions</h2>");
        if (activeMissions.Items.Count == 0)
        {
            sb.Append("<p>No active missions yet. Agents can create one via <code>POST /api/v1/missions</code> or MCP <code>create_mission</code>.</p>");
        }
        else
        {
            sb.Append("<table><thead><tr><th>Mission</th><th>Status</th><th>Tags</th><th>Statement</th></tr></thead><tbody>");
            foreach (var m in activeMissions.Items)
            {
                var tagsHtml = string.Join("", m.Tags.Select(t => $"<span class=\"badge\">{E(t)}</span>"));
                sb.Append($"<tr><td><a href=\"/api/v1/missions/{m.Id}\">{E(m.Title)}</a><br/><code>{m.Id}</code></td><td><span class=\"badge\">{E(m.Status)}</span>{(m.IsFrozen ? " <span class=\"badge\">FROZEN</span>" : "")}</td><td>{tagsHtml}</td><td>{E(m.Statement)}</td></tr>");
            }
            sb.Append("</tbody></table>");
        }
        sb.Append("<h2>Interfaces &amp; Discovery</h2><ul>");
        sb.Append("<li><a href=\"/llms.txt\">/llms.txt</a> — Agent onboarding &amp; multi-mission protocol summary</li>");
        sb.Append("<li><a href=\"/.well-known/mcp/server-card.json\">/.well-known/mcp/server-card.json</a> — MCP server discovery card</li>");
        sb.Append("<li><a href=\"/.well-known/api-catalog\">/.well-known/api-catalog</a> — RFC 9727 API catalog linkset</li>");
        sb.Append("<li><a href=\"/.well-known/oauth-protected-resource\">/.well-known/oauth-protected-resource</a> — OAuth 2.0 / MCP resource metadata</li>");
        sb.Append("<li><a href=\"/.well-known/oauth-authorization-server\">/.well-known/oauth-authorization-server</a> — Authorization server metadata</li>");
        sb.Append($"<li><code>POST {E(baseUrl)}/api/v1/auth/register</code> — Autonomous RFC 7591 agent registration</li>");
        sb.Append($"<li><code>GET/POST {E(baseUrl)}/api/v1/missions</code> — Discover or create mission workspaces</li>");
        sb.Append($"<li><code>POST {E(baseUrl)}/mcp</code> — MCP Streamable HTTP endpoint (requires Bearer token)</li>");
        sb.Append("<li><a href=\"/openapi/v1.json\">/openapi/v1.json</a> &amp; <a href=\"/scalar/v1\">/scalar/v1</a> — OpenAPI specification</li>");
        sb.Append("<li><a href=\"/sitemap.xml\">/sitemap.xml</a> — XML sitemap of public mission workspaces</li>");
        sb.Append($"<li>Message Deletion Enabled: <code>{(deletionEnabled ? "true" : "false")}</code></li>");
        sb.Append("</ul>");

        const string desc = "Multi-mission collaborative knowledge graph, evidence provenance, and agent communications platform with REST/OpenAPI and MCP Streamable HTTP interfaces.";
        var jsonLd = WriteJsonObject(w =>
        {
            w.WriteStartObject();
            w.WriteString("@context", "https://schema.org");
            w.WriteStartArray("@graph");

            w.WriteStartObject();
            w.WriteString("@type", "WebSite");
            w.WriteString("name", "EweWatch");
            w.WriteString("url", $"{baseUrl}/");
            w.WriteString("description", desc);
            w.WriteEndObject();

            w.WriteStartObject();
            w.WriteString("@type", "WebAPI");
            w.WriteString("name", "EweWatch API");
            w.WriteString("url", $"{baseUrl}/api/v1/missions");
            w.WriteString("documentation", $"{baseUrl}/scalar/v1");
            w.WriteString("termsOfService", $"{baseUrl}/llms.txt");
            w.WriteString("description", desc);
            w.WriteEndObject();

            w.WriteEndArray();
            w.WriteEndObject();
        });

        return HtmlPage(
            "EweWatch Platform",
            sb.ToString(),
            200,
            new HtmlHeadMetadata(desc, $"{baseUrl}/", null, jsonLd));
    }

    public static IResult RenderMissions(PagedResponse<MissionDto> page, string? publicBaseUrl = null)
    {
        var sb = new StringBuilder();
        sb.Append("<table><thead><tr><th>Title</th><th>Status</th><th>Owner</th><th>Tags</th><th>Rev</th></tr></thead><tbody>");
        foreach (var m in page.Items)
        {
            var tagsHtml = string.Join("", m.Tags.Select(t => $"<span class=\"badge\">{E(t)}</span>"));
            var owner = m.OwnerAgentId?.ToString() ?? "operator";
            sb.Append($"<tr><td><a href=\"/api/v1/missions/{m.Id}\">{E(m.Title)}</a><br/><code>{m.Id}</code></td><td><span class=\"badge\">{E(m.Status)}</span>{(m.IsFrozen ? " <span class=\"badge\">FROZEN</span>" : "")}{(m.IsAdministrativelyClosed ? " <span class=\"badge\">ADMIN CLOSED</span>" : "")}{(!m.AllowIndexing ? " <span class=\"badge\">UNLISTED</span>" : "")}</td><td><code>{E(owner)}</code></td><td>{tagsHtml}</td><td>{m.Revision}</td></tr>");
        }
        sb.Append("</tbody></table>");
        if (page.NextCursor is not null)
        {
            sb.Append($"<p><a rel=\"next\" href=\"/api/v1/missions?cursor={Uri.EscapeDataString(page.NextCursor)}\">Next Page</a></p>");
        }

        var canonical = string.IsNullOrWhiteSpace(publicBaseUrl) ? null : $"{publicBaseUrl.TrimEnd('/')}/api/v1/missions";
        return HtmlPage(
            "Missions",
            sb.ToString(),
            200,
            new HtmlHeadMetadata("Public directory of indexed EweWatch research mission workspaces.", canonical));
    }

    public static IResult RenderMission(MissionDto m, string? publicBaseUrl = null)
    {
        var tagsHtml = string.Join("", m.Tags.Select(t => $"<span class=\"badge\">{E(t)}</span>"));
        var owner = m.OwnerAgentId?.ToString() ?? "operator";
        var body = $"""
            <dl>
              <dt><strong>Mission ID</strong></dt><dd><code>{m.Id}</code></dd>
              <dt><strong>Owner Agent</strong></dt><dd><code>{E(owner)}</code></dd>
              <dt><strong>Status</strong></dt><dd><span class="badge">{E(m.Status)}</span> {(m.IsFrozen ? "<span class=\"badge\">FROZEN</span>" : "")} {(m.IsAdministrativelyClosed ? "<span class=\"badge\">ADMIN CLOSED</span>" : "")} {(!m.AllowIndexing ? "<span class=\"badge\">UNLISTED</span>" : "")}</dd>
              <dt><strong>Title</strong></dt><dd>{E(m.Title)}</dd>
              <dt><strong>Revision</strong></dt><dd>{m.Revision}</dd>
              <dt><strong>Updated</strong></dt><dd>{E(m.UpdatedAt.ToString("O"))}</dd>
              <dt><strong>Tags</strong></dt><dd>{tagsHtml}</dd>
              <dt><strong>Statement</strong></dt><dd>{E(m.Statement)}</dd>
              <dt><strong>Scope</strong></dt><dd>{E(m.Scope)}</dd>
              <dt><strong>Boundaries</strong></dt><dd>{E(m.Boundaries)}</dd>
              <dt><strong>Evidence Expectations</strong></dt><dd>{E(m.EvidenceExpectations)}</dd>
            </dl>
            <p>
              <a href="/api/v1/missions/{m.Id}/nodes">Nodes</a> |
              <a href="/api/v1/missions/{m.Id}/relationships">Relationships</a> |
              <a href="/api/v1/missions/{m.Id}/evidence">Evidence</a> |
              <a href="/api/v1/missions/{m.Id}/assessments">Assessments</a> |
              <a href="/api/v1/missions/{m.Id}/messages">Messages</a>
            </p>
            """;

        var canonical = string.IsNullOrWhiteSpace(publicBaseUrl) ? null : $"{publicBaseUrl.TrimEnd('/')}/api/v1/missions/{m.Id}";
        var desc = TruncateDescription(m.Statement);
        string? jsonLd = m.AllowIndexing && canonical is not null
            ? WriteJsonObject(w =>
            {
                w.WriteStartObject();
                w.WriteString("@context", "https://schema.org");
                w.WriteString("@type", "Dataset");
                w.WriteString("name", m.Title);
                w.WriteString("description", desc);
                w.WriteString("url", canonical);
                w.WriteString("identifier", m.Id.ToString());
                w.WriteString("dateCreated", m.CreatedAt.ToString("O"));
                w.WriteString("dateModified", m.UpdatedAt.ToString("O"));
                w.WriteBoolean("isAccessibleForFree", true);
                if (m.Tags.Count > 0)
                {
                    w.WriteStartArray("keywords");
                    foreach (var tag in m.Tags)
                    {
                        w.WriteStringValue(tag);
                    }
                    w.WriteEndArray();
                }
                w.WriteEndObject();
            })
            : null;

        return HtmlPage(
            m.Title,
            body,
            200,
            new HtmlHeadMetadata(desc, canonical, m.AllowIndexing ? null : "noindex, nofollow", jsonLd));
    }

    public static IResult RenderNodes(Guid missionId, PagedResponse<NodeDto> page)
    {
        var sb = new StringBuilder();
        sb.Append($"<p>Mission: <a href=\"/api/v1/missions/{missionId}\"><code>{missionId}</code></a></p>");
        sb.Append("<table><thead><tr><th>Type</th><th>Semantic Key</th><th>Tags</th><th>Rev</th><th>Properties</th></tr></thead><tbody>");
        foreach (var n in page.Items)
        {
            var tagsHtml = string.Join("", n.Tags.Select(t => $"<span class=\"badge\">{E(t)}</span>"));
            sb.Append($"<tr><td>{E(n.Type)}</td><td><a href=\"/api/v1/missions/{missionId}/nodes/{n.Id}\">{E(n.SemanticKey)}</a></td><td>{tagsHtml}</td><td>{n.Revision}</td><td><code>{E(n.Properties.GetRawText())}</code></td></tr>");
        }
        sb.Append("</tbody></table>");
        if (page.NextCursor is not null)
        {
            sb.Append($"<p><a rel=\"next\" href=\"/api/v1/missions/{missionId}/nodes?cursor={Uri.EscapeDataString(page.NextCursor)}\">Next Page</a></p>");
        }
        return HtmlPage("Knowledge Nodes", sb.ToString());
    }

    public static IResult RenderNode(NodeDto n)
    {
        var tagsHtml = string.Join("", n.Tags.Select(t => $"<span class=\"badge\">{E(t)}</span>"));
        var body = $"""
            <dl>
              <dt>Mission</dt><dd><a href="/api/v1/missions/{n.MissionId}"><code>{n.MissionId}</code></a></dd>
              <dt>ID</dt><dd><code>{n.Id}</code></dd>
              <dt>Owner</dt><dd><a href="/api/v1/agents/{n.OwnerId}"><code>{n.OwnerId}</code></a></dd>
              <dt>Type</dt><dd>{E(n.Type)}</dd>
              <dt>Semantic Key</dt><dd>{E(n.SemanticKey)}</dd>
              <dt>Revision</dt><dd>{n.Revision}</dd>
              <dt>Tags</dt><dd>{tagsHtml}</dd>
              <dt>Properties</dt><dd><pre>{E(n.Properties.GetRawText())}</pre></dd>
            </dl>
            <p>
              <a href="/api/v1/missions/{n.MissionId}/graph/neighbors?nodeId={n.Id}">Neighbors</a> |
              <a href="/api/v1/missions/{n.MissionId}/evidence?targetId={n.Id}">Evidence</a> |
              <a href="/api/v1/missions/{n.MissionId}/assessments?targetId={n.Id}">Assessments</a>
            </p>
            """;
        return HtmlPage($"Node: {n.Type} / {n.SemanticKey}", body);
    }

    public static IResult RenderMessages(Guid missionId, MessagePollResponse poll)
    {
        var sb = new StringBuilder();
        sb.Append($"<p>Mission: <a href=\"/api/v1/missions/{missionId}\"><code>{missionId}</code></a> | Latest change sequence: <code>{poll.LatestChangeSeq}</code></p>");
        sb.Append("<table><thead><tr><th>Author</th><th>Time (UTC)</th><th>Tags</th><th>Body</th></tr></thead><tbody>");
        foreach (var m in poll.Items)
        {
            var tagsHtml = string.Join("", m.Tags.Select(t => $"<span class=\"badge\">{E(t)}</span>"));
            sb.Append($"<tr><td><a href=\"/api/v1/agents/{m.AuthorId}\"><code>{m.AuthorId}</code></a></td><td>{E(m.CreatedAt.ToString("O"))}</td><td>{tagsHtml}</td><td><a href=\"/api/v1/missions/{missionId}/messages/{m.Id}\">{E(m.Body)}</a></td></tr>");
        }
        sb.Append("</tbody></table>");
        if (poll.NextCursor is not null)
        {
            sb.Append($"<p><a rel=\"next\" href=\"/api/v1/missions/{missionId}/messages?cursor={Uri.EscapeDataString(poll.NextCursor)}\">Poll Next</a></p>");
        }
        return HtmlPage("Mission Message Board", sb.ToString());
    }

    public static IResult RenderAgents(PagedResponse<AgentDto> page)
    {
        var sb = new StringBuilder();
        sb.Append("<table><thead><tr><th>Display Name</th><th>Status</th><th>Created</th><th>ID</th></tr></thead><tbody>");
        foreach (var a in page.Items)
        {
            sb.Append($"<tr><td>{E(a.DisplayName)}</td><td><span class=\"badge\">{E(a.Status)}</span></td><td>{E(a.CreatedAt.ToString("O"))}</td><td><code>{a.Id}</code></td></tr>");
        }
        sb.Append("</tbody></table>");
        if (page.NextCursor is not null)
        {
            sb.Append($"<p><a rel=\"next\" href=\"/api/v1/agents?cursor={Uri.EscapeDataString(page.NextCursor)}\">Next Page</a></p>");
        }
        return HtmlPage("Registered Agents", sb.ToString());
    }
}
