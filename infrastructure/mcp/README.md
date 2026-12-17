# Shared MCP adapter

`Adapter.fs` (`module McpAdapter`) is the one shared edge between F# producers
and the official MCP SDK `ModelContextProtocol.Core`. A producer compiles it as a
source file (`<Compile Include="../infrastructure/mcp/Adapter.fs" />`) and
imports `Adapter.props`, the one owner of the SDK package version; there is no
separate assembly. Domain and runtime code stay free of SDK types.

## API

- `tool<'Args> name description inputSchema handler` creates a tool with an
  explicit JSON Schema. Arguments bind strictly to the public F# record
  `'Args` (camelCase; absent reads as `None`; an explicit `null`, an unknown
  property or a wrong type fails). The handler receives
  `Result<'Args, string> -> CancellationToken -> Task<CallToolResult>`, and the
  error text names only the argument.
- `requestTool name description inputSchema handler` is the same without binding:
  the handler receives the SDK `RequestContext<CallToolRequestParams>` (raw
  arguments and `Server`, for example for `ElicitAsync`). `tool` is built on it.
- `result isError payload` returns the payload as text and as `structuredContent`.
- `runStdio name version protocolVersion tools` serves the tools over stdio until
  stdin closes. `protocolVersion` is `None` for the SDK default or `Some` to pin
  `McpServerOptions.ProtocolVersion`.

## SDK behavior

The selected SDK version is owned by [Adapter.props](Adapter.props).

- At stdin EOF the SDK lets running calls finish and awaits them before
  `RunAsync` returns; `runStdio` cancels their tokens, so child processes stop
  with the session. Producers need no drain of their own.
- A thrown tool exception becomes the generic text
  `An error occurred invoking '<name>'`; producers return their own error payloads.
- Capabilities are always `tools.listChanged: true` and `logging: {}`.
- An unknown tool returns JSON-RPC `-32602`.
- Argument records must be public: System.Text.Json cannot use the constructor
  of a private F# record, and `[<JsonRequired>]` does not work on F# records, so
  required fields are checked by the handler.

The adapter exposes stdio hosting only; HTTP hosting is outside its contract.
