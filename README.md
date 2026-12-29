# MCP store

The repository owns these MCP producers:

| Producer | Source boundary | Release/runtime identity |
| --- | --- | --- |
| `Mcp.Dotnet` | `dotnet/` | `dotnet` distribution, `Mcp.Dotnet.dll` |
| `Mcp.Workflow` | `workflow/` | `workflow` distribution, `Mcp.Workflow.dll` |
| `Mcp.Vm` | `vm/` | `vm` distribution, `Mcp.Vm.dll` |
| `Telegram` | `telegram/` | `telegram-mcp` Python package, `telegram` MCP server |

Dotnet, Workflow and Vm publish deterministic framework-dependent distributions.
Telegram is a separate Python package. The Resolver is a CLI-only release
participant, not an MCP producer. See [repository guidance](AGENTS.md) for
validation and [release requirements](docs/release/Requirements.md) for publication.

## Installer and resolver

The [Resolver](infrastructure/resolver/README.md) installs, verifies and launches
all enrolled MCP distributions using verified published pins. For example:

```text
dotnet exec <absolute>/Resolver.dll resolve --pin <absolute pin file>
dotnet exec <absolute>/Resolver.dll run --pin <absolute pin file> --workspace <absolute directory> --host <absolute dotnet> --input <name>=<value>...
```

See [distribution and consumer boundary](docs/Distribution.md) for canonical
contract ownership, participants, installation responsibilities and prerequisites.
