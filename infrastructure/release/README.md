# `infrastructure/release`

The compiled release runner separates producer preparation from publication. Producer
build, packaging, and the package gates run only during preparation with publication
credentials removed; publication validates data and then uses the existing single transaction.

## CLI

```text
ReleaseRunner prepare <Config.json> <outdir>
ReleaseRunner publish <Config.json> <candidate-directory> --workspace-root=<trusted-checkout> --event-sha=<exactHEAD> --repo=<masterlifting/mcp-store>
```

The publish flags are required, unique, and the only accepted flags. The repository
is fixed to `masterlifting/mcp-store`. The trusted checkout must resolve to the exact
event HEAD. Candidate input is a data-only directory containing exactly the producer
archive and standalone `distribution.json`; candidate members are never executed.

Preparation writes only those two files. Publication reads the canonical roster and
producer policy from the trusted checkout, validates candidate archive membership,
inner archive structure, manifest identity, and event revision before requiring the
exact `MCP_RELEASE_DO_UPLOAD=true` opt-in and `GITHUB_TOKEN`. There is no local-mirror
fallback. Remote archive and metadata observations, immutable assets, and recovery
remain owned by `ReleaseEvaluate` and `ReleaseTransaction`.

The project compile order is explicit in `Release.fsproj`, and that ordered
`<Compile Include>` list is the single authored source list: the release workflow
stages the publisher from it verbatim. It compiles the shared, pure distribution
contract first — `infrastructure/distribution/Contract.fs` (manifest types, strict
parser/renderer, semantic validation, bounded root resolution) and
`infrastructure/distribution/Pin.fs` (canonical consumer pin / release metadata) —
then `Policy.fs`, which parses a producer's canonical `Config.json` and nothing
else; the archive name and asset URI derive there from the validated component id and
version and the trusted Store repository, so `Config.json` declares neither.
`ReleaseCompare.contractFromPolicy` projects that policy into the trusted
`ComponentContract` so identity, member allowlist, source repository, launch
descriptor, and build provenance are re-derived rather than re-implemented by each
caller. See `infrastructure/distribution/README.md` for the schema and its
invariants.

## Policy and toolchain

[Release requirements](../../docs/release/Requirements.md) own publication,
trust, toolchain, no-clobber and recovery invariants. The
[enrollment roster](Participants.json) identifies each participant and its
configuration; component roots derive from the registered config path.

`Update.ps1 -Project` reads the bootstrap projection before SDK installation.
`Update.ps1 -Verify` invokes `Toolchain.fsx` and the shared `Toolchain.fs`
evaluator after installation. Native MSBuild evaluation supplies the selected
SDK, target framework, language version, bundled framework and matching
`KnownFrameworkReference`. The FSI entry prints four verified values (SDK,
runtime, target framework and language version); PowerShell validates the
publisher platform and hands the five values to the publication stage. The
isolated publisher project is generated from the ordered compile items in
`Release.fsproj` with repository build imports suppressed. It uses the verified
framework and language version.

The candidate's runtime requirement, derived from its packaged runtime
configuration, must match the verified toolchain runtime. Published archive
observation does not impose the current toolchain runtime on an existing release.

## Commands

- `Update.ps1 -Project` / `-Verify` — canonical toolchain projection and executing-toolchain check.
- `Check.ps1 -Components <projection>` — cross-stage guard over `release.yml`, the pinned action transfers and the enrollment roster.
- `Verify.ps1 -Root <dir> -InventoryJson <json>` / `-MembersJson <json>` — deterministic membership, path and SHA-256 proof of a downloaded artifact; it reads no network, token or receipt state, so it runs before anything from the verified set executes.
- `Toolchain.fsx` — credential-free FSI entry that prints the four verified toolchain values for `Update.ps1 -Verify`.
- `Typecheck.ps1 -SdkVersion <sdk>` — strict FCS typecheck of each enrolled component's `Build.fsx`, `Pin.fsx`, `tests/distribution/Run.fsx` and `commands/*.fsx` scripts, plus `Toolchain.fsx` and the Resolver `Smoke.fsx`.

Preparation runs, per component and in order, `Build.fsx`, `Pin.fsx` and then the
`tests/distribution/Run.fsx` package gate (reported as phase `tests` on failure). The gate only
reads the freshly built and pinned `dist`; it never builds or regenerates, and the workflow
carries no separate gate loop. After every candidate is prepared and before any candidate upload,
preparation runs `infrastructure/resolver/tests/distribution/Smoke.fsx` on the final
regenerated Resolver distribution, after confirming the candidate archive bytes equal the
distribution archive the smoke reads. The publisher job builds the producers and the Resolver and runs
`Check.ps1` and `Typecheck.ps1`. See [AGENTS.md](../../AGENTS.md) for validation policy.
