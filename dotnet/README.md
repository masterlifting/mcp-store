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

The server exposes the fixed tools `build`, `analyze`, `test`, `run`, and `details` over stdio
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

## Analyze

`analyze` runs a fresh non-incremental build for a workspace-relative `target`
project, solution, or `.cs` file-based app. It also checks `.fsx` scripts as
described below. Inputs
include `configuration`, `noRestore`, `checks` (exactly one of `diagnostics`,
`format`, or `analyzers`), `analyzersPath`, and `timeoutMs`. The `format` check
is described under Format and also accepts `.fs` targets.

The result contains `ok`, `runId`, `operation`, `status`, `exitCode`,
`durationMs`, `verdict`, `reason`, `errorCount`, `warningCount`,
`observedFindings`, `retainedFindings`, `coverage`, a `findings` preview, and
`detailsAvailable`. Each finding has `checker`, `severity`, `code`, `project`,
`targetFramework`, `file`, `startLine`, `startColumn`, `endLine`, `endColumn`,
`message`, and `messageTruncated`. `checker` is `compiler` for diagnostics
emitted by a Csc, Fsc, or Vbc task, including analyzer diagnostics, and `build`
for other diagnostics. Messages are retained verbatim up to
`MaxFindingMessageLength` (4096 UTF-16 code units); text cut at that limit is not
retrievable. `messageTruncated` is true when text is cut. Preview messages are
shortened further to `MessageMaxLength` (512 UTF-16 code units); a page may also
shorten a message to fit the wire budget, without changing retained evidence.

For build targets, coverage counts project and target framework entries: `observed` means a
project context executed a Csc, Fsc, or Vbc task without skipping compiler
execution, `skipped` means a project context started without such a task or a
solution member is disabled, and `unknown` means an expected pair had no
matching project context. The expected project set comes from binlog evaluation
and project-start events; solution members come from the solution configuration
in those events, not from parsing `.sln` or `.slnx` files. Missing or unreadable
solution member configuration makes the verdict inconclusive.
`clean` requires complete coverage and no findings; incomplete coverage or
execution that cannot establish a verdict is `inconclusive` with a reason.
Otherwise findings yield `findings`.
For build targets, `clean` also requires a successful build and a zero exit code; without findings, failure of either yields `inconclusive`.
An unmatched evaluation for a started real-project context yields the reason
`project started without evaluation`.

Exceeding an accumulation cap yields `inconclusive` and counts are lower bounds:
`MaxAnalysisIdentities` is 100000, `MaxAnalysisEvaluations` is 50000,
`MaxAnalysisContexts` is 50000, and `MaxAnalysisPairs` is 100000.
`MaxRetainedDiagnostics` is 4096 retained findings; retention alone does not bound
the observed counts. `MaxBinlogBytes` is 16 MiB. Artifact quota exhaustion at
allocation returns an error envelope; exhaustion during or at completion of the
run returns a success envelope with `runId` null and an inconclusive verdict.

For an analyze run, `details` kind `analysis` pages coverage entries first, then
findings. If an entry cannot fit the result budget, `RESULT_BUDGET_EXCEEDED` is
returned at offset N; continue at offset N+1. Counts stay exact unless an
accumulation cap was exceeded.
`errors` and `warnings` expose build-parser text diagnostics for builds and
structured findings for scripts. `output` exposes
decoded text lines prefixed with `stdout: ` or `stderr: `, with stdout lines
before stderr lines; unlike the byte-exact `stdout` and `stderr` pages, it does
not preserve the original bytes or line endings.

The analyze deadline covers the queue wait, process execution, binlog replay,
and coverage and evidence shaping inside replay. Cancellation is checked between
replayed events and during those loops; it is not a hard bound on an individual
replay operation. Parsing captured output, persisting artifacts, and shaping the
compact response after replay are outside that deadline.

### F# scripts

For an `.fsx` target, analyze type-checks the target and its in-workspace
`#load` closure using the SDK FSharp.Compiler.Service, without a build, restore,
or script execution. This is verified with SDK 11.0.101. `configuration` and
`noRestore` are rejected for `.fsx` targets.

