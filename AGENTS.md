# Repository Guidance

## Owned MCP producers

- `dotnet/` owns the deterministic .NET build/test/details MCP producer (`Mcp.Dotnet`).
- `workflow/` owns the deterministic workflow/task-state MCP producer (`Mcp.Workflow`).
- `vm/` owns the virtual-machine MCP producer (`Mcp.Vm`).
- `telegram/` owns the Telegram MCP package (`telegram-mcp`). Telegram-only changes do not run the .NET release or Unix qualification workflows (`paths-ignore: ['telegram/**']`); that exclusion is not a Telegram CI.

`infrastructure/resolver/` owns the Resolver, which is also a release participant (`resolver`) but a CLI release artifact rather than an MCP producer: its manifest uses the `dotnet-cli` launch kind, which is part of the closed launch-kind set in a manifest contract that carries no format version, and the Resolver refuses a `dotnet-cli` manifest as an MCP launch target. Release containers keep asset-level no-clobber; they are not GitHub-immutable releases.

The official GitHub MCP is an external dependency and is not produced or installed by this repository.

## Boundaries

- Producer code, package metadata, manifests, release tooling, package gates, and producer documentation live here.
- Consumer agents, orchestration, capability selection, launchers, and installed runtime layouts do not live here.
- Dotnet and Workflow expose only their current product identities and persisted schemas; no migration or compatibility aliases.
- Consumers own their integrations and take consumer pins from verified published release metadata. Local producer `dist/consumer-pins.json` outputs are not published identities.

Keep declarative files aligned with current implementation and contracts. Remove obsolete instructions, version histories and superseded examples; use Git history for historical context. Give each contract one canonical owner and link to it instead of duplicating it. Preserve current guarantees and limitations.

## Validation

- Format check: run `dotnet tool restore`, then `dotnet fantomas --check .` from the repository root. It checks every F# source with the Fantomas version pinned in `.config/dotnet-tools.json` and the style in `.editorconfig`. The Dotnet MCP `analyze` format check uses the same pinned Fantomas and `.editorconfig`, but checks only its target: the F# sources of a project, or one `.fs` or `.fsx` file.
- The repository carries no automated behavioral test suite. Approved behavioral checks are the packaged Resolver smoke (`infrastructure/resolver/tests/distribution/Smoke.fsx`, automated in release preparation) and the manual Dotnet script-analysis regression (`dotnet/tests/script/Run.fsx`). Do not add automated tests, test projects, test frameworks or test-only CI phases without explicit, specific approval for each addition.
- Release builds: build `dotnet/Dotnet.fsproj`, `workflow/Workflow.fsproj`, `vm/Vm.fsproj`, and `infrastructure/resolver/Resolver.fsproj` in Release.
- For each component directory (`dotnet`, `workflow`, `vm`, `infrastructure/resolver`), run these commands in order from the repository root, replacing `<component>` with that directory: `dotnet fsi <component>/release/Build.fsx`, `dotnet fsi <component>/release/Pin.fsx`, then `dotnet fsi <component>/tests/distribution/Run.fsx`.
- The package gates only read the freshly built and pinned `dist` (build and pin first; gates never build or regenerate). Release preparation runs build, pin and gate in order per component; they verify archive, manifest, pin and byte contracts and are not behavioral suites.
- Release tooling: `pwsh infrastructure/release/Check.ps1 -Components '["dotnet","workflow","vm","resolver"]'` and `pwsh infrastructure/release/Typecheck.ps1`.
- Manual smoke: extract each MCP distribution and start it through the Resolver contract by hand; this is not automated.
- Dotnet script-analysis regression: after the Release build of `dotnet/Dotnet.fsproj`, run `dotnet fsi dotnet/tests/script/Run.fsx` from the repository root. It is manual and is not part of CI or the package gates.
- Telegram: lint and format checks only (see below).

## Telegram package

- Requires Python 3.10+ and uses `uv` (`telegram/pyproject.toml`, `telegram/uv.lock`).
- From `telegram/`, run `uv sync`.
- Checks: `uv run black --check .`, `uv run flake8 .`, and `uv run pre-commit run --all-files`.
- The package has no automated tests; do not add any without explicit, specific approval.

## Security

- Never read, print, commit, or transmit `.env`, Telegram session files, tokens, credentials, or private keys. Use `.env.example` and dummy values for local validation.
- The Telegram HTTP endpoint is unauthenticated; bind it to localhost unless an explicit security decision authorizes otherwise.
- Workflow rejects task records that do not match the strict current format without migration or rewrite. Ordinary `add-decision` cannot manufacture User authority; trusted native confirmation remains a separate host-only path. Existing installed task state is not migrated by source changes.
