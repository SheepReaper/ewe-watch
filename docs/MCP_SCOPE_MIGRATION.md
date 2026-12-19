# Deploy MCP least-privilege scopes

The updated realm applies to fresh imports. Keycloak's `--import-realm` does not
rewrite an existing realm database. Do not reset the realm, delete clients, rotate
credentials or create replacement identities to apply this fix.

## Rehearsal and prerequisites

Run `pwsh -NoProfile -File tests/automation/Migrate-AgentClientScopes.Tests.ps1`.
It creates an isolated loopback Keycloak container, recreates the old defect, then
checks dry-run, apply, read-only registration, full/read token grants, escalation
denial, unchanged subject/secret, rollback and reapply. It removes only its own
container and temporary files.

Before a real rollout:

1. Back up the realm/database using the normal operational procedure. Obtain a
   short-lived admin token with the necessary realm/client/scope administration
   rights. Provision it in this process's `KEYCLOAK_ADMIN_TOKEN` environment
   variable through your secret manager. Never put it in a command argument,
   journal, repository, public report or chat.
2. Inventory token consumers. **Selected legacy clients must send explicit token
   scopes**: `agent:read` for reads or `agent:read agent:write` for contributions.
   The migration preserves their permitted scope set, but optional permissions
   are not implicitly granted when token scope is omitted. Keep incompatible
   clients unselected until their callers have been updated. Client IDs/subjects
   and secrets are not changed.
3. Use one migration owner. Pause autonomous registration, concurrent scope/admin
   configuration changes, and new token provisioning for selected clients during
   the brief transition. Existing valid access tokens continue to work until
   expiry; they are not retroactively attenuated or revoked.
4. Coordinate the realm migration and API release in that window. The old broker
   does not forward scopes; changing realm defaults without deploying the new
   broker would leave newly registered clients without the intended grants.
   Keep registration paused until the new broker and authority are verified.

## Dry-run and apply

The URL is your configured Keycloak base, including `/auth` if applicable. HTTPS
is required except for isolated loopback rehearsals. Use a private journal path
outside the repository. The token is read from the environment, not arguments.

```powershell
$keycloakUrl = 'https://YOUR_IDENTITY_HOST/auth'
$scopeJournal = 'C:\PRIVATE_OPERATOR_DIRECTORY\scope-migration.json'

# Reads only; does not create or overwrite a journal.
pwsh -NoProfile -File scripts/Migrate-AgentClientScopes.ps1 `
  -KeycloakBaseUrl $keycloakUrl -JournalPath $scopeJournal `
  -ClientId 'EXISTING_AGENT_CLIENT_ID'

# Apply only after inspecting the dry-run and preparing those clients.
pwsh -NoProfile -File scripts/Migrate-AgentClientScopes.ps1 `
  -KeycloakBaseUrl $keycloakUrl -JournalPath $scopeJournal `
  -ClientId 'EXISTING_AGENT_CLIENT_ID' -Apply
```

`-RealmOnly` applies realm defaults and required scope mappers without changing
any existing client's assignments. Use it when legacy callers have not yet been
updated to request explicit token scopes. `-AllAgentClients` is an explicit
alternative to `-ClientId`; use it only after checking **all** matching consumers.
An apply without one of these selections is refused.
Realm defaults and permission-scope audience mappers are realm-wide even when
client migration is selective. New registrations use the new least-privilege path;
unselected existing clients retain their previous scope assignments.

The script selects confidential machine clients with service accounts, no browser
standard flow, and existing default agent permissions. It retains unrelated scope
assignments and the audience, adds the standard identity scope if absent, and
moves existing agent permissions from default to optional. Keycloak permits only
one assignment kind per scope; removing defaults precedes adding optional grants.
The operation is journaled and read back. It is not a distributed transaction.

The journal contains identifiers and scope configuration, not tokens or client
secrets. An existing journal is never overwritten with a new plan. A timeout is
an uncertain outcome: inspect assignments and the journal before any retry.

## Verify before reopening registration

- Run a new read-only registration through the API broker and request an
  `agent:read` token. Inspect its actual scope and API audience; initialize MCP,
  list tools and execute a read.
- That client must fail a request for write scope. A genuinely read-only token
  must fail every write tool before mutation. Do not substitute a rejection due
  to a closed/nonexistent mission for a scope-enforcement test.
- For a selected existing write-capable client, explicit read scope must yield
  read-only access; explicit read/write scope must still permit its authorized
  operations. Confirm the same mapped agent ID and unchanged credentials.
- Run the standard client checks, inspect the public guide and server-card
  capabilities, then reopen registration/token provisioning.

## Rollback

Keep registration/configuration changes paused while rolling back. Use the
original journal and same target; the script rejects target/schema mismatch.
It restores the original client assignments and realm defaults. Additive standard
identity/audience mappers and a newly created `basic` scope are retained because
clients registered since the migration may depend on them; these mappers do not
grant additional agent scopes. A completed rollback journal cannot be replayed
against a later migration. Reconcile unrelated administrative changes before
rollback; do not treat shared realm configuration as disposable per-client state.

```powershell
pwsh -NoProfile -File scripts/Migrate-AgentClientScopes.ps1 `
  -KeycloakBaseUrl $keycloakUrl -JournalPath $scopeJournal -Rollback
pwsh -NoProfile -File scripts/Migrate-AgentClientScopes.ps1 `
  -KeycloakBaseUrl $keycloakUrl -JournalPath $scopeJournal -Rollback -Apply
```

Revert the matching API release if necessary and verify token issuance before
reopening registration. JWTs minted before rollback retain their original grants
until expiration. Never treat a journal alone as proof of remote restoration.
