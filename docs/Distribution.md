# Distribution and consumer boundary

Each .NET MCP producer publishes a deterministic ZIP. The shared Resolver
installs, verifies and launches the selected archive. The same release
transaction publishes Resolver as a CLI-only artifact.

## Architectural boundary

Distribution is independent of producer implementation language and consumer
harness. Keep artifact identity, integrity, publication, installation, cache
and resolution independent of language-specific build and runtime choices.
Use native toolchains for producer builds and explicit, closed launch
contracts for execution. New producer types must reuse the common guarantees
rather than introduce a parallel distribution lifecycle. Add only the
adaptation required by a concrete producer.

The currently supported release and launch implementation is .NET-specific;
this architectural constraint does not claim support for other runtimes.

## Contract ownership

- [Release requirements](release/Requirements.md) — publication invariants,
  toolchain ownership, verification gates and recovery.
- [Manifest and pin contracts](../infrastructure/distribution/README.md) —
  strict wire shapes, archive identity, member inventory and runtime derivation.
- [Resolver](../infrastructure/resolver/README.md) — CLI, storage, launch inputs,
  verification, failure handling and operational limits.
- [Release tooling](../infrastructure/release/README.md) — publisher entrypoints
  and preparation commands.

## Participants

The enrollment roster is [Participants.json](../infrastructure/release/Participants.json);
each component's release configuration owns its launch descriptor.

| Component | Launch kind | Required launch inputs |
| --- | --- | --- |
| [Dotnet](../dotnet/README.md) | `dotnet-exec` | `dotnetHost`, `artifactRoot` |
| [Workflow](../workflow/README.md) | `dotnet-exec` | `profilesDirectory` |
| [Vm](../vm/README.md) | `dotnet-exec` | None |
| [Resolver](../infrastructure/resolver/README.md) | `dotnet-cli` | None |

Direct Workflow execution may omit its profiles-directory flag; Resolver
execution supplies every declared input. Resolver refuses CLI-only artifacts
as MCP targets and cannot install itself.

## Consumer responsibilities

A consumer selects and trusts an exact published pin (`id`, `version`, `digest`).
It independently authenticates the Resolver bootstrap before first executing
it. Resolver authenticates the producer archive before trusting its manifest
and checks the installed closure against the authenticated inventory. Local
build pins and individual file hashes alone are not publication identities.

The consumer provisions the absolute .NET host and the runtime derived from
the authenticated entrypoint's packaged runtime configuration. The producer
host/runtime prerequisite is independent of project SDK selection. Runtime
version is not a manifest field. Supply the required typed launch inputs
through the Resolver; no consumer-specific paths are authored by the producer.

Consumers own pin selection and updates, integration, workspace configuration,
and installation requests. Resolver owns installation, cache verification,
retained archive repair and launch. Offline disposition of invalid installed
trees and removal of unused revisions are operator-owned; see
[retention and cleanup](../infrastructure/resolver/README.md#retention-and-cleanup).
Consumers qualify their own checkout-independent runtime and stdio acceptance.
Store neither changes consumer repositories nor provisions their agents.

## Partial publication and recovery

Publication is per-component, not atomic across the roster. Use the
[release requirements](release/Requirements.md) for no-clobber, verification
and recovery; inspect published assets before retrying. Do not overwrite
published bytes or infer a hosted identity from a local build.

Telegram remains a separate Python package boundary with its own entrypoint and
transports. It is not enrolled in this .NET distribution transaction.
