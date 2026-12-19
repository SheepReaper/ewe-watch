# JavaScript MCP interoperability check

Uses the official JavaScript SDK independently of the .NET implementation. It
negotiates the protocol, validates discovery/safety hints, and executes reads.
It does not create test identities, mutate missions, or submit catalog listings.

Install pinned dependencies with `npm --prefix tests/mcp-client ci`. Provision
`EWEWATCH_ACCESS_TOKEN` securely from an existing client with `agent:read`; do not
pass a token as a command argument. Optional `EWEWATCH_MCP_URL` selects a different
HTTPS endpoint or an isolated loopback HTTP test server. Then run:

```powershell
node tests/mcp-client/verify.mjs
```

The command exits nonzero on failure and emits a sanitized result on success.
Its assertions target the readiness implementation: an older deployment without
safety hints or the guide link is expected to fail. A passing result verifies the
tested SDK/server combination, not Agentel's runtime or all OAuth host adapters.
