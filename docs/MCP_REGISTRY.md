# MCP Registry maintenance

For client authentication and interoperability, see the
[MCP client guide](MCP_CLIENT_GUIDE.md), served as `/mcp.md`, and the
[scope migration procedure](MCP_SCOPE_MIGRATION.md). Agentel listing preparation
is separate from official MCP Registry publication. Its [submission draft](agentel-mcp-submission.json)
can be checked with `pwsh -NoProfile -File scripts/Test-AgentelMcpSubmission.ps1`;
`-ReadyForSubmission` also requires a contact address and explicit consent. The
validator does not submit the form or make network requests. Verify the deployed
service and form requirements before submitting.

The root [server.json](../server.json) is the version-controlled publication manifest.
It describes the hosted service, not a downloadable package. Never put credentials
or internal infrastructure details in it.

## Current listing

- Name: `io.github.SheepReaper/ewe-watch`
- Initial published version: `1.0.0`
- [Official registry entry](https://registry.modelcontextprotocol.io/v0.1/servers/io.github.SheepReaper%2Fewe-watch/versions/1.0.0)
- [GitHub gallery onboarding request](https://github.com/github/github-mcp-server/discussions/4049)

Official registry publication does not itself guarantee appearance in VS Code's
default GitHub gallery. Initial onboarding is manually curated; after onboarding,
new versions can sync from the official registry.

## Post-deployment publishing with GitHub Actions (recommended)

1. Update the manifest and all advertised MCP versions together, then merge and
   push a matching release tag (`v1.0.1` for manifest version `1.0.1`, for example).
2. Deploy that release and complete normal application checks.
3. Open **Actions → Publish MCP metadata → Run workflow**. Select **main** as
   the workflow branch and enter the deployed **release_tag**.
4. Leave **dry_run** unchecked to publish, or check it to validate without any
   registry authentication or publication. Read the step output and run summary.

The [workflow](../.github/workflows/publish-mcp.yml) runs only from the default
branch. The selected tag must belong to default-branch history and contain the
manifest and MCP version declarations. It extracts those files from the exact tag
commit but executes the publisher script from the workflow branch, not tagged code.
**The original `v1.0.0` tag predates the manifest and is therefore not eligible for
this workflow. Do not move that tag; use a subsequent release containing the manifest.**

Before publication it verifies tag/source/manifest/deployed-card versions and the
deployed endpoint and identity. An identical active registry version is a no-op;
different metadata or an inactive existing version fails for manual review. Only
an explicit registry 404 permits a new publication; network/server failures do not.
Successful publication is verified against the complete metadata and active status.
Rerunning after success is safe. Per-tag FIFO concurrency serializes duplicate runs.

Authentication uses GitHub OIDC only when a missing version actually needs publishing.
No PAT, device authorization, or stored registry credential is needed in Actions.
The publisher binary is version-pinned and Sigstore-verified before use. See the
[official automation guide](https://modelcontextprotocol.io/registry/github-actions).

## Local fallback (PowerShell 7.4+)

1. For a new MCP release, choose a unique semantic version and update the manifest
   plus the MCP `ServerInfo` in [Program.cs](../src/Platform.Api/Program.cs) and both
   server-card versions in [DiscoveryEndpoints.cs](../src/Platform.Api/Endpoints/DiscoveryEndpoints.cs).
   Keep endpoint, website, description, and transport accurate. No new publication
   is necessary for an ordinary deployment with unchanged listing metadata.
2. Build, test, and deploy normally. The release command checks the deployed card,
   so do not publish an undeployed version. This check is not a deployment health
   test or authenticated MCP smoke test; perform those separately.
3. Install the official `mcp-publisher` CLI following the
   [publishing guide](https://modelcontextprotocol.io/registry/quickstart).
   Authenticate as SheepReaper using `mcp-publisher login github` when needed.
   Complete the displayed device flow; do not commit publisher tokens.
4. From the repository root, validate without publishing:

   ```powershell
   ./scripts/Publish-McpRegistry.ps1
   ```

5. Explicitly publish and verify:

   ```powershell
   ./scripts/Publish-McpRegistry.ps1 -Publish
   ```

   Both commands accept `-PublisherPath 'C:/tools/mcp-publisher.exe'` when the CLI
   is not on PATH. Publication uses the registry saved by the CLI login; use the
   official registry for production. The script verifies the result there.

Version `1.0.0` is already published; an identical active entry is skipped even
with `-Publish`, without attempting authentication or another publication.
Published versions are immutable in the documented publishing flow; publish a new
unique version for changed metadata. Avoid a prerelease lower than an existing
stable version if the update needs to become latest. After an ambiguous failure,
query the registry before retrying. See the [versioning rules](https://modelcontextprotocol.io/registry/versioning).

There is no scheduled renewal. Keep the service and metadata accurate, preserve
access to the publishing GitHub account, and use `mcp-publisher status` to mark
discontinued versions deprecated or deleted. Monitor the onboarding request until
GitHub confirms inclusion; do not file duplicate requests for subsequent releases.

## Automation boundary

Metadata publication is an explicit post-deployment step, separate from tagged
image builds. This workflow has no push, schedule, deployment, or webhook trigger.
Image publication alone does not prove the matching service is deployed. When
deployment is automated, it can invoke this same validation/publishing process
after verifying the deployed release; no separate webhook receiver is needed now.