The accepted directives are `#load` with a literal path, `#nowarn`, and
`#warnon`. Every other directive, including `#r`, `#I`, and `#line`, yields
`inconclusive`. A directive-like line inside a string or comment can also yield
`inconclusive`. A directive inside an inactive conditional region is not part
of the checked compilation and is not observed; only conditionals that use
`EDITING` are rejected.

analyze assumes the workspace is not modified adversarially while the check runs; containment is validated before checking, not enforced during it.

The closure is bounded to 128 files, load depth 32, 256 load edges, 1 MiB per
file, and 4 MiB total source. The result is bounded to 4096 diagnostics and
16 MiB.

Each target `#load` directive forms a submission containing all its path
arguments. Loaded files are checked in submission order, with dependencies
ordered within each submission, followed by the target. A file that F#
Interactive would evaluate in more than one submission yields `inconclusive`
and identifies the repeated file as `<file>` in the reason below, using a
workspace-relative path with forward slashes. When reusable scripts
share a transitive dependency, load them in one directive in dependency order,
for example `#load "Producer.fsx" "Consumer.fsx"`. Keep each reusable script's
own direct `#load` dependencies; separate entrypoint directives can create
incompatible type identities.

Coverage has one entry per closure file, with the entry script first and
`targetFramework` null; checked files are `observed`. A valid worker-reported
inconclusive result has one `unknown` entry for the target; worker failure,
timeout, cancellation, and result-validation failure can have no entries.
Findings have `checker` = `compiler`
and `project` = the entry script. A diagnostic outside the closure has null
file and location.

FCS checks the closure as one compilation, so closure files or modules with the
same name yield `inconclusive`, even in different directories. F# Interactive
stops at the first failing interaction, whereas analyze reports all of them. The
target's declarations are checked after all loaded files, not interleaved with
its `#load` directives. A script that declares a top-level `module` can check
without errors although F# Interactive cannot execute it, so a checked verdict
does not mean the script runs.

Inconclusive script reasons are:

| Reason |
| --- |
| `script input is invalid` |
| `script source is outside the workspace` |
| `script source is missing` |
| `script source is not a checkable file` |
| `script source or ancestor is a reparse point` |
| `script source limit exceeded` |
| `script dependency graph limit exceeded` |
| `script dependency cycle detected` |
| `script file is evaluated in more than one submission: <file>` |
| `script load directive is unsupported` |
| `script reference directive is unsupported` |
| `script include directive is unsupported` |
| `script directive is unsupported` |
| `script editing conditional is unsupported` |
| `script SDK reference is unavailable` |
| `script compiler options are invalid` |
| `script diagnostic limit exceeded` |
| `script module names conflict` |
| `script source could not be read` |
| `script worker did not produce a valid result` |
| `script check timed out` |
| `script check was cancelled` |
| `script result validation exceeded the deadline` |
| `script result validation was cancelled` |

### F# analyzers

`checks: ["analyzers"]` opts in to checking one workspace-relative `.fsproj` or `.fsx`.
Supply `analyzersPath` as an existing workspace-relative directory; it is rejected
for other checks. The workspace tool manifest supplies the `fsharp-analyzers` CLI
pin, and the workspace supplies the analyzer DLLs. The server does not install
tools; `dotnet tool run` may restore the declared tool from configured feeds.
`noRestore` is rejected; `configuration` is rejected for scripts and passed for
projects only when supplied. The equivalent commands, run from the workspace root, are:

```text
dotnet tool run fsharp-analyzers --project <abs .fsproj> --analyzers-path <abs dir> --fail-on-type-errors --report <file.sarif> [--configuration <c>]
dotnet tool run fsharp-analyzers --script <abs .fsx> --analyzers-path <abs dir> --fail-on-type-errors --report <file.sarif>
```

