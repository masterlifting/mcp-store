# Mcp.Vm producer

`vm/` owns the stdio MCP producer for owned virtual-machine guests and its
distribution. It supports Windows Sandbox and Hyper-V guests.

## Tools

`preflight` lists owned Sandbox guests and provider availability. `create`, `start`,
`execute`, `status`, `connect`, `stop`, and `destroy` manage owned Sandbox guests.
Hyper-V supports `preflight`, `prepare`, `create`, `start`, `execute`, `status`,
`connect`, `stop`, and `destroy`. Only `create`
among guest lifecycle tools accepts a provider selector; the other guest tools
route by guest ID. Windows Sandbox guests cannot restart after stopping.

`preflight` without a provider reports Sandbox only. With provider `hyper-v` it
reports whether the Hyper-V module, the `vmms` service and `Get-VMHost` work for
the current user (reason `module`, `service`, `host` or `membership`), and the
default base state (`absent`, `ready`, `incomplete`, `damaged`), its created date
and credential presence. Its `owned` array contains up to 64 valid guest records
as `{id, state, created}`, newest first. The list is read from disk even when
Hyper-V is unavailable; invalid records and other entries are excluded.
It never returns credential values. When `Get-VMHost` fails and the
user is not in Hyper-V Administrators, it reports `membership`; the server never elevates.
The Hyper-V result has `providers.hyper-v` with `available`, optional `reason`
and `base` (`state`, `created`, `credential`, `path`), plus the `owned` array.

`prepare` builds a Windows 11 Pro base or reuses a ready base. Its result is
`{base, reused, durationMs}`; `reused: true` identifies a ready base.
`path` is the base directory (default `%LOCALAPPDATA%\Mcp.Vm\hyper-v\base`).
`iso` is an optional drive-letter absolute `.iso` path and `workPath` is an
optional work directory for attempt files; both are required to build a base.
The directory paths must be normalized drive-letter absolute paths without a
trailing separator, at most 160 characters, and neither `path` nor `workPath`
may be the same as or inside the other. The ISO path is at most 400 characters. A ready base is reused without
reading the ISO. `timeoutMs` ranges from 600000 to 10800000 (default 3600000).

The base directory contains only `prepare.lock`, `prepare.json`, `base.json`,
`base.vhdx`, `credential.xml`, and attempt-specific `prepare.json.<attempt>.tmp`
and `base.json.<attempt>.tmp` record files. Other entries return `INVALID_INPUT`
without modifying the directory. A `.mcp-vm-protected` file is unknown content;
delete that file or rebuild in a clean directory. A damaged base returns
`BASE_REQUIRED`; another running prepare returns `BUSY`. A build uses
`<workPath>\mcp-vm-base-<attempt>` for its copied ISO, answer image, and builder
configuration. The base volume needs 40 GB free and the work volume needs the
ISO size; needs add when they share a volume. A shortfall returns
`PREREQUISITE_MISSING` with required and available bytes.

The base directory keeps the ACL it inherits or that the caller gave it; Hyper-V
adds its own entries to the directory and the files it uses. The server sets no
ACL. The generated password is held as a `SecureString`, written in plaintext only
into the answer image, and stored only in the base's DPAPI-protected
`credential.xml` (current user). Read it locally as the same user with
`(Import-Clixml <base>\credential.xml).GetNetworkCredential().Password`. The
answer image `answer.iso` is transient and deleted before the base is sealed.
Deletion is not forensic erasure. A hard crash can leave plaintext `answer.iso`
in the attempt directory until reconciliation. The operator trusts the supplied ISO.

