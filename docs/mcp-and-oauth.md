# MCP And OAuth

`younics.ai.agent.mcp` turns configured Model Context Protocol servers into dynamic Agent tool groups. Most users add an MCP server as configuration, not as a new compiled Agent extension. Build a separate package only when additional policy, presentation, or non-MCP capability is required.

## Runtime Composition

The first-party MCP package registers:

- `IAgentNativeToolSource` through `ToolSources`.
- `IAgentProfileSelectableCapabilityProvider` for one selectable tool group per server.
- `IAgentSessionDataCleaner` for session-scoped connections.
- Package-specific owner unary/stream RPC and an App settings client.
- A host callback handler for OAuth.

An MCP server is advertised only when it is enabled, selected on the active profile, discoverable, and used from an active session. Connections are scoped to session/workspace where appropriate and cleaned when the session is deleted.

## Server Configuration

In **MCP servers**, choose **Add server**, enter a name and paste one server object (without an outer `mcp` or `$schema` wrapper). **Save** stores the configuration. **Connect** starts the server or contacts its URL and lists its tools. A connected server with available tools is ready to select on an agent profile. A successful connection with zero tools is reported separately.

Each row shows the current connection: green **Connected**, yellow **Processing**, red **Failed**, or gray **Disconnected**. Gray **Unavailable** means the Runtime cannot currently report status. Select a connected server to see the expanded **Tools (N)** list. **Diagnostics** contains launch and discovery errors. **Import servers** is below the list and accepts OpenCode V2 `mcp.servers` as well as legacy `mcp`, `mcpServers`, and `servers` maps. Entries with unresolved credential references are skipped and reported.

Choose **From file…** or **From other apps** to review the servers Sunder found. All entries start checked. Use **Unselect all** to start with an empty selection, or **Select all** to restore it. Check the source and any replacement labels before choosing **Import selected**. When two sources offer the same server, choose one. Unchecked servers and their saved credentials stay unchanged. Closing the review discards the selection, and a review expires after 15 minutes. Sunder-managed configuration files keep syncing automatically.

Connection, sign-in, save, delete, and import jobs appear in the Settings background queue. You can switch servers or close Settings while a job runs. To stop a connection, use **Cancel** on the server or cancel the same job in the queue.

### Local Stdio

```json
{
  "type": "local",
  "command": ["npx", "-y", "@modelcontextprotocol/server-everything"]
}
```

`command` must be a non-empty array of argument segments. The first segment is resolved as an executable; later segments remain separate arguments. Environment values are moved to package secret storage. A local server process runs with the Runtime host user's authority and is not sandboxed by MCP.

An explicit executable runs as configured. For a bare command such as `node`, `npm`, or `npx`, MCP searches the server’s `env.PATH` if set, otherwise the Worker’s `PATH`. When the Worker has no `PATH`, MCP uses the Windows machine and user paths or the exported `PATH` from the host user’s interactive login shell. Install the commands you need for that user; a Node version manager works when its selected executable is on that path. Shell startup counts toward the server’s discovery timeout.

### Remote HTTP

```json
{
  "type": "remote",
  "url": "https://mcp.example.com"
}
```