The CLI treats `--project` and `--script` paths as glob patterns. A target whose absolute path,
including the workspace root, contains any of `* ? [ ] { }` is rejected with
`InvalidInput`. `--analyzers-path` is a literal directory and is not affected.

The CLI performs a design-time build for projects and may restore packages. Scripts
are compiled by the CLI, not design-time built. The default diagnostics script
closure policy does not apply to the analyzers route. The F# dependency manager
resolves `#r "nuget: ..."` using user-profile caches (`~/.packagemanagement` and
NuGet packages) and may restore from configured feeds on a cache miss. The CLI
also analyzes the generated dependency-manager `.fsx` in that cache; findings
there have `file: null`. Analyzer DLLs execute as code from the workspace.
The CLI loads only `*Analyzer*.dll` files and silently
skips unloadable DLLs. Containment validates the analyzer directory and its
ancestors, not each DLL. A project is rejected when the project file itself
declares a non-empty `TargetFrameworks`. `Directory.Build.props`, imported props
and conditions are not evaluated, so an effectively multi-target project can pass
and its findings have no per-framework attribution.
The SARIF report is limited to 16 MiB. Coverage has one entry keyed to the project
or entry script, observed only for one valid complete CLI report. Findings from
loaded files are retained; absolute, invalid or escaping location URIs have
`file: null`. Findings include the `analyzers` checker.
SARIF level `error` maps to error and `warning` maps to warning; an absent level
or any other value maps to `unclassified`. Error and warning counts exclude
unclassified findings.

Inconclusive reasons include:

- `fsharp-analyzers is not declared in the workspace tool manifest`
- `fsharp-analyzers report is missing`, `fsharp-analyzers report exceeds size limit`,
  `fsharp-analyzers report is malformed`
- `analysis incomplete`, `fsharp-analyzers exit code and report disagree`
- `no analyzer DLLs found`, `analyzer assemblies could not be loaded`,
  `analyzer FSharp.Core version mismatch`, `project type check failed`,
  `script type check failed`, `analysis aborted`, `project could not be loaded`,
  `script could not be loaded`
- `fsharp-analyzers exited with code <n>`, `fsharp-analyzers timed out`,
  `fsharp-analyzers was cancelled`, and the shared analysis budget reason.

Omit the opt-in and `analyzersPath` to use the default compiler diagnostics.
To roll back script support, revert the script-support change; project analyzers and compiler diagnostics remain available.

### Format

`checks: ["format"]` is check-only: it never writes sources, passes no
`--severity`, runs no analyzers, and does not install or restore tools.
Restore output under `obj/` can appear. `configuration` is rejected; `noRestore`
is rejected for `.fs` and `.fsx` targets and otherwise adds `--no-restore`.

Routing:

- Project, solution, or no target: `dotnet format whitespace <workspace>
  --verify-no-changes --report <file> --binarylog <file>`, then, when the binlog
  shows a C# or VB compiler task, `dotnet format style` with the same arguments
  without the binlog. The binlog supplies projects, compiler tasks, and sources.
- `.cs` file: the owning `.csproj` is the nearest ancestor directory holding
  exactly one. Several candidates in that directory are ambiguous ownership and
  give an inconclusive result. With no owning project, the file is checked as a
  file-based app. Only the owned-project route passes `--include <workspace-relative
  path>`, because `dotnet format` silently matches nothing for an absolute
  `--include`. The file must appear in a `Csc` task's sources; when the binlog
  scan reaches its budget, the result is inconclusive for the budget even if the
  file was not seen.
- F# sources of a loaded project, and `.fs` or `.fsx` targets (the file only):
  `dotnet tool run fantomas check <./relative files>` in batches of at most
  24000 argument characters. Consumers pin `fantomas` in `.config/dotnet-tools.json` or
  `dotnet-tools.json` and run `dotnet tool restore` themselves. `.fantomasignore`
  and `.editorconfig` are honoured.

