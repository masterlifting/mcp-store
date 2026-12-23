# Mcp.Dotnet producer

This directory is the standalone producer boundary for the bounded .NET
build/test/run MCP server. It owns the Dotnet producer implementation and publishes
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

The server exposes the fixed tools `build`, `test`, `run`, and `details` over stdio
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

## Run

`run` executes an existing workspace-relative `.cs` file-based app or `.fsx`
script in a fresh child process. `file` is required; `args` accepts at most 32
strings of at most 1024 characters, `stdin` accepts at most 65536 characters,
`noCache` defaults to false, and `timeoutMs` ranges from 100 to 1800000 with a
default of 180000. `noCache` is valid only for `.cs` files. Arguments are passed
as individual tokens, without a shell. From the workspace root the commands are
`dotnet run --file <absolute-file> [--no-cache] -- <args>` and
`dotnet fsi --exec <absolute-file> -- <args>`. Consumers own execution permissions.

Each build, test, and run child has redirected stdin. Run writes the supplied
text as UTF-8 without a byte order mark, then closes stdin; an omitted value is
empty. Build and test close stdin without writing. The run result `stdin` is
`none` (empty input), `written` (all bytes written and flushed), `closedEarly`
(the pipe closed before the write completed), `failed` (any other stdin write
failure, including a pipe closure the platform does not distinguish from other
errors), or `timeout` (the deadline or cancellation interrupted the write).
For `closedEarly` and `failed`, a root that exits and whose output drains within
the deadline produces status `failed` and keeps its exit code; a deadline or
cancellation still produces `timeout` or `cancelled`. No partial byte count is
reported. Runs of the same normalized `.cs` path share a lease; `.fsx` runs can
overlap. One deadline covers the lease wait and execution. An expired lease wait
returns `RUN_QUEUE_TIMEOUT` without starting a process or creating artifacts. The
deadline is checked again immediately before launch: a run whose deadline has
expired at that check also returns `RUN_QUEUE_TIMEOUT`, starts no process, and
its artifacts are discarded. The check and the process start are separate steps;
a deadline that expires between them starts the process, which is terminated at
once and reported as `timeout` with its run ID and artifacts.
Caller cancellation during the wait or at the launch check starts no process and
discards the artifacts. A cancelled `run` request receives no response, per MCP cancellation.

For run, build, and test, termination attempts a tree kill while the root is
alive. Descendants that outlive the root are best effort and may survive root
exit. Open pipes are drained until EOF, cancellation, or the deadline; deadline
expiration yields timeout and `drainIncomplete`.

The bounded run result includes the status, exit code, duration, initial stdout
and stderr, byte counts for output read, diagnostic counts and initial diagnostics,
a `runId`, and `detailsAvailable`. A timed-out run can leave output unread.
Output starts with at most 8 KiB of stdout and 4 KiB of stderr and can be shortened
further to fit the 16 KiB serialized result budget. The `details` kinds `output`,
`errors`, and `warnings` expose retained evidence, subject to the existing artifact
and paging quotas.

The `stdout` and `stderr` details kinds expose byte-exact retained output for
run, build, and test. Each item is base64 for up to 360 bytes. Reassemble output
by decoding and concatenating items in offset order. The `stream` object carries
`observedBytes`, `retainedBytes`, `quotaTruncated` (observed exceeds retained),
and `drainIncomplete` (EOF was not reached).

C# build diagnostics and program output can share stdout; program text matching
the diagnostic format can be counted as a diagnostic. C# programs that do not
set UTF-8 output encoding can produce replacement characters on cached runs.
The producer decodes captured output as UTF-8 and cannot correct bytes encoded
by the program in another encoding. Scripts outside the workspace cannot run.
Build-server reuse, peak memory, and descendant survival after tree termination
are not established.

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
