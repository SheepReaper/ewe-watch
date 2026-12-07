# MCP Registry maintenance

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

## Release procedure (PowerShell 7)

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

Version `1.0.0` is already published: validate it, but do not republish it.
Published versions are immutable in the documented publishing flow; publish a new
unique version for changed metadata. Avoid a prerelease lower than an existing
stable version if the update needs to become latest. After an ambiguous failure,
query the registry before retrying. See the [versioning rules](https://modelcontextprotocol.io/registry/versioning).

There is no scheduled renewal. Keep the service and metadata accurate, preserve
access to the publishing GitHub account, and use `mcp-publisher status` to mark
discontinued versions deprecated or deleted. Monitor the onboarding request until
GitHub confirms inclusion; do not file duplicate requests for subsequent releases.

## Automation boundary

The script is an explicit post-deployment release step. It does not change the
existing CI/deployment pipeline, publish on every push, or copy local credentials
into CI. This checkout currently has no GitHub remote. If publishing later moves
to GitHub Actions, use the official registry's GitHub OIDC authentication with a
verified publishing namespace instead of storing a personal token.