Findings have `checker` = `format` and severity `error`. `dotnet format`
findings carry the diagnostic id, line, and column; Fantomas findings have no
code or location. `project` is the owning project when known. For a project,
solution, or workspace target, a source that more than one of the checked
projects compiles gives findings with `project: null`, and an F# source is
passed to Fantomas once; a `.cs` target names the project selected for it.
Coverage is
`observed` for a project whose format steps were definitive, `skipped` for a
project with no compiler task, and `unknown` otherwise.

Stdout and stderr are the step outputs concatenated in step order without
boundary markers. When no process runs, `exitCode` is 0 with an `inconclusive`
verdict. The deadline covers every step and the binlog scan; later steps are
not started once it expires, and an expiry after the last step still gives a
`timeout`.

Inconclusive reasons are:

| Reason |
| --- |
| `format check timed out` |
| `format check was cancelled` |
| `analysis budget exceeded; counts are lower bounds` |
| `owning project of the .cs file is ambiguous` |
| `dotnet format <subcommand> exited with code <n>` |
| `format binlog missing`, `format binlog exceeds size limit`, `format binlog could not be read` |
| `dotnet format report is missing or invalid` |
| `dotnet format exit code and report disagree` |
| `the .cs file is not compiled by its owning project` |
| `the .cs file was not loaded by dotnet format` |
| `no project was loaded by dotnet format` |
| `F# intermediate output directory unavailable`, `F# source list unavailable`, `F# source outside the workspace or not checkable` |
| `Fantomas is not declared in the workspace tool manifest` |
| `Fantomas could not check every file (tool unavailable or not restored, parse error, or missing input)` |
| `Fantomas exited with code <n>` |
| `Fantomas output could not be matched to the checked files` |
| `dotnet sln list exited with code <n>`, `dotnet sln list output was truncated` |
| `<n> solution member(s) were not loaded by dotnet format` |
| `the workspace root contains several solution files`, `the workspace root could not be listed` |
| `coverage incomplete: <n> skipped, <n> unknown` |
| `no project or file was checked` |

Solution members: a `.sln` or `.slnx` target, or an omitted target whose
workspace root contains exactly one `.sln` or `.slnx` file (the solution
`dotnet format` selects), adds one step after the format steps,
`dotnet sln <solution> list`; a root with several solution files or one that
cannot be listed is inconclusive (`the workspace root contains several solution
files`, `the workspace root could not be listed`). The step exists because the
binlog omits a member project that fails to load (malformed project XML,
unresolvable SDK). Lines of its
output that end in a project file extension are the members, resolved against
the solution directory; header lines are not matched by text. A member absent
from the binlog appears in coverage as `unknown` and makes the result
inconclusive. The step is skipped when an earlier step already made the result
inconclusive. Documents that `dotnet format` skips inside a loaded project are
not detected.

## Run

`run` executes an existing workspace-relative `.cs` file-based app or `.fsx`
script in a fresh child process. `file` is required; `args` accepts at most 32
strings of at most 1024 characters, `stdin` accepts at most 65536 characters,
`noCache` defaults to false, and `timeoutMs` ranges from 100 to 1800000 with a
default of 180000. `noCache` is valid only for `.cs` files. Arguments are passed
as individual tokens, without a shell. From the workspace root the commands are
`dotnet run --file <absolute-file> [--no-cache] -- <args>` and
`dotnet fsi --exec <absolute-file> -- <args>`. Consumers own execution permissions.

`environment` optionally sets or overrides variables in the child process only;
omitting it or passing an empty object leaves the inherited environment unchanged.
It accepts at most 32 entries. Names must be non-empty, at most 256 characters,
and contain neither `=` nor NUL; string values must be non-null, at most 32768
characters, and contain no NUL. Removal is not supported. On Windows variable
names are case-insensitive in the child environment.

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
`stdoutTruncated` and `stderrTruncated` indicate that the corresponding inline
text does not contain all bytes read. The `details` kinds `stdout` and `stderr`
provide the full output subject to retention quotas.

The `stdout` and `stderr` details kinds expose byte-exact retained output for
run, build, test, and analyze. Each item is base64 for up to 360 bytes. Reassemble output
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
