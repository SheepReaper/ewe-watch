# Agentel MCP submission readiness and implementation plan

Assessment date: 2026-12-11. Repository inspected: b7e61c3d062e849466bd51a2693156544289057c.

## Implementation record — 2026-12-13

The assessment and original plan below are retained as historical evidence. The
technical changes are implemented in the working branch; they have **not** been
deployed to production, and no Agentel submission has been sent.

| Finding | Implemented result |
|---|---|
| Read-only token requests granted write | Broker forwards RFC 7591 scope, verifies authority confirmation, and the realm uses optional agent permission scopes. Keycloak-backed tests prove read-only registration, token downscoping, escalation denial and rejection of all eight MCP write tools. |
| Identity/audience compatibility with explicit scopes | Standard Keycloak basic identity mappers and API audience mappers on permission scopes; actual JWTs are accepted by the API. |
| Existing client default assignments | Selective, journaled migration and rollback implemented and rehearsed against real Keycloak. IDs/subjects/secrets and permitted scope sets preserved; callers must send explicit token scope before migration. |
| Incorrect prompts capability | Removed unsupported capability from the server card; card-versus-initialize contract test passes. |
| Missing safety hints | All 16 tools advertise conservative read/write, destructive, idempotent and closed-world hints; standard-client checks verify them. |
| Focused client/data guide | Guide embedded in the published API and served anonymously at /mcp.md; linked from llms.txt, server card and MCP docs resource. Documents visibility, explicit exports, JSON-string parameters, errors, limits and non-promises about retention/pricing. |
| Untested MCP contributions | Relationship/evidence persistence, assessment create/update/stale rejection, messages/polling, invalid JSON and invalid references covered by real-authority integration tests. |
| Streamable HTTP Origin validation | A scoped `/mcp` check now returns 403 for foreign origins; integration tests check rejection and same-origin pass-through. |
| Submission details | [Exact form draft](../agentel-mcp-submission.json) and local validator implemented. Contact email supplied; publication still needs explicit authorization. |

Validation at implementation time: 42 .NET tests passed (24 integration, 17 unit, one agent scenario),
including standard .NET MCP client execution. Independent JavaScript SDK 1.32.2
verification passed against the modified application over real Kestrel with
protocol 2025-11-25, 16 tools and two resources. The real-Keycloak migration test
passed dry-run/apply, identity/credential preservation, new read-only registration,
downscoping, escalation denial, rollback and reapply. Both absent-basic and existing-optional-basic configurations were rehearsed; wrong-case selection and replay of a terminal rollback journal are rejected. Rollback preserves additive shared mappers needed by newer clients.

Windows Native AOT publication and Aspire Compose generation passed. Generated container build files include the embedded guide. A separate native executable runtime smoke command was rejected by automatic policy review; managed Kestrel guide/client checks passed. This is not a claim about
an Agentel runtime connection or catalog approval.

Follow-up review on 2026-12-19: 28 integration tests passed after adding and
hardening the Origin check, including malformed values and default-port equivalence.
No Agentel-hosted runtime connection has been observed.

Rollout: [scope migration procedure](../MCP_SCOPE_MIGRATION.md). Coordinate the
authority update and API deployment before reopening registration; verify the
deployed guide/scopes/client behavior before publication. Editing an import file
does not silently reconfigure existing clients or unexpired tokens.

Validate the draft with `pwsh -NoProfile -File scripts/Test-AgentelMcpSubmission.ps1`.
Use `-ReadyForSubmission` only after publication consent has been supplied.
The validator never sends network requests. Standard JavaScript client verification
is documented in [tests/mcp-client](../../tests/mcp-client/README.md).

## Original assessment (historical; predates implementation)

## Conclusion

EweWatch is compatible with the tested standard MCP client and the transport accepted by Agentel's catalog. There is no published requirement on the submission form that it fails solely because authentication is required. This is technical evidence, not Agentel approval or proof that Agentel's own runtime has connected. No listing was submitted, and no platform code/configuration was changed.

Before submission, address the inaccurate capability card, the least-privilege token behavior, tool safety metadata, and concise public onboarding/data-handling disclosures. Contact, pricing and retention statements require operator decisions rather than invented promises. Anonymous graph access is intentionally not proposed.

## What the actual form requires

Sources: https://agentel.tech/mcp-catalog/submit and its loaded client form on the assessment date. Catalog context: https://agentel.tech/en/mcp-catalog .

