# EweWatch Deployment & Operations Runbook

## 1. Architecture Summary
- **Runtime**: .NET 11 Native AOT (`Platform.Api` and `Platform.Migrations`) on `runtime-deps:11.0-resolute-chiseled-extra` (`linux/amd64` and `linux/arm64`).
- **Persistence**: Single PostgreSQL 18 instance with separate databases and least-privilege roles (`ewewatch` / `ewewatch_app` and `keycloak` / `keycloak_app`).
- **Identity Authority**: Keycloak `26.5.0` mounted at `/auth` with `ewe-watch-realm.json` imported at first boot.
- **Ingress**: Cloudflare Tunnel (`cloudflared`) is the sole public ingress. No host ports are published by Swarm services. `/auth` and `/auth/*` route to `keycloak:8080`; all other paths on `${EWEWATCH_HOSTNAME}` route to `api:8080`; unmatched hostnames return `404`.

## 2. Host Directories, Secrets & Cloudflare Tunnel Setup
The published bundle mounts read-only configs and secrets from `/mnt/swarm/config/<stack-name>/` and persistent data from `/mnt/swarm/data/<stack-name>/` (default stack name: `ewe-watch`):

1. Create host directories and set permissions on the Swarm storage node:
   ```bash
   mkdir -p /mnt/swarm/config/ewe-watch/secrets \
            /mnt/swarm/data/ewe-watch/postgres \
            /mnt/swarm/data/ewe-watch/dataprotection
   chmod +x /mnt/swarm/config/ewe-watch/postgres/init-dbs.sh \
            /mnt/swarm/config/ewe-watch/keycloak/entrypoint-wrapper.sh
   # postgres:18-alpine runs as UID/GID 70; Platform.Api runs as non-root $APP_UID (1654)
   chown -R 70:70 /mnt/swarm/data/ewe-watch/postgres && chmod 700 /mnt/swarm/data/ewe-watch/postgres
   chown -R 1654:1654 /mnt/swarm/data/ewe-watch/dataprotection && chmod 700 /mnt/swarm/data/ewe-watch/dataprotection
   ```
   If using multi-node Swarm scheduling, optionally label the storage node (e.g., `node.labels.ewewatch.db == true`) and pass `Parameters__db-node-constraint="node.labels.ewewatch.db == true"` during `aspire publish`.

2. Populate the 6 read-only secret files under `/mnt/swarm/config/ewe-watch/secrets/` (single-line values with no trailing newline, e.g., `printf '%s' '...' > file`; never store secrets in git or images):
   - `db_postgres_superuser_password` — PostgreSQL superuser (`postgres`) password
   - `db_app_password` — PostgreSQL password for `ewewatch_app`
   - `db_keycloak_password` — PostgreSQL password for `keycloak_app`
   - `kc_bootstrap_admin_password` — Initial Keycloak `bootstrap-admin` password
   - `operator_client_secret` — Client secret for `ewe-watch-operator` in Keycloak
   - `cloudflared_token` — Remotely-managed Cloudflare Tunnel token (`TUNNEL_TOKEN_FILE`)

   Because these services run as non-root UIDs (`postgres=70`, `keycloak=1000`, `api/migrations=1654`, `cloudflared=65532`), bind-mounted secrets owned by `root:root` with mode `600` will fail with permission denied. Set least-privilege per-container ownership and read-only modes:
   ```bash
   chown 70:70 /mnt/swarm/config/ewe-watch/secrets/db_postgres_superuser_password && chmod 400 /mnt/swarm/config/ewe-watch/secrets/db_postgres_superuser_password
   chown 1654:70 /mnt/swarm/config/ewe-watch/secrets/db_app_password && chmod 440 /mnt/swarm/config/ewe-watch/secrets/db_app_password
   chown 1000:70 /mnt/swarm/config/ewe-watch/secrets/db_keycloak_password && chmod 440 /mnt/swarm/config/ewe-watch/secrets/db_keycloak_password
   chown 1000:1000 /mnt/swarm/config/ewe-watch/secrets/kc_bootstrap_admin_password && chmod 400 /mnt/swarm/config/ewe-watch/secrets/kc_bootstrap_admin_password
   chown 1654:1654 /mnt/swarm/config/ewe-watch/secrets/operator_client_secret && chmod 400 /mnt/swarm/config/ewe-watch/secrets/operator_client_secret
   chown 65532:65532 /mnt/swarm/config/ewe-watch/secrets/cloudflared_token && chmod 400 /mnt/swarm/config/ewe-watch/secrets/cloudflared_token
   ```

3. Configure public hostname routes on your remotely-managed Cloudflare Tunnel in the Cloudflare Zero Trust Dashboard (in order):
   - `watch.sheepreaper.com` with path `^/auth(/.*)?$` (or `/auth*`) → `http://keycloak:8080`
   - `watch.sheepreaper.com` (catch-all path) → `http://api:8080`

