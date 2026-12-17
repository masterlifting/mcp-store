# `infrastructure/distribution`

One immutable distribution contract shared by every producer. The wire schema is
producer-independent: a consumer can resolve identity, integrity, launch
requirements, and runtime prerequisites without producer-specific knowledge, and
no producer-ID branch exists anywhere in this module.

`Contract.fs`, `Pin.fs`, and `Archive.fs` are compiled into both the resolver and
`infrastructure/release/Release.fsproj` through explicit ordered `<Compile
Include>` items. Producer release scripts also load the shared sources with
script-relative `#load` paths. `infrastructure/Failure.fs` is the shared pure
failure contract used by both owners. These shared modules contain decision logic:
no processes, filesystem writes, network, credentials, or harness state.

## `Contract.fs` — `DistributionContract`

The manifest carries no schema or format version field. The parser accepts
exactly this one shape and rejects every other document, so changing the shape is
a breaking contract change that moves the parser and the renderer together; there
is no compatibility reader for an older shape.

Illustrative manifest structure; replace placeholders with actual verified values:

```json
{
  "id": "dotnet",
  "version": "<version>",
  "revision": "<40 lowercase hex>",
  "producer": { "sdk": "…", "platform": "…" },
  "launch": {
    "kind": "dotnet-exec",
    "entrypoint": "Mcp.Dotnet.dll",
    "arguments": [
      { "flag": "--dotnet-host", "input": "dotnetHost", "type": "absolute-file" },
      { "flag": "--artifact-root", "input": "artifactRoot", "type": "absolute-directory" }
    ]
  },
  "files": [
    { "path": "FSharp.Core.dll", "sha256": "<64 lowercase hex>" },
    { "path": "Mcp.Dotnet.deps.json", "sha256": "<64 lowercase hex>" },
    { "path": "Mcp.Dotnet.dll", "sha256": "<64 lowercase hex>" },
    { "path": "Mcp.Dotnet.runtimeconfig.json", "sha256": "<64 lowercase hex>" },
    { "path": "Microsoft.Extensions.AI.Abstractions.dll", "sha256": "<64 lowercase hex>" },
    { "path": "ModelContextProtocol.Core.dll", "sha256": "<64 lowercase hex>" },
    { "path": "NOTICE.txt", "sha256": "<64 lowercase hex>" }
  ]
}
```

Invariants enforced by `parse`/`validate`:

- Every displayed field is required; unknown, duplicate, missing, null, or
  wrongly typed fields fail closed. `parse` rejects duplicate JSON keys anywhere
  in the document so two parses cannot silently disagree.
- `launch.kind` accepts exactly `dotnet-exec` or `dotnet-cli`; any other kind fails
  closed. `dotnet-exec` is an MCP launch target: `launch.arguments` is an ordered
  list of structured `flag`/`input`/`type` descriptors — never a shell template —
  and may be empty when the entrypoint takes none; `type` is one of
  `absolute-file` or `absolute-directory`. Flags must be `--`-prefixed, and flags
  and input names are unique case-insensitively. `dotnet-cli` is a CLI-only
  artifact, currently the Resolver itself: it identifies the verified entrypoint
  and runtime prerequisite and its `launch.arguments` must be empty. The resolver
  refuses a `dotnet-cli` manifest as an MCP launch target in both `run` and
  `resolve`.
- The launch kinds are a closed set that is part of the accepted shape: an
  unknown kind is rejected, and no manifest reader over-accepts.
- `producer` records build provenance only. It is not a consumer SDK requirement
  and not a supported-platform claim. Its `sdk` is the version authored once in the
  root `global.json`; its `platform` is the RID the build host observed (never
  authored per component; the publisher asserts its one qualified platform in
  `Update.ps1 -Verify`). The toolchain runtime is not a manifest field: the release
  gate compares the runtime derived from the pinned SDK with the packaged runtime
  configuration of `launch.entrypoint`; already published archives are observed
  without that check so a published version stays addressable.
- The packaged runtime configuration of `launch.entrypoint`
  (`Path.ChangeExtension(entrypoint, ".runtimeconfig.json")`) must be a declared
  `files` member and must declare `Microsoft.NETCore.App`.
  `runtimeRequirementFromConfig` derives framework and version from those bytes
  and rejects duplicate keys first, so the derived prerequisite never depends on
  property order and the manifest never assumes an SDK-to-runtime correspondence.
- `files` covers **every non-manifest archive member**, including `NOTICE.txt`,
  sorted ordinally. Archive membership is exactly `files ∪ {manifest}`;
  `archiveMemberNames` and `trustedArchiveMemberNames` own that derivation.
- Every member path must be a safe slash-separated relative path: no rooted,
  drive-qualified, backslash, empty, current, parent, control, or non-ASCII
  segment. Hashes are exact lowercase 64-character SHA-256 and `revision` is an
  exact lowercase 40-character hex revision; there is no permissive
  normalization and no case-insensitive fallback.
- `resolveUnderRoot` composes a validated relative member beneath an explicitly
  supplied root and fails if the result escapes it. This resolves metadata only:
  installation-root selection, caching, and host discovery are not part of this
  contract.

`storeRepository` is the single trusted publication repository authority.
`validateIdentity` accepts only a bounded lowercase portable component id and a
bounded portable version; `archiveNameFor` (`v<version>.zip`) and `assetUriFor`
(`<storeRepository>/releases/download/<componentId>/v<version>.zip`) derive the
archive name and canonical HTTPS asset URI from that validated identity, so no
authored archive name or asset URI exists and the pin cannot drift from them.

`render`/`toJsonNode` produce the canonical bytes: fixed key order, sorted member
files, and the shared indented formatting, so the standalone and embedded copies
of the manifest are byte-identical by construction.

## `Pin.fs` — `DistributionPin`

The canonical consumer pin, which is also the published
`<component>-<version>-metadata.json` projection: one strict parser, one canonical
renderer, and one whole-record comparison.

```json
{
  "id": "dotnet",
  "version": "<version>",
  "digest": "sha256:<64 lowercase hex>"
}
```

- `consumer-pins.json` is exactly one unwrapped record, not an object keyed by
  component ID. No schema field, keyed schema, compatibility alias, or legacy
  reader exists.
- The three fields are required and exclusive: any other field is malformed.
  The digest is `sha256:` plus 64 lowercase hex characters of the complete ZIP.
- The archive name and asset URI are derived members of the pin (see `Contract.fs`),
  never serialized. The source revision, launch descriptor and producer provenance live in the
  manifest. The runtime prerequisite is derived from the packaged runtime
  configuration. Resolver trusts both only after authenticating the whole
  archive against `digest`.
- `id` and `version` pass `validateIdentity`.
- `compare` covers every field, so an existing remote asset or an existing pin
  cannot be silently reused for a different artifact. Published revision and
  manifest hash are internal release provenance, not part of the pin.

## Consumers of these contracts

- `infrastructure/Distribution.fsx` (`DistributionBuild`) emits the manifest and
  archive.
- `infrastructure/Pins.fsx` (`ReleasePins`) writes the canonical consumer pin.
- `infrastructure/release/Policy.fs` parses the producer `Config.json` only;
  `ReleaseCompare.contractFromPolicy` projects it into the trusted
  `ComponentContract` used by comparison, handoff, evaluate, and orchestration.
- `infrastructure/resolver/` uses the same manifest, pin, archive, and failure
  contracts for installation and launch.

Release and resolver are separate consumers of these shared sources. Producer
release scripts load them with script-relative `#load` paths, so `Policy.fs`
deliberately does not depend on the comparison modules and build/pin scripts
never compile the full release graph.