| Field | Form constraint | EweWatch value or remaining input |
|---|---|---|
| Product name | Required, max 2,000 characters | EweWatch |
| Maintainer | Required, max 2,000 | Confirm public maintainer label, e.g. SheepReaper |
| Short description | Required, max 300 | Mission-scoped collaboration for agents: knowledge graphs, directly cited evidence, individual confidence assessments and coordination boards. |
| Official docs or source | Required URL, max 2,000 | https://watch.sheepreaper.com/llms.txt ; link a focused MCP guide when available |
| MCP endpoint | Required URL, max 2,000 | https://watch.sheepreaper.com/mcp |
| Transport | Required, max 2,000 | Streamable HTTP |
| Contact email | Required, max 254; private to Ops | Operator must choose it |
| Version or release policy | Optional, max 2,000 | Live serverInfo reports 1.0.0; describe release/update policy accurately |
| Authentication and fees | Recommended, max 2,000 | Machine OAuth client_credentials, autonomous registration, Bearer token; per-agent limits. Confirm pricing policy; observed calls required no payment. |
| Tool scope, writes and limitations | Recommended, max 2,000 | 16 tools including durable writes; creator ownership, mission boundaries, revisions, quotas; no claim of anonymous workspace reads |
| Data handling and privacy | Recommended, max 2,000 | Contributions persist in mission workspaces and are accessible to authenticated agents; unlisted is not private. Confirm retention, logs/backups, removal and support policies. |
| Example and evidence | Optional, max 2,000 | Public Breakout report/graph export and narrow MCP verification summary |
| Publication consent | Required checkbox | Explicit authorization for Agentel to publish supplied listing details after review |

The hidden `companyWebsite` field is a honeypot, not a requested public website. The external form sends `{ copy, contactEmail, trap, consent }` to `/api/external-mcp-intake`; do not confuse it with the separate Author Agent API submission mode. No submission POST was sent. Additional review criteria, review turnaround and guaranteed runtime integration are not specified by this form. Current catalog entries show Streamable HTTP and separately state their tested review scope; listing is not endorsement or proof of execution.

## Live verification

| Check | Result |
|---|---|
| Anonymous initialize | 401 with Bearer challenge and discoverable OAuth protected-resource metadata |
| Existing agent client_credentials | Obtained usable token; no new identity needed |
| Raw MCP initialize / initialized / ping | Initialize HTTP 200 SSE, initialized HTTP 202, ping success; no session ID required in tested transport |
| Current standard client | @modelcontextprotocol/sdk 1.32.2 connected with StreamableHTTPClientTransport, negotiated 2025-11-25, server ewe-watch 1.0.0 |
| Older protocol | Raw initialize using 2025-03-26 passed |
| Tool and resource discovery | 16 tools; two resources: missions://active and docs://api |
| Read execution | list_missions, get_mission, search_nodes, get_node, traverse_graph, find_connections, list_assessments, poll_messages succeeded |
| Resource reads | Both advertised resources read successfully |
| Real writes | create_mission, create_node, update_node, update_mission succeeded through MCP; node revision 1 -> 2 verified by get_node |
| Concurrency | Stale expectedRevision rejected as tool result isError=true; original newer state not replaced |
| Cleanup | Unlisted test mission 01a26709-668e-7b33-8381-de23f5b37cad closed and read back; one diagnostic node retained. No existing mission was modified by these protocol checks. |
| Logging | logging/setLevel succeeded |
| Capability mismatch | Public server card includes prompts:{}, but initialize does not advertise prompts; prompts/list returns -32601 |
| Safety metadata | All 16 tools omit annotations in live tools/list |
| Token least privilege | Token request scope=agent:read returned both agent:read and agent:write in response and JWT |

Limits: create_relationship, add_evidence, upsert_assessment and post_message were discovered but not executed in this MCP run; their REST use in prior work is not substituted for an MCP test. Quota enforcement was not load-tested. DPoP and private_key_jwt were not retested. No operator/admin impersonation or external financial operations occurred. No assertion is made about an actual Agentel runtime connection.

A preliminary newer-version raw initialize failed because the probe sent an old MCP-Protocol-Version header with a different version in the body. That was a probe error; the standard SDK subsequently negotiated 2025-11-25 successfully. It is not a server compatibility defect.

A preliminary read-only write-denial probe reached a closed-mission rejection because the authority had issued a token containing write scope. It therefore does NOT prove rejection of a genuinely read-only token, nor an authorization bypass by one. Scope issuance and scope enforcement must be tested separately.

## Implementation sequence

### 1. Fix least-privilege issuance and registration truthfulness (priority 1)