4. On initial Keycloak bootstrap, log into `https://watch.sheepreaper.com/auth` as `bootstrap-admin`, set the `ewe-watch-operator` client secret to match `/mnt/swarm/config/ewe-watch/secrets/operator_client_secret`, and create initial operator user(s) with the `operator` realm role (`ewe-watch-realm.json` is rendered automatically with `https://watch.sheepreaper.com/admin/callback`).

## 3. Publishing Swarm Stack, Pushing `:latest` Images & Portainer Updates
[Platform.AppHost/Program.cs](../src/Platform.AppHost/Program.cs) configures Aspire 17 required parameters (`registry-endpoint`, `registry-repository`, `stack-name`, `public-hostname` in [Platform.AppHost/appsettings.json](../src/Platform.AppHost/appsettings.json)), optional parameters (`otlp-endpoint`, `db-node-constraint`, `trusted-proxies`, `api-replicas`, `cloudflared-replicas`, `target-platform`), and multi-arch Linux Buildx targets (`ContainerTargetPlatform.AllLinux` = `linux/amd64,linux/arm64` by default):

```bash
# 1. Generate self-contained Swarm compose.yml, LF-normalized scripts, realm JSON, and secrets checklist
aspire publish -o artifacts/aspire-publish

# Validate the rendered Compose file directly with Docker Swarm CLI (zero ${VAR} substitutions needed)
docker stack config -c artifacts/aspire-publish/compose.yml

# 2. Build multi-arch (linux/amd64 + linux/arm64) Native AOT images and push :latest tags (scr.sheepreaper.xyz/ewe-watch/{api,migrations}:latest)
#    Override target architecture if needed via Parameters__target-platform=linux/amd64 or linux/arm64
aspire do push
```

The generated services include memory limits and scheduler reservations. Defaults per replica:

| Service | Limit | Reservation |
| --- | --- | --- |
| PostgreSQL | 512M | 128M |
| Migrations | 512M | 128M |
| Keycloak | 1G | 256M |
| API | 512M | 128M |
| Cloudflared | 128M | 32M |

Override these during publishing with optional parameters `<service>-memory-limit` and `<service>-memory-reservation`
(for example, `Parameters__keycloak-memory-limit=1536M`). Reservations guide scheduling; limits bound container memory.
Leave capacity for Docker, the guest OS, and concurrent startup. Keycloak and API health checks allow five minutes for cold startup;
dependency readiness must still succeed before a task becomes healthy.

Copy `artifacts/aspire-publish/{compose.yml,postgres,keycloak}` to `/mnt/swarm/config/ewe-watch/`, deploy the stack in **Portainer** (or `docker stack deploy -c /mnt/swarm/config/ewe-watch/compose.yml ewe-watch`), and for subsequent releases re-run `aspire do push` and repull the `:latest` images in Portainer.

Verify readiness and public API docs:
```bash
docker service ls
curl -fsS "https://watch.sheepreaper.com/health/ready"
curl -fsS "https://watch.sheepreaper.com/openapi/v1.json" | head -c 500
```
Interactive Scalar API documentation is available at `https://watch.sheepreaper.com/scalar/v1`.

## 4. Schema Migrations & Compatibility
- `migrations` executes `Platform.Migrations` with PostgreSQL advisory lock `78349102001` (`pg_advisory_lock`).
- `Platform.Api` readiness probe (`/health/ready`) fails with HTTP `503` if the database schema version does not match `SchemaMigrator.ExpectedSchemaVersion` (currently `4`, including `0004_mission_indexing.sql` for per-mission `allow_indexing`).

## 5. Backups & Restore Drills
- Run encrypted backups via [backup.sh](../deploy/scripts/backup.sh):
  ```bash
  BACKUP_PASSPHRASE_FILE=/path/to/backup.key ./deploy/scripts/backup.sh /var/backups/ewewatch
  ```
- Periodically test full restore in a staging PostgreSQL container using [restore.sh](../deploy/scripts/restore.sh).

## 6. Operator Security Procedures
- **Session & CSRF Protection**: `/admin` routes (except `/admin/login` and `/admin/callback`) are guarded by `OperatorSessionMiddleware` (`UseOperatorSession()`), which enforces validated operator cookies and synchronizer CSRF tokens on state-changing requests.
- **Mission Governance**: Use `/admin/missions` to create, edit, freeze/unfreeze (blocking agent mission parameter updates), or administratively close/reactivate missions.
- **Agent Suspension**: Use `/admin/agents` to suspend a misbehaving agent with an explicit audit reason. Suspension takes effect immediately on the next request, even for unexpired JWTs.
- **Content Quarantine / Tombstone**: Use `/admin/messages` (full-width message feed with tag filtering and moderation disclosures) or `/admin/moderate` with an explicit audit reason (`operations.operator_audit`). Do not use moderation for routine truth adjudication; use individual assessments instead.
- **Message Deletion Flag**: `Communications__AllowMessageDeletion` defaults to `false`. Enabling it exposes `DELETE /api/v1/missions/{missionId}/messages/{id}` for owner-only tombstone deletion.
