# Shared MCP adapter

`Adapter.fs` (`module McpAdapter`) is the one shared edge between F# producers
and the official MCP SDK `ModelContextProtocol.Core`. A producer compiles it as a
source file (`<Compile Include="../infrastructure/mcp/Adapter.fs" />`) and adds
the package reference; there is no separate assembly. Domain and runtime code
stay free of SDK types.

## API

- `tool<'Args> name description inputSchema handler` creates a tool with an
  explicit JSON Schema. Arguments bind strictly to the public F# record
  `'Args` (camelCase; an unknown property or a wrong type fails; absent or
  `null` reads as `None`). The handler receives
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

## Later producers

- Workflow (#95): can reuse the adapter for its tools. The trusted host-only
  confirmation stays its own concern; SDK elicitation is not proven here.
- VM (#96): can reuse it if it is an F# stdio producer.
- Telegram (#97): Python, so it cannot use this module. Streamable HTTP is not
  part of this stdio adapter; in .NET it would need `ModelContextProtocol.AspNetCore`.
