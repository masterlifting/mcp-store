# Shared MCP adapter

`Adapter.fs` (`module McpAdapter`) is the one shared edge between F# producers
and the official MCP SDK `ModelContextProtocol.Core`. A producer compiles it as a
source file (`<Compile Include="../infrastructure/mcp/Adapter.fs" />`) and adds
the package reference; there is no separate assembly. Domain and runtime code
stay free of SDK types.

## API

- `tool<'Args> name description inputSchema handler` creates a tool with an
  explicit JSON Schema. Arguments bind strictly to the public F# record
  `'Args` (camelCase; absent reads as `None`; an explicit `null`, an unknown
  property or a wrong type fails). The handler receives
  `Result<'Args, string> -> CancellationToken -> Task<CallToolResult>`, and the
  error text names only the argument.
- `result isError payload` returns the payload as text and as `structuredContent`.
- `runStdio name version tools` serves the tools over stdio until stdin closes.

## Verified SDK behavior (2.4.1)

- At stdin EOF the SDK lets running calls finish; `runStdio` cancels them, so
  child processes stop with the session.
- A thrown tool exception becomes the generic text
  `An error occurred invoking '<name>'`; producers return their own error payloads.
- Capabilities are always `tools.listChanged: true` and `logging: {}`.
- An unknown tool returns JSON-RPC `-32602`.
- Argument records must be public: System.Text.Json cannot use the constructor
  of a private F# record, and `[<JsonRequired>]` does not work on F# records, so
  required fields are checked by the handler.

## Extension points (not implemented)

- Elicitation: Core provides `McpServer.ElicitAsync`, reached through the
  request's `RequestContext.Server`. Handlers do not receive the request
  context today; a consumer that needs elicitation passes it to its handler.
- Streamable HTTP: `tool` values are transport-independent; only `runStdio` is
  stdio. Core has `StreamableHttpServerTransport`, but HTTP hosting
  (`StreamableHttpHandler`, `WithHttpTransport`) is in
  `ModelContextProtocol.AspNetCore`, which a consumer adds with its own run
  function.

## Later producers

- Workflow (#95): reuses `tool`, `result` and `runStdio`. Its trusted host-only
  confirmation stays its own concern until SDK elicitation is proven for it.
- VM (#96): reuses the adapter as an F# stdio producer.
- Telegram (#97): the planned F#/.NET MTProto producer reuses the adapter over
  stdio. If its consumers need Streamable HTTP,
  it adds the AspNetCore run path above (localhost only); otherwise HTTP is
  deferred. The existing Python package under `telegram/` is separate and does
  not use this module.
