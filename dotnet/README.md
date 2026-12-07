# Mcp.Dotnet producer

This directory is the standalone producer boundary for the bounded .NET
build/test MCP server. It owns the Dotnet producer implementation and publishes
the `dotnet` framework-dependent `net11.0` runtime distribution. Consumers
do not build or run this source checkout at runtime.

## Consumer installation

Installation, verification, and launch are owned by the shared resolver
(`infrastructure/resolver/README.md`). The consumer takes this component's pin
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
[`infrastructure/mcp`](../infrastructure/mcp/README.md) adapter. Tool schemas,
result payloads, error codes, and budgets are unchanged except as listed below. The runtime closure is
six files: `Mcp.Dotnet.dll`, its `.deps.json` and `.runtimeconfig.json`,
`FSharp.Core.dll`, `ModelContextProtocol.Core.dll`, and
`Microsoft.Extensions.AI.Abstractions.dll`.

The SDK owns the protocol. Accepted differences from the former host:

- an unknown tool returns JSON-RPC `-32602`; a malformed JSON line returns
  `-32700` when its `id` is readable and otherwise gets no reply, as does a
  request id of an invalid type; a duplicate in-flight request id is not rejected;
  SDK protocol error messages are not shortened;
- the protocol version is negotiated; duplicate JSON keys are collapsed;
  the non-MCP `shutdown`/`exit` methods are gone;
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
`dotnet/Dotnet.fsproj` in Release, running the package gate below, and, when a
behavioral check is needed, a manual smoke: extract the packaged archive and start
the MCP through the Resolver contract. Adding automated tests requires explicit,
specific approval. The production MCP `test` tool is unrelated and remains.

## Producer packaging

From the repository root, build and pin the versioned archive with:

```text
dotnet fsi dotnet/release/Build.fsx
dotnet fsi dotnet/release/Pin.fsx
dotnet fsi dotnet/tests/distribution/Run.fsx
```

The package gate only reads the built and pinned output; it does not build or
regenerate. The scripts stage only the allowlisted runtime files under
`dotnet/dist/dotnet/`. `distribution.json` records the exact archive
allowlist and a lowercase SHA-256 for every runtime file. The generated archive
contains the runtime files, `NOTICE.txt`, and the manifest; source, project,
build output, PDB, and apphost files are rejected. The archive filename
encodes the version only (`v<version>.zip`); the producer identity already comes
from the producer directory, the manifest `id`, the project/assembly
identity, the release context, and the consumer descriptor. Packaging refuses
to run from a dirty source tree and stamps each manifest with the clean
`HEAD` revision it built from.

The manifest is the shared distribution schema v2
(`infrastructure/distribution/README.md`): `producer` (build provenance only),
`launch` (`kind = dotnet-exec`, the entry DLL, and the ordered required
`--dotnet-host` / `--artifact-root` argument descriptors with their closed value
types), `runtime` (framework and version derived from the packaged
`Mcp.Dotnet.runtimeconfig.json` and cross-checked against its hashed bytes),
`sourceRepository` (the trusted Store repository used to derive the release URI),
and `files` (`{ "path", "sha256" }` for every non-manifest archive member, `NOTICE.txt`
included, sorted ordinally). Archive membership is exactly
`files ∪ { "distribution.json" }`; there is no separate `archiveFiles` list.
`path` is an exact slash-separated relative member path; paths are unique
case-insensitively and each payload hash is lowercase SHA-256.
The local `dotnet/dist/consumer-pins.json` is a build output, not a published
release identity.
