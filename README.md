# MCP store

The repository owns these MCP producers:

| Producer | Source boundary | Release/runtime identity |
| --- | --- | --- |
| `Mcp.Dotnet` | `dotnet/` | `dotnet` distribution, `Mcp.Dotnet.dll` |
| `Mcp.Workflow` | `workflow/` | `workflow` distribution, `Mcp.Workflow.dll` |
| `Mcp.Vm` | `vm/` | `vm` distribution, `Mcp.Vm.dll` |
| `Telegram` | `telegram/` | `telegram-mcp` Python package, `telegram` MCP server |

Dotnet, Workflow and Vm publish deterministic framework-dependent distributions.
Telegram is the Python producer and is linted from its `telegram/` boundary with
`uv`. The repository carries no automated behavioral test suite; the producer package
gates, native builds and release guards remain, and an extracted MCP is smoke-checked
manually. Adding automated tests requires explicit, specific approval. Telegram-only changes do not run the .NET release or Unix qualification
workflows; that exclusion is not a Telegram CI.

The Resolver is a release participant but not an MCP producer: it is published
through the same release transaction as a CLI-only artifact with the `dotnet-cli`
launch kind, a closed kind in the manifest contract, which carries no format version. A consumer must verify its pin
and archive before first executing it, and the Resolver does not install itself.

## Installer and resolver

`infrastructure/resolver/` owns the single harness-independent install,
verification, and launch boundary for the owned distributions, and Dotnet and
Workflow both resolve through it. A consumer supplies a standalone pin with
`id`, `version`, and `digest` from verified release metadata. The local
`<producer>/dist/consumer-pins.json` is a build output, not a published identity.
The Resolver downloads, verifies, installs, and launches the MCP (supply every manifest-declared input):

```text
dotnet exec <absolute>/Resolver.dll resolve --pin <absolute pin file>
dotnet exec <absolute>/Resolver.dll run --pin <absolute pin file> --workspace <absolute directory> --host <absolute dotnet> --input <name>=<value>...
```

Installation goes to the canonical user-local root (`%LOCALAPPDATA%\mcp-store` on
Windows, `$XDG_DATA_HOME/mcp-store` or `~/.local/share/mcp-store` on Linux), never
to a repository, harness, or workspace directory.
`infrastructure/resolver/README.md` documents the CLI, the resolution snapshot
schema, retention and cleanup, and the current limitation list.

Manifest, pin, archive, and failure contracts are shared by the resolver and
release producer in `infrastructure/distribution/` and `infrastructure/Failure.fs`;
`infrastructure/release/` owns publishing only.
