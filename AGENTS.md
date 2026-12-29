# Repository guidance

## Ownership and contracts

This repository owns the producers in [README.md](README.md), the Resolver,
shared distribution contracts, packaging, publication and their documentation.
The official GitHub MCP is external. Consumer agents, orchestration, capability
selection, launchers and installed runtime layouts belong to consumers.

Read the applicable canonical contract before changing its surface:

- [Distribution and consumer boundary](docs/Distribution.md): ownership and integration.
- [Release requirements](docs/release/Requirements.md): publication and qualification.
- [Distribution wire contracts](infrastructure/distribution/README.md): manifests and pins.
- [Resolver](infrastructure/resolver/README.md): installation, verification and launch.
- Producer behavior: [Dotnet](dotnet/README.md), [Workflow](workflow/README.md),
  [Vm](vm/README.md), [Telegram](telegram/README.md).
- [Script analyzer](infrastructure/scripts/README.md): F# script roles and validation.

Keep each rule with its owner; reference it elsewhere instead of restating it.
Keep declarative files aligned with implementation. Remove obsolete instructions,
version histories and superseded examples; use Git history for historical context.
Reuse existing rules and mechanisms. Justify additional validation, exceptions,
compatibility paths and abstractions against actual requirements, the applicable
trust model and credible operating scenarios. Preserve current guarantees and
limitations. Dotnet and Workflow expose only current product identities and
schemas, without migrations or compatibility aliases.

## Validation

During development, run the applicable checks below for the changed surfaces.
For full .NET release qualification, cover all enrolled participants, following the canonical
[roster](infrastructure/release/Participants.json) and
[verification requirements](docs/release/Requirements.md#8-verification-gates-and-support-boundaries).

- F# formatting, from the repository root: `dotnet tool restore`, then
  `dotnet fantomas --check .`. The Dotnet MCP format analysis uses the same
  pinned Fantomas and `.editorconfig`, but checks only the requested project or file.
- Release builds: build `dotnet/Dotnet.fsproj`, `workflow/Workflow.fsproj`,
  `vm/Vm.fsproj`, `infrastructure/resolver/Resolver.fsproj` and
  `infrastructure/release/Release.fsproj` in Release.
- Package qualification, from the root, for each participant directory
  (`dotnet`, `workflow`, `vm`, `infrastructure/resolver`): run
  `dotnet fsi <component>/release/Build.fsx`, then
  `dotnet fsi <component>/release/Pin.fsx`, then
  `dotnet fsi <component>/tests/distribution/Run.fsx`.
- Release tooling: `pwsh infrastructure/release/Check.ps1 -Components '["dotnet","workflow","vm","resolver"]'`
  and `pwsh infrastructure/release/Typecheck.ps1`.
- Behavioral checks: the existing packaged Resolver smoke
  (`infrastructure/resolver/tests/distribution/Smoke.fsx`, after packing and pinning),
  manual MCP smoke through the Resolver, and the manual Dotnet script-analysis
  regression (`dotnet fsi dotnet/tests/script/Run.fsx` after its Release build).
  Workflow manual verification is documented [here](workflow/docs/Verification.md).

There is no general automated behavioral suite. Do not add automated tests,
test projects, test frameworks or test-only CI phases without explicit, specific
approval for each addition. Report unperformed checks as unverified.

## Telegram package

Requires Python 3.10+ and uses `uv` with the package's `pyproject.toml` and
`uv.lock`. From `telegram/`, run `uv sync`, then
`uv run black --check .`, `uv run flake8 .` and
`uv run pre-commit run --all-files`. The .NET release and Unix workflows do
not qualify Telegram-only changes; see the release trigger contract.

## Security

- Never read, print, commit or transmit `.env`, Telegram session files, tokens,
  credentials or private keys. Use `.env.example` and dummy values for local validation.
- The Telegram HTTP endpoint is unauthenticated; bind it to localhost unless
  an explicit security decision authorizes otherwise.
- Preserve Workflow's [User authority boundary](workflow/README.md#user-authority).
  Source changes do not migrate existing installed task state.
