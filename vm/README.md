# Mcp.Vm producer

`vm/` owns the stdio MCP producer for owned virtual-machine guests and its
distribution. Windows Sandbox is the supported guest provider. Hyper-V supports
`preflight` and `prepare` only.

## Tools

`preflight` lists owned Sandbox guests and provider availability. `create`, `start`,
`execute`, `status`, `connect`, `stop`, and `destroy` manage owned Sandbox guests.
Only `create` among guest lifecycle tools accepts a provider selector; `create` with provider `hyper-v` returns
`UNSUPPORTED`. The other guest tools take no provider.
Windows Sandbox guests cannot restart after stopping.

`preflight` without a provider reports Sandbox only. With provider `hyper-v` it
reports whether the Hyper-V module, the `vmms` service and `Get-VMHost` work for
the current user (reason `module`, `service`, `host` or `membership`), and the
default base state (`absent`, `ready`, `incomplete`, `damaged`), its created date
and credential presence. It never returns values. When `Get-VMHost` fails and the
user is not in Hyper-V Administrators, it reports `membership`; the server never elevates.

`prepare` builds a Windows 11 Pro base or reuses a ready base (`reused: true`).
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

## Limitations

Hyper-V `create`, `start`, `execute`, `status`, `connect`, `stop` and `destroy` are
not supported yet. `prepare` is not release-qualified. Its build flow has not
been exercised on a host, including the `LabConfig` bypass used when no virtual
TPM is available. Guest
networking is disabled. The server stops guests it created at session end;
if the server is hard-killed, those guests can remain running until stopped or
destroyed. `preflight` lists owned IDs. Guest output uses the guest code page.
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
