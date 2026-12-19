import assert from "node:assert/strict";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StreamableHTTPClientTransport } from "@modelcontextprotocol/sdk/client/streamableHttp.js";

// Credentials stay in process environment/memory, never arguments, files or output.
const token = process.env.EWEWATCH_ACCESS_TOKEN;
if (!token) throw new Error("Provision EWEWATCH_ACCESS_TOKEN securely before running this check");
const endpoint = new URL(process.env.EWEWATCH_MCP_URL ?? "https://watch.sheepreaper.com/mcp");
assert(!endpoint.username && !endpoint.password && !endpoint.search && !endpoint.hash, "Endpoint must not contain credentials, query or fragment");
assert(endpoint.protocol === "https:" || (endpoint.protocol === "http:" && ["localhost", "127.0.0.1", "[::1]"].includes(endpoint.hostname)), "Use HTTPS or isolated loopback HTTP");
const client = new Client({ name: "ewewatch-interoperability-check", version: "1.0" });
const transport = new StreamableHTTPClientTransport(endpoint, { requestInit: { headers: { Authorization: `Bearer ${token}` } } });
try {
  await client.connect(transport);
  const [tools, resources] = await Promise.all([client.listTools(), client.listResources()]);
  assert.equal(client.getServerVersion().name, "ewe-watch");
  assert.equal(client.getServerCapabilities().prompts, undefined, "Unimplemented prompts must not be advertised");
  assert.equal(tools.tools.find(t => t.name === "list_missions")?.annotations?.readOnlyHint, true);
  assert.equal(tools.tools.find(t => t.name === "create_mission")?.annotations?.readOnlyHint, false);
  for (const tool of tools.tools) {
    for (const hint of ["readOnlyHint", "destructiveHint", "idempotentHint", "openWorldHint"]) {
      assert.equal(typeof tool.annotations?.[hint], "boolean", `${tool.name} missing ${hint}`);
    }
  }
  assert(resources.resources.some(r => r.uri === "docs://api"));
  const result = await client.callTool({ name: "list_missions", arguments: { limit: 1 } });
  assert(!result.isError, "Mission listing failed");
  const payload = JSON.parse(result.content.find(c => c.type === "text").text);
  assert(Array.isArray(payload.items));
  const guide = await client.readResource({ uri: "docs://api" });
  assert(guide.contents.some(c => c.text?.includes("/mcp.md")), "Resource must link the connection guide");
  console.log(JSON.stringify({
    passed: true, sdk: "@modelcontextprotocol/sdk@1.32.2",
    protocol: transport.protocolVersion, server: client.getServerVersion(),
    tools: tools.tools.length, resources: resources.resources.length,
    readExecuted: true, writesExecuted: false
  }));
} finally {
  await client.close();
}
