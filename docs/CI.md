# CI and tagged image releases

[The CI workflow](../.github/workflows/ci.yml) separates managed checks from native
container compilation. It does not deploy to production or publish MCP metadata.
Use the separate, manually triggered [post-deployment metadata workflow](./MCP_REGISTRY.md)
for MCP Registry publication. CI also runs its command-boundary safety tests
without contacting the registry or requesting credentials.

| Event | Managed build and all tests | Compose validation | Native AOT images | Registry writes |
| --- | --- | --- | --- | --- |
| PR targeting main / push to main | Yes | Yes | No | None |
| Manual workflow dispatch | Yes | Yes | x64 + ARM64 | None |
| Push `vMAJOR.MINOR.PATCH[-prerelease]` | Yes | Yes | x64 + ARM64 | Images, caches, release manifests |

Only a **push event on a version tag** can write images, registry caches, or release
manifests. Manual dispatch remains validation-only even when its selected ref is a
tag. Event-specific workflow concurrency groups keep manual runs from interfering
with real tag-push releases.

## Check safety

- Unit, PostgreSQL/Keycloak integration, and agent scenario tests all remain.
- Warnings remain errors. `dotnet build` produces managed binaries; only
  `dotnet publish` invokes native compilation. The projects retain `PublishAot=true`
  so the SDK automatically configures AOT/trim diagnostics and generated request
  delegates. CI does not override those framework defaults just to avoid a publish.
- Native linker/container checks run on tags and manual dispatch, not on ordinary
  PR/main builds. Static analyzers cannot replace the linker: dispatch the workflow
  before merging changes to serialization, reflection, native dependencies, or
  container build recipes when earlier AOT validation is warranted.
- Release publishing depends on all checks and both native architectures succeeding.
  Version/latest manifests are assembled from exact build digests without rebuilding.
  Bundle generation and managed tests run in parallel; native builds can begin as
  soon as the bundle is ready. Staging image/cache writes may precede test completion,
  but release-version and latest tags cannot.
- Release promotion uses GitHub's FIFO `queue: max` so newer pending promotions
  do not replace older ones. GitHub permits up to 100 pending jobs in this queue;
  additional jobs are cancelled at that documented limit. The pinned actionlint
  version does not yet recognize `concurrency.queue`, so only its unknown-key
  diagnostic for that property is ignored; GitHub still validates the workflow.
- Tag builds also start the native API image on each architecture and check liveness
  and the MCP server card. This startup smoke test does not require a real database;
  database and authentication behavior remain covered by the integration suite.
- Each architecture's build produces SBOM and provenance attestations. This replaces
  the previous scan of `api:latest`, which was not the configured remote image name.
  Registry interfaces may display the attestation manifests as `unknown/unknown`;
  these are metadata, not runnable architectures.
- Release image indexes carry descriptions for GitHub's package pages. Individual
  architecture images also carry description labels for container tooling.
- No release writes occur for PRs, pushes to main, or manual validation. Only
  obsolete non-tag runs are cancelled automatically. Existing tags are not replayed
  merely because this workflow changes; do not move a published release tag.

## Performance choices

- Non-AOT checks avoid the native compiler and image builds on the common path.
- NuGet is restored directly rather than archiving the whole package directory.
  The initial hosted measurement took 36 seconds for restore/build but two minutes
  to upload a roughly 1 GB package cache. Keep caching only where it saves time.
- Release builds use `ubuntu-24.04` (x64) and `ubuntu-24.04-arm` (ARM64) in parallel,
  with native .NET AOT SDK containers; no QEMU emulation or host clang installation.
- Both Dockerfiles come from `aspire publish`, preserving the AppHost as the source
  of truth. The CLI is pinned to the version in `aspire.config.json`.
- BuildKit registry caches are scoped per service and architecture and reusable
  across release tags. Manual runs read those caches and export only GitHub Actions
  caches. A first run may report missing cache sources; it still builds normally.

## Release procedure

After merging and deploying/testing as appropriate, push a new version tag on the
intended release commit. Images go to `ghcr.io/<lowercase-owner>/<repo>/{api,migrations}`.
Each image receives the exact Git tag (including `v`). Stable tags also update
`latest`; prerelease tags do not. The uploaded `deployment-bundle` references the
version-tagged images on tag runs and includes the generated Dockerfiles and Swarm
configuration. Tagged release bundles set the migrations service to zero replicas;
run migrations explicitly before starting new API replicas, as described in the
[deployment runbook](DEPLOYMENT_RUNBOOK.md). The bundle contains secret
*instructions*, not populated credential files.

Temporary `build-<run>-<attempt>-<arch>` image tags and `buildcache-<arch>` cache tags
are implementation artifacts, not deployment targets. Package cleanup policies
should preserve release tags and current caches. GitHub package access policies
must allow this repository's `GITHUB_TOKEN` to push its packages.

GitHub branch protection rules should require **Build and all tests** and
**Deployment bundle validation**, replacing the former **test-and-aot-build** check
if configured.
For native validation without publishing, select **Actions → CI → Run workflow**
and the desired branch. No version tag is created by the workflow.

References: [native hosted runners](https://docs.github.com/en/actions/reference/runners/github-hosted-runners),
[Docker's distributed multi-platform builds](https://docs.docker.com/build/ci/github-actions/multi-platform/).
[GitHub release concurrency queues](https://docs.github.com/en/actions/how-tos/write-workflows/choose-when-workflows-run/control-workflow-concurrency).
