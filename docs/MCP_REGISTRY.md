# MCP Registry maintenance

[server.template.json](../server.template.json) owns the descriptive metadata and
connection information, not a release version. `aspire publish` produces
`server.json` and `build-identity.json` in its output bundle. Never add credentials
or internal infrastructure details to these files.

## One version source

MinVer derives versions from Git history with the `v` prefix: a `v1.2.3` tag builds
version `1.2.3`; untagged commits receive MinVer prerelease versions. No version
strings need editing in C# or the template. All projects use the same centrally
pinned MinVer package as a private build dependency.

[Directory.Build.targets](../Directory.Build.targets) stamps the computed version
and full Git revision into standard assembly metadata. Both the MCP handshake and
server card use that version. The card additionally exposes `revision`.

CI fetches full history for managed builds and bundle generation. The bundle's
identity is passed explicitly to both native image builds as `MINVER_VERSION` and
`BUILD_REVISION`; generated Dockerfiles also have build-derived defaults for local
Aspire builds. Git-free builds cannot silently invent a revision. The same version
and revision are used on both architectures. The SDK's informational version and
assembly metadata remain available in the binaries; MinVer is not a runtime service.

## Post-deployment publishing with GitHub Actions

1. Edit descriptive metadata in the template only when necessary. Merge the release
   code, then push its version tag. Do not move an existing release tag.
2. Wait for the tag's **CI** workflow to succeed, then deploy its images and perform
   normal application checks.
3. Open **Actions → Publish MCP metadata → Run workflow**. Select **main** as the
   workflow branch and enter the deployed **release_tag**.
4. Leave **dry_run** unchecked to publish, or check it to validate without registry
   authentication or publication. Read the step output and run summary.

The [workflow](../.github/workflows/publish-mcp.yml) runs publisher code only from
the default branch. It resolves the tag to an ancestor commit, locates a successful
CI **tag-push** run for that exact commit/tag, and downloads its `deployment-bundle`
using the authenticated artifact action. It does not rebuild or execute tagged
code. The artifact must still exist (CI retention is 14 days); retain the original
bundle for later local publication if needed. A branch CI run is not substituted
for a tagged release run, since it may have a different MinVer prerelease version.

The publisher verifies tag/manifest/build versions, binds the bundle revision to
the selected Git commit, and checks the live server card's version, revision,
endpoint, transport, and identity. A matching version but wrong commit fails before
authentication. This checks the build-advertised revision, not container-digest
attestation. Registry lookup outages, null responses, metadata conflicts, and
inactive existing entries fail closed. An identical active version is a no-op.
Only an explicit 404 permits publishing, followed by full metadata/status verification.

OIDC authentication happens only for a missing version that needs publication.
No PAT or device authorization is required in Actions. The CLI is version-pinned
and Sigstore-verified. Per-tag FIFO concurrency serializes duplicate runs.
See the [official automation guide](https://modelcontextprotocol.io/registry/github-actions).

## Local fallback (PowerShell 7.4+)

Use the exact deployed release checkout and its generated or retained bundle:

```powershell
aspire publish -o artifacts/aspire-publish
./scripts/Publish-McpRegistry.ps1
# When publication is needed, authenticate locally once:
mcp-publisher login github
./scripts/Publish-McpRegistry.ps1 -Publish
```

`-ReleaseDirectory` accepts another bundle directory. `-ReleaseTag` and
`-ExpectedRevision` can explicitly bind local publication to the intended release.
`-PublisherPath` selects a CLI not on PATH. Use the official registry for the CLI
login; GitHub OIDC mode explicitly chooses that registry. No source-code regexes
or manual version edits are used.

## Existing listing and automation boundary

- Registry name: `io.github.SheepReaper/ewe-watch`
- [Initial 1.0.0 entry](https://registry.modelcontextprotocol.io/v0.1/servers/io.github.SheepReaper%2Fewe-watch/versions/1.0.0)
- [GitHub gallery onboarding request](https://github.com/github/github-mcp-server/discussions/4049)

Old releases without MinVer build identity and a successful tagged CI bundle are
not eligible for the new workflow. Do not retag them. Published versions remain
immutable; descriptive changes require a new version. Initial GitHub gallery
onboarding is separate; subsequent versions can sync after acceptance.

There is no periodic renewal. Use `mcp-publisher status` for deliberate lifecycle
changes. Metadata publication remains an explicit post-deployment step, not a push,
schedule, or webhook trigger. Image publication alone does not prove deployment.
