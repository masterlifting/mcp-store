# Mcp.Vm producer

`vm/` owns the stdio MCP producer for owned virtual-machine guests and its
distribution. It supports Windows Sandbox and Hyper-V guests.

## Tools

`preflight` lists owned Sandbox guests and provider availability. `create`, `start`,
`execute`, `status`, `connect`, `stop`, and `destroy` manage owned Sandbox guests.
Hyper-V supports `preflight`, `prepare`, `create`, `start`, `status`, `connect`,
`stop`, and `destroy`. Hyper-V `execute` returns `UNSUPPORTED`. Only `create`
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

Guests live under `%LOCALAPPDATA%\Mcp.Vm\hyper-v\guests\<id>`, where `id` is a
GUID. The guest directory contains `guest.json`, `disk.vhdx`, the Hyper-V
configuration folder `mcp-vm-<id>`, and the transient record file
`guest.json.<id>.tmp`. The writer holds `<guest root>\<id>.lock` outside the
guest directory with exclusive access and delete-on-close.

The strict `guest.json` record contains `kind: mcp-vm-guest`, `id`, `state`
(`pending` or `created`), UTC `created`, `name: mcp-vm-<id>`, `parent` (the
base's `base.vhdx` path), and `disk: disk.vhdx`. It is written atomically;
the credential stays in the base and is imported only by the PowerShell child.
The generated credential is never returned by the tools.

`create` accepts `provider: hyper-v`, optional `base` (default
`%LOCALAPPDATA%\Mcp.Vm\hyper-v\base`) and `startupTimeoutMs` from 10000 to
600000 (default 120000). The base path must be a normalized drive-letter
absolute directory path of at most 160 characters, without a trailing separator,
and must not overlap the guest directory. The base must be ready, including a
usable credential, or `create` returns `BASE_REQUIRED`.

The child writes a `pending` record before creating the differencing disk and
VM. The VM is Generation 2, with 4 GB static memory, 2 vCPUs, no network
adapter or vTPM, checkpoints disabled, and Secure Boot with the
`MicrosoftWindows` template. It starts the VM, commits the `created` record,
then probes PowerShell Direct. The result is `{id, state}`: `ready` means the
probe succeeded; `unknown` means the startup window ended while the VM was
observed running, with worker shutdown reserved inside that deadline. The
startup deadline is anchored to the worker's VM uptime observation after
`Start-VM`. The probe and VM-state workers start before the VM start deadline;
worker launch and readiness are bounded by the setup deadline, which reserves
time for worker shutdown. An unconfirmed setup worker launch or shutdown returns
`NATIVE_FAILED` at `start` without create recovery and reports the operator
action to confirm no PowerShell child remains. One absolute deadline covers
probe dispatch, credential transfer, execution, confirmed termination, retry
delay, state observation, and worker shutdown; an unresponsive worker is killed
within that deadline, and an unconfirmed exit, a non-Running VM, or an
observation that cannot complete before the deadline returns `NATIVE_FAILED` at
`probe`. If the operation budget cannot reach the requested startup deadline, the
probe can still return `ready`, but otherwise returns `NATIVE_FAILED` at `probe`
instead of `unknown`.

After a native create failure, invalid response, or interruption, the server
reconciles only after the writer's exit is confirmed, using a separate
60-second window. The error identifies the guest and reports `committed`
(usable), `removed`, or `retained`, with the applicable next action. Recovery
can also be busy or have an unknown outcome. If exit is not confirmed, cleanup
does not run; the error gives the guest ID and operator action. Validation
errors and a held guest lock return without reconciliation.

- `start` starts an Off guest or probes an already Running guest. Other VM
  states fail. A missing parent disk or unusable credential returns
  `BASE_REQUIRED`. It accepts the same `startupTimeoutMs` range and returns
  `{id, state: ready|unknown}`.
- `stop` attempts graceful shutdown for up to 60 seconds, then forces
  `TurnOff` if needed, within a 120-second operation budget. It succeeds only
  when Off is confirmed, keeps the disk and record, and returns
  `{id, running: false}`.
- `status` accepts pending and created records and returns
  `{id, provider: "hyper-v", created, record, state, heartbeat}`. The VM state
  is `running`, `off`, `paused`, `saved`, `starting`, `stopping`, `reset`,
  `other`, or `absent`. Heartbeat is true only for a running VM whose
  Heartbeat integration service reports `OK`.
- `connect` launches `vmconnect.exe localhost -G <vmId>` for the owned VM and
  returns `{id, console: "launched"}`. It provides console access only: it
  neither proves a login nor changes the record. `startupTimeoutMs` is ignored
  for Hyper-V connect.
- `destroy` accepts pending or created records. It validates the record and
  resolves at most one VM with the exact guest name; an absent VM is allowed.
  It stops and removes the VM and confirms its absence before deleting guest
  files. It deletes only the fixed disk and temporary record and empty
  configuration folders, then `guest.json` last and the empty guest directory.
  A missing parent disk does not block destruction. Unexpected entries or
  unproven removal are retained. Success is `{id, removed: true}`. Guest
  reconciliation returns `committed` for a created record only when the guest
  directory still passes the fixed entry check; unexpected entries return
  `retained` without changes.

For `start`, `stop`, and `connect`, ownership requires a valid `created`
record and exactly one VM named `mcp-vm-<id>`. Invalid or pending records and
missing or multiple matching VMs return `NOT_OWNED`. `status` and `destroy`
also accept a valid pending record. Unowned VMs are never changed. Path checks
are lexical; ownership does not verify VM configuration paths or disk sets.
The host routes an ID to the provider whose `guest.json` record exists under
that provider's guest directory; records in both provider roots return
`NATIVE_FAILED` with `guest record is ambiguous`. The Hyper-V child validates
the full strict record. Hyper-V guests are not stopped at server exit.

For create and start, `BASE_REQUIRED` reports `the Hyper-V base is missing or
not ready`. A guest lock held by another operation returns `BUSY` with
`another operation holds the guest`; `NOT_OWNED` reports `guest is not owned`.
A native stop-step failure reports `guest stop was not confirmed`. Destroy
failures report the guest ID, retained disposition and operator action.
Other native failures, timeouts, or unconfirmed exits have their own fixed
messages; raw native errors and credentials are not returned.

## Limitations

Hyper-V `execute` is unsupported. Hyper-V `prepare` and guest lifecycle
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