Remote transport uses SDK auto-detection for supported HTTP modes, including streamable HTTP/SSE behavior. If the server requires an API key, add the `headers` entry its provider specifies. Header values are stored as package secrets; only their names remain in normal package state. For browser sign-in, see [OAuth configuration](#oauth-configuration).

The editor shows `"***"` for each header or environment variable whose value is saved. Leave it alone to keep it, type a replacement (including a literal `***`), or use `null` or remove the entry to delete it. Copying the masked JSON gives `""`; the App never receives the saved value. An empty entry without a stored value must be filled or removed before saving an enabled server. A mask confirms storage; **Connected** confirms that the peer answered.

`timeout` is accepted as a legacy fallback for both phases. Timeout values must be non-negative integers. Discovery defaults to 15 seconds and is capped at 120 seconds; zero `discoveryTimeout` (or legacy `timeout`) uses that discovery default. `toolTimeout` is optional milliseconds and is capped at 30 minutes. Zero `toolTimeout` explicitly disables the local tool timer even when legacy `timeout` is positive; zero legacy `timeout` disables the tool timer when `toolTimeout` is absent. Tool execution has no MCP-specific local timer when neither the server configuration nor the agent request supplies a limit. Stop and caller/RPC cancellation still apply; the default behavior loop has no cumulative run-time cutoff.

For stdio, command lookup, process startup, the MCP handshake, and tool listing share the discovery deadline. Sunder reserves time for classic `initialize` if a server ignores `server/discover`. If **Diagnostics** shows that a short explicit `discoveryTimeout` expired, increase it or remove it to use the default.

## Transport Security

- Remote endpoints must be absolute HTTP or HTTPS URLs.
- Endpoint user-info credentials are rejected. Use secret-backed headers or OAuth.
- A non-loopback endpoint carrying OAuth, headers, or query credentials must use HTTPS.
- Plain HTTP without credentials is still unauthenticated/integrity-unsafe and should be limited to deliberate development scenarios.
- Redirect, DNS, proxy, and server trust remain security-sensitive. Do not put credentials in logs or tool results.
- Local commands and imported configurations are trusted executable configuration. Review before enabling.

## Tool Discovery And Identity

Each configured server becomes a profile-selectable `tool-group`. Discovered tools receive a stable encoded id containing immutable server id plus MCP tool name. Legacy `<server-name>_<tool-name>` aliases are accepted only when they resolve unambiguously.

Discovery rejects:

- More than 256 tools from one server.
- Empty, duplicate, or case-colliding tool names.
- More than 1 MiB of aggregate name/title/description/schema metadata.

MCP tool result JSON is bounded to 4 MiB and at most 1,024 content items. Oversized data is omitted/truncated and marked. Tool arguments pass the shared Agent JSON byte/depth/property/case-collision validation. For a direct object schema that is closed with `additionalProperties: false`, contains no schema resources/refs/advanced constraints at any depth, and does not declare any reserved Sunder name, Sunder preserves the flat MCP argument shape and adds a required metadata-version marker plus an optional nullable expected-timeout field in whole seconds (1-1800). All other schemas use a versioned Sunder call envelope containing the complete original MCP argument object. Extraction and history presentation recognize an envelope only when its marker exactly equals the current `sunder.mcp.call/1` version; an absent or different nested marker is treated as an ordinary server argument. Current schemas that declare or accept `__sunder_mcp_call` are themselves enveloped, so the exact marker is the compatibility boundary between Sunder-owned calls and historical/raw arguments. The agent should choose a realistic expected limit for long-running operations when useful. Sunder validates and removes the marker/timeout or unwraps the envelope before any MCP connection or dispatch; null is treated as omitted. When both agent and server limits exist, the shorter limit wins.

The MCP protocol's tool metadata is not treated as sufficient local mutation authority. Discovered MCP descriptors are conservatively marked `IsReadOnly = false`, so the generic Agent mutation permission defaults to `Ask`. A remote server cannot self-declare its way around local Agent approval.

## OAuth Configuration

OAuth is available only for remote servers. Enable it with a boolean:

```json
{
  "type": "remote",
  "url": "https://mcp.example.com",
  "oauth": true
}
```

Or provide scopes and an existing public client id:

```json
{
  "type": "remote",
  "url": "https://mcp.example.com",
  "oauth": {
    "enabled": true,
    "scopes": ["tools.read", "tools.execute"],
    "clientId": "sunder-client"
  }
}
```

When no client id is configured, the MCP SDK may use dynamic client registration. Token caches, dynamic registration responses, and any explicit client secret are stored under server-scoped package secret keys. Clearing authorization deletes all three.

Save the OAuth configuration and select **Auth**. Sign in in the browser; settings then reconnects and shows the tool count or connection error. If an existing authorization has expired, use **Manage server → Sign in again**. No terminal command is involved.

## Host-Owned Callback Flow

Interactive OAuth uses the registered callback handler id `mcp.oauth.v1`:

1. The App asks the host to start a callback session for a server id.
2. The host supplies the callback session id and exact redirect URI.
3. Runtime starts one server-scoped OAuth flow and returns the authorization URI.
4. App opens that URI through the host and polls the generic callback session.
5. The host receives the browser callback and routes query values to Runtime.
6. Runtime validates the active session, completes token exchange, and persists secrets.

Packages never bind callback ports. The OAuth service rejects an SDK-provided redirect URI that differs from the host-owned URI, rejects multiple redirects for one flow, and allows only one in-progress flow per server. Normal MCP connections are non-interactive; if cached authorization is absent/expired, the user must start authorization from settings instead of a background tool call opening a browser.

Do not put OAuth state, authorization codes, tokens, client secrets, or complete callback URLs in diagnostics.

### Proposed: Auth from a remote URL

[OpenCode V2](https://opencode.ai/docs/mcp-servers#oauth) lets a user add a URL, see that sign-in is needed, and open the browser from the [MCP dialog](https://github.com/anomalyco/opencode/blob/5b2875caf8c39163786e06fdcbad434b052fed55/packages/app/src/providers/connect/mcp-dialog.tsx). Its [OAuth implementation](https://github.com/anomalyco/opencode/blob/5b2875caf8c39163786e06fdcbad434b052fed55/packages/core/src/mcp/oauth.ts) uses the server's challenge to discover the issuer and scopes, signs in with PKCE, and checks the issuer before refreshing a credential.

The remaining proposal is to detect OAuth on URL-only configurations: **Save URL → Needs sign-in → Auth → browser → Connected (tool count)**. Today the server must declare `"oauth": true` for **Auth** to appear.

1. Default new URL-only remote servers to automatic detection. During connection, use an OAuth Bearer challenge and protected-resource metadata to distinguish sign-in from an invalid API key or a network error. Keep explicit `oauth: false` and header-based configurations working. Older records only store an on/off flag: offer **Use browser sign-in** in settings rather than silently changing their authentication mode.
2. Expose **Auth** on the challenged server. Only a user click starts the existing `mcp.oauth.v1` host callback. After the SDK validates the returned state and issuer and exchanges the code, reconnect the managed connection and list tools. Report a reconnect error separately from a successful sign-in. Cancel, denial and expiry should allow retry without displacing a working credential.
3. Bind tokens and client registrations to the server ID, resource URL, issuer and client, and refresh in the Worker. Keep the configured-client and dynamic-registration paths. To also support public Client ID Metadata Documents, publish Sunder's own HTTPS client document and first provide a stable, host-owned loopback callback path that routes by validated state. The current generic `/callbacks/{sessionId}` path changes each attempt. If registration is unavailable, explain how to supply a provider-issued client ID in settings.

Qualify this with a test server: complete browser sign-in and discover a tool, refresh after restart without opening a browser, cancel and retry, and change the endpoint without sending it an old credential. Include a header-only server and verify that neither background discovery nor a tool call opens a browser.

## Failure And Recovery

| Symptom | Behavior/remediation |
| --- | --- |
| Server disabled or not profile-selected | No tools are advertised. Enable and select the server. |
| Discovery timeout/failure | Cached tools may be used; a bounded background refresh is queued. Status explains the unavailable server. |
| Tool timeout/server error | Tool returns a stable MCP error result; caller cancellation still propagates. |
| OAuth required with no cache | Authorize from MCP settings; tool discovery cannot start interactive auth. |
| Configuration secret missing | Enabled server save/readiness fails rather than launching with a blank credential. |
| Server deleted or OAuth disabled | Connections close and superseded header/environment/OAuth secrets are cleaned. |
| Session deleted | Session-scoped MCP connections are removed through `SessionDataCleaners`. |

## Extension Guidance

- Do not reference internal `ConfiguredMcpServerRecord`, connection manager, or OAuth service from another package.
- To expose an ordinary external API, prefer a purpose-built `IAgentTool`/`IAgentToolSource` with a specific permission surface.
- To support another protocol transport, propose a public contract change rather than registering a second MCP source with colliding identity.
- Reuse Sunder SDK callbacks for browser authorization; do not run a package-owned listener.
- Stack export must describe server transport/configuration separately from secret inputs. Never embed credentials in an exported stack.

First-party tests include `McpConfigurationDocumentTests`, `McpCallbackFlowTests`, `McpServerStackContributorTests`, `McpRefactorTests`, and `AgentRuntimeTransportLimitTests` under `tests/Sunder.Package.Agent.Tests`.