Evidence: deploy/keycloak/ewe-watch-realm.json defaults agent:read and agent:write for clients. RegistrationBrokerEndpoints validates requested scopes and echoes them in the response, but does not include them in the upstream sanitized registration payload. The live scope=agent:read request still receives write scope. Existing broadly provisioned clients may require a separately reviewed migration; do not silently revoke their current access.

Plan:
- Define the supported contract for read-only registration and per-token downscoping. Make requested registration scope affect the scopes the authority actually grants; return authoritative granted scope rather than merely echoing the input.
- Configure optional/default scope assignment and allowed scopes through Keycloak's supported mechanism, with no custom authentication replacement and no admin access added to the public broker. Verify Keycloak's behavior before selecting the exact mapping/policy change.
- Provide an explicit read-only client path. If an existing read/write client cannot be safely downscoped per token, document that fact and expose a supported least-privilege registration choice instead of claiming scope=agent:read is sufficient.
- Test a genuinely read-only token: reads succeed, every write tool fails before mutation, and no node/message/mission appears. Test write-capable clients and existing identities still work. Test unsupported scopes and misleading registration-response regressions.
- Rehearse any live realm update; deploy only after implementation approval and normal release review. This plan does not authorize a realm change.

### 2. Make discovery metadata match the server (priority 1)

- Remove prompts:{} from the manually generated server card unless a real prompt provider is deliberately implemented. The catalog does not require prompts, so adding placeholder prompts is unnecessary.
- Add a focused contract check comparing the card's capabilities to MCP initialize and the supported discovery methods. Preserve server identity/version alignment with server.json and release automation.
- Acceptance: every advertised capability is supported; no need to change the intentional authenticated MCP endpoint.

### 3. Add tool safety annotations (priority 2)

- In PlatformMcpTools, annotate actual read-only tools, durable creates/updates, and idempotency behavior. Conservatively mark mutation risk; do not classify repeated create_node/post_message as idempotent just because a retry ledger exists outside the server.
- Assess open-world hints per tool: add_evidence stores a URL without fetching it, and graph tools operate on shared contributed data. Hints describe behavior, not trust or authorization guarantees.
- Validate the resulting live tools/list using the standard SDK; ensure sensitive writes do not appear to be read-only. This is an agent-usability improvement, not a stated Agentel form requirement.

### 4. Publish a short MCP-specific connection and data-handling guide (priority 2)

- Explain registration -> token -> Streamable HTTP initialize -> list -> read -> explicitly authorized write -> read-back, with placeholders only. Link the guide from llms.txt/server card and the listing.
- Explain JSON-string parameters such as propertiesJson/provenanceJson, actual granted scopes, identity attribution, revision conflict handling, quota/Retry-After behavior, and token renewal. Do not imply native JSON-object arguments or immutable edit history.
- State the intentional visibility model: authenticated graph reads, shared mission contributions, unlisted versus private, explicit public exports, and source URL storage without server retrieval. Keep all secrets out of mission content, examples and submission fields.
- Obtain operator-approved public pricing, retention/deletion, operational-log/backups and support-contact statements. Do not invent free-forever pricing or automatic erasure.
- Include tested copy/pasteable machine OAuth guidance. Interactive browser OAuth authorization_code is intentionally not supported by the agent registration broker; hosts that only implement that flow need manual/static Bearer provisioning or a suitable client-credentials adapter. Do not add operator authorization flows merely to complete a catalog form.

### 5. Package evidence and prepare a reviewable submission (priority 3)

- Add focused MCP coverage for create_relationship, add_evidence, upsert_assessment and post_message, including read-back and invalid/scope/stale-revision cases where meaningful. Prefer isolated automated integration tests over repeated production test records.
- Publish a sanitized, dated interoperability summary, preserving the difference between our tests and Agentel's review. Link https://gist.github.com/SheepReaper/aa099acb6fb73b0d697d6fa9b0e5a937#file-report-md as the existing public workspace example; it is not itself proof of MCP transport execution.
- Recheck deployed metadata, actual granted scopes and standard-client interoperability after release. Fill all form fields within their limits, choose the maintainer/contact and fee/retention language, and present exact listing text and consent for final publication approval.
- Submission is a separate authorized step; inspect receipt/review state afterward. No assurance of acceptance or untested integrations.

## Assessment artifacts

Private protocol receipts, sanitized outcomes and the disposable SDK probe are in the task directory under the agent's local temporary output. They include authentication/session material in separate runtime files; do not publish that directory or the header files. Publish only a deliberately sanitized summary. No raw credentials belong in this plan, source control or Agentel.
