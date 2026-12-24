# Mcp.Vm producer

`vm/` owns the stdio MCP producer for owned virtual-machine guests and its
distribution. Windows Sandbox is the supported provider; Hyper-V is unsupported.

## Tools

`preflight` lists owned guests and provider availability. `create`, `start`,
`execute`, `status`, `connect`, `stop`, and `destroy` manage owned guests.
Windows Sandbox guests cannot restart after stopping.

## Limitations

Guest networking is disabled. The server stops guests it created at session end;
if the server is hard-killed, those guests can remain running until stopped or
destroyed. `preflight` lists owned IDs. Guest output uses the guest code page.
Input files are read with the producer's user rights without secret filtering.
If `wsb start` succeeds but returns no readable Id, a guest started under another
ID is not owned and can remain running until the operator stops it.
On MCP cancellation, the server stops the guest (or the stop can be unconfirmed)
and the caller receives no response. Output redirection binds to the last command
of a `&` chain; wrap the chain in parentheses to capture all of it.

## Build and distribution

Build and package instructions are in [AGENTS.md](../AGENTS.md). The shared
[Resolver](../infrastructure/resolver/README.md) installs, verifies and launches
the archive without launch arguments. Consumers use verified published pins.
