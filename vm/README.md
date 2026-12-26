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

`prepare` is the only Hyper-V operation that changes state. It builds the Windows
11 Pro base disk from `iso` (a drive-letter absolute path to an existing `.iso` outside the base directory; UNC and device paths are rejected early)
under `path` (default `%LOCALAPPDATA%\Mcp.Vm\hyper-v\base`) inside `timeoutMs`
(600000–10800000, default 3600000), or reuses a ready base (`reused: true`). The
path must not contain reparse points. The native script checks, under the base
lock, that the ISO is neither a reparse point nor inside the base directory. The
base volume needs the ISO size plus 40 GB free; that check runs under the lock
after the base is inspected and only before a new build, and a shortfall returns
`PREREQUISITE_MISSING` with the required and available bytes.

A damaged MCP base (invalid `base.json` or missing artifacts) returns
`BASE_REQUIRED`; a non-empty directory without the `.mcp-vm-protected` marker that
holds unknown entries returns `INVALID_INPUT`. `prepare.lock` is created only in an
absent, empty or marked directory, so a rejected foreign directory is not modified;
a rejected marked directory can keep an empty `prepare.lock`. Another
running prepare returns `BUSY`.

The base directory keeps the ACL it inherits or that the caller gave it; Hyper-V
adds its own entries to the directory and the files it uses. The server sets no
ACL. The generated password is held as a `SecureString`, written in plaintext only
into the answer image, and stored only in the base's DPAPI-protected
`credential.xml` (current user). Read it locally as the same user with
`(Import-Clixml <base>\credential.xml).GetNetworkCredential().Password`. The
answer image `answer.iso` is transient and deleted before the base is sealed.
Deletion is not forensic erasure. A hard crash can leave plaintext `answer.iso` until
the next prepare on that path reconciles it; if its identity was never journalled,
it is retained and reported for manual deletion. The operator trusts the supplied ISO.

Before sealing, the guest cleanup deletes every `*unattend*.xml` under
`C:\Windows\Panther`, `C:\Windows\System32\Sysprep` and
`C:\$Windows.~BT\Sources\Panther` and in the top level of `C:\`, then verifies that
none remain. It reads no file contents and never receives the password. A location
counts as absent only when the guest confirms it does not exist.

After a cancelled or timed-out build, the server stops the writer and waits up to
10 seconds to confirm its exit. After a failed, cancelled or timed-out build, and
only after a confirmed writer exit, it reconciles the builder VM and files the
journal recorded, inside a separate fixed 120-second window. A failed or timed-out
call reports the cleanup outcome; a cancelled call gets no reply, but the cleanup
still runs. A VM is removed only when its name, configuration directory and disk
match the journal and its attached ISOs are a permitted subset of the journalled
ISOs. Before the journal records the VM id, a VM with no disk and no DVD drive also
matches, because `New-VM` can stop before it attaches the disk. Otherwise the VM is
retained, and every file stays with it. A failed on-entry
reconciliation of an earlier attempt reports that attempt's outcome, and its id when
the journal supplies one.

Sandbox `execute` inputs are opened without following reparse points and are
rejected when they are reparse points, have a link count other than 1, lie inside
`%LOCALAPPDATA%\Mcp.Vm`, or sit below a directory holding `.mcp-vm-protected`.

## Limitations

Hyper-V `create`, `start`, `execute`, `status`, `connect`, `stop` and `destroy` are
not supported yet. `prepare` is not release-qualified. One native run on a host
with a virtual TPM completed the answer image (ADODB.Stream to IMAPI2FS), the
install, PowerShell Direct and the seal; the `LabConfig` bypass used when no
virtual TPM is available was not exercised. Guest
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
