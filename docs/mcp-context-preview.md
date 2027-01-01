# MCP resources and prompts (operator preview)

From the NexaCoder CLI interactive chat or Desktop chat, use:

- `/mcp resources <server>` — list the server's advertised resource catalog.
- `/mcp resource <server> <absolute-uri>` — preview the exact selected resource.
- `/mcp prompts <server>` — list the server's prompts and argument names.
- `/mcp prompt <server> <name> {"topic":"PLC"}` — preview a prompt with literal, operator-provided string arguments. Never enter passwords, tokens, or other secrets.

The server must already be connected and declare the relevant capability. The commands request fresh authorization through the existing MCP permission engine; deny rules for server startup and the selected MCP method prevail. For example, `mcp` resource pattern `myserver/resources/read` can deny resource previews independently. The preview does not automatically restart a server or follow any URI.

All returned content is displayed as untrusted JSON data; server message roles are labels only. It is not a model prompt, a new tool, an action request, or an executable command. Binary content is not rendered. The operator may deliberately review and use appropriate content in a separate request.

Pagination is bounded to 10 pages, 100 entries, a single total request budget and 16,384 rendered characters. Invalid structures, repeated cursors, mismatched resource URIs and oversized previews fail without a partial result. These are post-JSON-decoding display/application bounds; the existing transport frame buffering limits remain unchanged. Resource templates, subscriptions, automatic inclusion and prompt completions are not implemented.

Elicitation is intentionally disabled and not advertised. All unsolicited elicitation requests receive a fixed JSON-RPC method-not-found response, with no response data, URL visit or forwarding, including interactive clients. Future support needs a safe typed form and per-response explicit operator review/consent; noninteractive clients remain fail closed.

Protocol references: [Resources](https://modelcontextprotocol.io/specification/2025-06-18/server/resources), [Prompts](https://modelcontextprotocol.io/specification/2025-06-18/server/prompts), [Elicitation](https://modelcontextprotocol.io/specification/2025-06-18/client/elicitation).
