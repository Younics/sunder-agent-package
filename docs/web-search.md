# Agent web search

Web Tools exposes `web_search` and `web_fetch`. Search uses the provider selected
in Web Tools settings. Fetch contacts the requested URL directly; a missing page
returns **Page not found (HTTP 404)**.

## Settings

| Setting | Default | Behavior |
| --- | --- | --- |
| `search.provider` | `auto` | `auto`, `exa`, `parallel`, `tavily`, `firecrawl`, or `tinyfish` |
| `search.maxResults.default` | `5` | Maximum returned sources, clamped to 1–10 |
| `search.exa.apiKey` | None | Optional secret for Exa searches |
| `search.parallel.apiKey` | None | Optional secret sent as a Bearer token to Parallel |
| `search.tavily.apiKey` | None | Optional secret for the Tavily Search API |
| `search.firecrawl.apiKey` | None | Optional secret for Firecrawl's hosted MCP search |
| `search.tinyfish.apiKey` | None | Optional secret for TinyFish's hosted MCP session |

**Auto** may send a query to any of these five providers. New chats prefer a
configured Exa key, then other configured keys, then keyless search. Chats are
distributed among equally preferred services. A chat keeps its successful
provider, including a replacement, while that choice is available in the worker.
Select a named provider to send searches only to that service.

On a confirmed rate or plan limit, Auto tries eligible providers in order, at
most once each, within one 30-second deadline. The transcript shows one result,
with the provider that answered. Authentication failures, unrecognized provider
errors, malformed responses, and cancellation stop the search.

Cooldowns are shared across chats in the same worker, separately for each
provider and credential. Web Tools honors `Retry-After` in seconds or as an HTTP
date. Without a supplied reset, it waits 60 seconds for a rate limit or 15
minutes for exhausted credits. When all candidates are cooling down, the tool
returns the earliest next attempt without contacting a provider.

The worker reuses negotiated MCP state and validated tool discovery within a
chat. A credential change or expired session requires fresh negotiation. Parallel
receives the same conversation `session_id` throughout. Tavily uses one HTTP
search request and needs no MCP setup.

Failures name the provider and operation. For example, Parallel's free-tier
JSON-RPC diagnostic produces **Parallel free-tier search limit reached**.
An unrelated `-32000` does not imply a quota. Expanded details keep diagnostic
codes without copying upstream error text or credentials.

Provider references:

- [Exa MCP](https://github.com/exa-labs/exa-mcp-server)
- [Parallel Search MCP](https://docs.parallel.ai/integrations/mcp/search-mcp)
- [Tavily keyless Search](https://docs.tavily.com/documentation/keyless)
- [Firecrawl hosted MCP](https://docs.firecrawl.dev/mcp-server)
- [TinyFish MCP transport](https://github.com/tinyfish-io/tinyfish-mcp-server)
