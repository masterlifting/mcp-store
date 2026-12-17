# Mcp.Dotnet producer

This directory is the standalone producer boundary for the bounded .NET
build/test MCP server. It owns the Dotnet producer implementation and publishes
the `dotnet` framework-dependent distribution using the repository toolchain.
Consumers do not build or run this source checkout at runtime.

## Consumer installation

Installation, verification, and launch are owned by the shared resolver
([Resolver](../infrastructure/resolver/README.md)). The consumer takes this component's pin
from verified published release metadata and starts the MCP through that boundary;
it does not select an extraction root, verify release hashes, or compose the
process itself.

The manifest describes launch metadata only: `kind = dotnet-exec`, the entry
assembly, and the ordered required arguments the resolver supplies from validated
launch inputs. The resulting child command line is:

```text
<absolute-dotnet-host> exec <install>/Mcp.Dotnet.dll --dotnet-host <absolute-dotnet-host> --artifact-root <absolute path>
```

The host path is supplied through the resolver, which launches the entrypoint with
the caller's absolute host and rejects a non-absolute or missing value. The
producer itself also rejects relative, non-canonical, workspace-local, missing, or
reparse-point hosts.

The producer requires an explicit `artifactRoot` passed as a launch input. It
must be a fully-qualified local absolute path outside the trusted workspace; the
producer never resolves a relative path and never derives an OpenCode-specific
path. Roots are canonicalized, validated without side effects, and rejected when
they are the workspace root or a descendant, an existing file, a reparse point,
a path that traverses a reparse point, or a Windows UNC/network path.

Run state is namespaced as `<artifact-root>/<workspace-id>/<run-id>`, where
`workspace-id` is the lowercase SHA-256 hex of the canonical trusted workspace
(case-normalized only on Windows) and `run-id` is an opaque directory name that
is independent of the public run identifier. The root itself is consumer-owned.
Cleanup recursively removes only registry-owned run directories and then removes
the owned workspace namespace non-recursively only when it is empty; it never
removes the shared root, sibling workspaces, or unrelated entries. Per-run
isolation, aggregate and per-artifact quotas, retention, and cleanup apply
identically to every external root.

The MCP host/runtime startup prerequisite is consumer-provisioned and is
independent of project SDK selection. Project build/test runs use the normal
workspace or project SDK selection; the producer neither pins nor overrides it.

The server exposes the fixed tools `build`, `test`, and `details` over stdio
through the official MCP SDK (`ModelContextProtocol.Core`) and the shared
[`infrastructure/mcp`](../infrastructure/mcp/README.md) adapter. `protocol/Host.fs`
owns tool schemas and result shaping;
`domain/Budgets.fs` owns resource budgets. The runtime inventory is defined
by [release/Config.json](release/Config.json).

The SDK owns the protocol. Current host behavior:

- an unknown tool returns JSON-RPC `-32602`; a malformed JSON line returns
  `-32700` when its `id` is readable and otherwise gets no reply, as does a
  request id of an invalid type; a duplicate in-flight request id is not rejected;
  SDK protocol error messages are not shortened;
- the protocol version is negotiated; duplicate JSON keys are collapsed;
  only the supported MCP protocol is exposed;
- capabilities are the SDK defaults `tools.listChanged: true` (the list never
  changes) and `logging: {}`;
- argument binding failures return `INVALID_INPUT` with
  `argument '<name>' is unknown or has an invalid value` or `arguments are invalid`;
  a missing `details` `runId` returns `runId is required`; a negative `timeoutMs`
  returns the same range message as any other out-of-range timeout;
- stderr carries only startup failures and unexpected tool failures, without
  per-call completion or cancellation lines.

The implementation has no dependency on OpenCode APIs; OpenCode owns only its
consumer descriptor, launcher, and tool-facing contracts.

## Verification

The producer has no automated behavioral test suite. Verify a change by building
`dotnet/Dotnet.fsproj` in Release, running the linked package gate, and, when a
behavioral check is needed, a manual smoke: extract the packaged archive and start
the MCP through the Resolver contract. Adding automated tests requires explicit,
specific approval. The production MCP `test` tool is unrelated and remains.

## Producer packaging

Use the ordered build, pin and package-gate commands in [AGENTS.md](../AGENTS.md).
The archive uses the [shared manifest and pin contract](../infrastructure/distribution/README.md)
and this component's release configuration. The packaging scripts stage the
allowlisted runtime files under `dotnet/dist/dotnet/`; package qualification
requires a clean source tree. The packaged runtime configuration determines the
consumer runtime prerequisite.

The local `dotnet/dist/consumer-pins.json` is a build output, not a published
release identity.