Before sealing, the guest cleanup deletes every `*unattend*.xml` under
`C:\Windows\Panther`, `C:\Windows\System32\Sysprep` and
`C:\$Windows.~BT\Sources\Panther` and in the top level of `C:\`, then verifies that
none remain. It reads no file contents and never receives the password. A location
counts as absent only when the guest confirms it does not exist.

After a cancelled or timed-out build, the server stops the writer and waits up to
10 seconds to confirm its exit. After a failed, cancelled or timed-out build, and
only after a confirmed writer exit, it reconciles the builder VM and the files
identified by the journal's work directory and builder name, inside a separate
fixed 120-second window. A failed or timed-out
call reports the cleanup outcome; a cancelled call gets no reply, but cleanup
still runs. Reconciliation identifies the builder by its recorded VM id and name,
or by a unique name before the id is recorded. If removal is not proven, every
file stays. Otherwise cleanup removes only the attempt files and fixed base files
recorded by the procedure, and removes the journal last. An earlier attempt's
work directory is recorded in its journal.

## Hyper-V guests

Guests live under `%LOCALAPPDATA%\Mcp.Vm\hyper-v\guests\<id>` (a GUID). The
directory contains `guest.json`, `disk.vhdx`, configuration folder `mcp-vm-<id>`
and transient `guest.json.<id>.tmp`. The writer holds `<guest root>\<id>.lock`
outside the directory with exclusive access and delete-on-close.

`guest.json` holds identity, state, base path and `vmId`. The id is null until
the VM exists and required when created; a missing key is not owned. Tools
never return the generated credential.

`create` accepts `provider: hyper-v`, optional `base` (default
`%LOCALAPPDATA%\Mcp.Vm\hyper-v\base`) and `startupTimeoutMs` from 10000 to
600000 (default 120000). Base must be a normalized drive-letter absolute
directory path, at most 160 characters, without a trailing separator or overlap
with the guest directory. It must be ready with a usable credential, or
`create` returns `BASE_REQUIRED`.

Create writes a pending record, creates the disk and VM, saves `vmId` immediately,
configures the VM, commits `created`, starts it and probes readiness.
The Generation 2 VM has 4 GB static memory, 2 vCPUs, no network or vTPM,
disabled checkpoints and Secure Boot with the `MicrosoftWindows` template.
`created` means VM and disk exist and are configured, irrespective of running
state or readiness. Create returns `{id, state: ready|unknown}`.

The create and start probe checks VM state by id and tries PowerShell Direct
with the base credential in the child. The limit is the earlier of start time
plus `startupTimeoutMs` and the operation deadline minus 20 seconds of cleanup
grace. Session success before the limit gives `ready`; Running at the limit
gives `unknown`.
Leaving Running first gives `NATIVE_FAILED` at `probe`. Each child has one
absolute deadline; the host kills its process tree if a native call blocks past it.

- `start` starts Off or probes Running; other states fail. A missing parent disk
  or unusable credential gives `BASE_REQUIRED`. It accepts the same timeout
  range and returns `{id, state: ready|unknown}`.
- `stop` waits up to 60 seconds for graceful shutdown, then uses `TurnOff`,
  within the 120-second budget minus cleanup grace. It succeeds only when Off
  is confirmed, retains the disk and record, and returns `{id, running: false}`.
- `status` returns `{id, provider: "hyper-v", created, record, state, heartbeat}`.
  State is `running`, `off`, `paused`, `saved`, `starting`, `stopping`, `reset`,
  `other` or `absent`. Heartbeat is true only when Running and the Heartbeat
  integration service reports `OK`.
- `connect` launches `vmconnect.exe localhost -G <vmId>` and returns
  `{id, console: "launched"}`. It neither proves login nor changes the record;
  `startupTimeoutMs` is ignored.
- `execute` runs a command as the generated `mcp` administrator through
  PowerShell Direct. Omit `runAs`; supplying it returns `UNSUPPORTED`.
  `command` has 1–8000 characters, `timeoutMs` is 1000–43200000 (default
  900000), and up to 32 input paths of at most 1024 characters are accepted.
  Inputs must exist, have unique leaf names, contain no reparse points, and
  total at most 256 MiB. The host checks inputs before the timeout budget;
  transfer to `C:\vm\in\<n>` runs inside it.
  The result contains `status`, `guest`, `stdout`, `stdoutBytes`,
  `stdoutTruncated`, `stderr`, `stderrBytes`, `stderrTruncated`, `inputs`,
  `outputPath`, and `exitCode` when exited. The inputs list maps caller paths
  to guest paths when staging completed. The returned output snapshots are
  bounded; byte counts report file lengths.
- `destroy` accepts pending or created records, returning `{id, removed: true}`;
  a missing parent disk does not block destruction.

Start, stop and connect require a created record and its VM id with exact name
`mcp-vm-<id>`; a missing VM or different name is `NOT_OWNED`. Status also accepts
pending: a missing recorded VM is `absent`; with null id, exact-name lookup
returns `absent` for none or `NOT_OWNED` for several. Listing failure is
`NATIVE_FAILED`. Unowned VMs are never changed. Path checks are lexical, without
VM configuration path or disk-set checks. Routing uses the provider with the
record; records in both roots give `NATIVE_FAILED`, `guest record is ambiguous`.
Guests are not stopped at server exit.

Destroy and pending cleanup check fixed
entries, resolve by id and exact name (or unique exact name for null id), stop
using the same routine, remove and confirm the VM gone by id before file changes.
An absent VM is allowed; doubt retains everything. Remove fixed files and empty
configuration folders, `guest.json` last, then the empty directory.

After a native create failure, invalid response or interruption, the server
runs `reconcile-guest` after confirmed child exit, within 60 seconds. `committed`
means the created record, matching VM and disk exist with only fixed entries,
not readiness; use status,
start or connect. `removed` means cleanup succeeded; for `retained`, inspect VM
`mcp-vm-<id>` and the directory. Recovery can be busy or unknown. If exit cannot
be confirmed after killing the child process tree, no recovery runs; the error
gives the guest id and operator action. Validation errors and a held guest lock
return without reconciliation.

`BASE_REQUIRED`: `the Hyper-V base is missing or not ready`; lock `BUSY`:
`another operation holds the guest`; `NOT_OWNED`: `guest is not owned`;
stop failure: `guest stop was not confirmed`. Destroy failures report guest id,
retained disposition and operator action. Raw native errors and credentials are not returned.

## Limitations

Hyper-V commands run in a non-interactive PowerShell Direct logon: there is no
desktop, nothing appears on the console, and guests have no network adapter.
Inputs and outputs stay on the guest disk until `destroy`. `outputPath` is a
guest path; read other files with another `execute` or through `connect`.
A timeout or cancellation after the command may have started prompts a stop
attempt after confirmed child exit; `guest` is `stopped` or `stopUnconfirmed`.
Cancellation before the execute child launches runs no stop. Use `start` to run
a stopped guest again. Hyper-V `execute`, `start`, `stop`, `connect`, and `destroy`
return `BUSY` when another of these operations holds the host gate for that guest;
`status` remains available. Use only one server per guest. The host input check
precedes the child budgets.
The execute child budget is `max(30, ceil(timeoutMs/1000) + 20)` seconds, plus
up to 10 seconds for exit confirmation. A follow-up stop has a separate 120-second
budget plus up to 10 seconds for exit confirmation. Runs longer than 30 minutes
are not qualified. After a hard server kill
during `execute`, end the orphaned `powershell.exe` child, then `stop` the guest;
the guest lock returns `BUSY` until the child ends.

Hyper-V `prepare` and guest lifecycle
operations require manual qualification on a Hyper-V host, including the
`LabConfig` bypass used when no virtual TPM is available. No release
qualification is claimed. Console connect does not establish a login.
Deletion is not forensic erasure.

Sandbox guest networking is disabled. The server stops Sandbox guests it created
at session end; if the server is hard-killed, those guests can remain running
until stopped or destroyed. Sandbox `preflight` lists owned IDs. Guest output
uses the guest code page.
Input files are read with the producer's user rights without secret filtering.
If `wsb start` returns an unreadable or different ID, a guest started under
another ID is not owned and can remain running until the operator runs `wsb stop`.
`create` is bounded by `startupTimeoutMs` plus a 15-second reconciliation grace,
plus up to 30 seconds for stop after cancellation. `execute` is bounded by
`timeoutMs` plus a 30-second stop or diagnosis grace.
Each execution with inputs stages them on the host and shares them read-only
with `wsb share` at `C:\vm\in\<n>`, inside the `timeoutMs` budget. A nonzero share exit
returns `NATIVE_FAILED`, a launch failure `PREREQUISITE_MISSING`, and budget end
`status: timedOut`. Earlier inputs remain visible until the guest stops. The writable output mapping is guest-scoped: commands can
read and change earlier executions' outputs. Run-scoped paths refer to the guest
run directory.
On MCP cancellation, the server stops the guest (or the stop can be unconfirmed)
and the caller receives no response. Output redirection binds to the last command
of a `&` chain; wrap the chain in parentheses to capture all of it.

## Build and distribution

Build and package instructions are in [AGENTS.md](../AGENTS.md). The shared
[Resolver](../infrastructure/resolver/README.md) installs, verifies and launches
the archive without launch arguments. Consumers use verified published pins.
