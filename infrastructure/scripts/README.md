# `infrastructure/scripts` analyzer

Lightweight compiled SDK-FCS analyzer for the repository's discovered `.fsx` surface. Enforces role, closure, and
graph contracts without evaluating scripts.

## CLI

```
Validation <command> [--repo-root <path>]
```

| Command | Behavior |
| --- | --- |
| `validate` | Run every check (default when no command is supplied). |
| `inventory` | Print the discovered scripts and their declared roles. |
| `graph` | Print each script, its role, and its declared `#load` edges. |
| `typecheck` | FCS typecheck reusable and test-helper roots without package references in their load closures. |

Flags:

- `-r | --repo-root <path>`: explicit repository root. When omitted, the
  analyzer anchors the default root at `AppContext.BaseDirectory` and walks
  upward until a sibling `infrastructure/`, `dotnet/`, `workflow/`, or `vm/` is
  found, so resolution is independent of the caller's current working
  directory.

Exit codes:

- `0`: the requested check passed.
- `2`: usage error (unknown command, missing flag value, or more than one
  positional command).
- `3`: parse error during `inventory`/`graph`/`typecheck`.
- `4`: typecheck failure.
- `5`: validate pass found a contract violation.

## SDK-FCS, no evaluation

The analyzer talks to `FSharp.Compiler.Service` (FCS) only through its
public surface:

- `FSharpChecker.ParseFile` for parse diagnostics.
- `FSharpChecker.TokenizeLine` with carried-in lex state for `#load`
  directive discovery.
- `FSharpChecker.GetProjectOptionsFromScript` for the transitive `#load`
  closure, populated by FCS itself.
- `FSharpChecker.ParseAndCheckProject` for the typecheck pass on reusable
  and test-helper roots.

No private field is mutated and no script is evaluated; eligible reusable roots are
typechecked standalone with framework reference assemblies drawn from the
local SDK ref pack
(`<dotnet>/packs/Microsoft.NETCore.App.Ref/<ver>/ref/net11.0/`). The SDK
root is discovered from the analyzer's own assembly location, so no
`ProgramFiles` path, package id, or environment variable is hard-coded.
Static scanning accepts only exact-pinned `#r "nuget: PackageId, version"`
references in owned scripts; other `#r` forms and all `#I` directives are
rejected. Both directives remain forbidden in transitively loaded project `.fs`
files. The analyzer never resolves packages. `#load` targets are rejected when any path
component is a reparse point.

## Role header authority

Every owned `.fsx` script declares its role on the first physical line of
the file:

```fsharp
// role: <one of the five exact values>
```

The five exact values recognized by the analyzer:

- `reusable module/helper`
- `entrypoint/command`
- `test helper`
- `test entrypoint`
- `release/build entrypoint`

The analyzer walks every line through the FCS tokenizer so `// role:` text
inside an F# string is not promoted to a declaration. A UTF-8 BOM at the
very start of the file is ignored when locating it, and line 0 (the first
physical line, after the BOM strip) is the canonical header — blank
lines are not skipped. Any additional `// role:` declaration anywhere in
the file — same value (duplicate) or a different value (conflict) —
fails the role contract, as does a missing first-line header or an
unrecognized value.

## Discovery

Discovery walks five roots by default:

- the repository root itself,
- `infrastructure/`,
- `dotnet/`,
- `workflow/`,
- `vm/`.

Within each root, `*.fsx` files are enumerated recursively. The repository-root
walk also reaches other subdirectories unless excluded. The directories `bin`,
`obj`, `dist`, `.git`, and `.tasks` are excluded at every depth. `.tasks`
is platform-owned Task Runtime state (see `.gitignore` and `AGENTS.md`);
it is not an owned producer surface and the analyzer keeps no central
script inventory, so a non-owned platform surface is excluded by
directory name rather than whitelisted. Files are deduplicated by
absolute path so a file reachable through more than one root is
inventoried exactly once.

`#load` targets must be script-relative. Rooted or fully-qualified paths
fail with `ROOTED_LOAD_PATH` before any resolution or typechecking, even
when the resolved path happens to land inside the repository; the
classifier is syntax-based so every host rejects the same Windows
forms:

- absolute `/foo` and drive-relative `\foo`
- Windows drive-relative `C:foo`, drive-rooted `C:\foo` and `C:/foo`
- UNC `\\server\share` and device `\\.\foo`

`./foo`, `../foo`, and `nested/foo` are script-relative and remain
allowed; `../foo` cross-directory paths are allowed as long as they stay
contained. Targets that resolve outside the repository root fail the
`DIRECTORY_ESCAPE` check; targets that do not exist on disk fail the
`MISSING_LOAD_TARGET` check. Reparse-point discovery roots, entries, and
load-target components fail with `SYMLINK_REPARSE` and are not followed.
Indented file-scope `#load` directives are supported; module-body `#load`
forms fail with `UNSUPPORTED_LOAD_FORM` because FSI does not load them.

## Validation lanes

The analyzer keeps static, typecheck, and integration concerns separate:

- **Static lane** (no FCS evaluation): role-header parsing, cycle
  detection over the sorted load graph, missing-dependency and
  reusable-closure checks. `inventory` and `graph` subcommands exercise
  this lane.
- **Typecheck lane** (FCS no-evaluation `ParseAndCheckProject`):
  reusable and test-helper roots whose own source and `#load` closure contain
  no package reference. Roots with a package reference in the closure are
  skipped; `infrastructure/release/Typecheck.ps1` owns their typechecking.
  The `typecheck` subcommand exercises this lane.
- **Integration lane** (downstream): out of scope for this project.

The `validate` subcommand composes every static check followed by the
typecheck lane. `validate` and `typecheck` print each skipped root in sorted
order with the reason and the owner of its typechecking.

## Verification

The analyzer has no automated regression suite. Verify a change by building
`infrastructure/scripts/Validation.fsproj` in Release and running the `validate`
subcommand over the repository. Adding automated tests requires explicit,
specific approval.

## Inventory

There is no authoritative file inventory maintained by this project. The
analyzer's `inventory` subcommand is the live source of truth at any
given commit.
