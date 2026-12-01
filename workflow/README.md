# Mcp.Workflow producer

`workflow/` owns the Workflow producer: the deterministic state machine, native
stdio MCP host, and Workflow distribution. Downstream harnesses own their
coordination and consumer pins. Project profiles and overlays live under
`<project-root>/.workflow/profiles`.

Producer source and release inputs live in this component; `workflow/dist/`
contains generated distribution artifacts and consumer pins. Neither source
changes nor generated artifacts update a consumer's installed producer or pin.

## Persisted task state

`.tasks/<TASK-ID>/runtime.json` is the sole task-state authority. It uses a
strict task format with no format version field and carries an integrity
receipt. A task file that does not match the format fails with a
`task schema is invalid` error that suggests recreating the task; a missing or
invalid receipt fails with an integrity receipt error. Workflow never migrates or
rewrites the file.

The task root permits only four entries: a regular `runtime.json` file and
optional `docs/`, `scripts/`, and `temp/` directories. Their nested contents
are opaque to ordinary task operations.

- `scripts/` holds all task-authored script sources, including one-off sources.
- `docs/` holds durable supporting material and evidence, not authoritative
  contract.
- `temp/` is a disposable execution workspace for results.

Workflow does not run or classify scripts. `task_clean` removes temporary
content or moves a completed task directory to the archive; see
[Cleaner.md](docs/Cleaner.md). Creation rejects an occupied task root, including
one that holds only permitted entries. No persistent lock file is used.

Path resolution rejects reparse-point traversal and validates the root boundary.
Immediate root entries are checked for supported names and kinds; the runtime
sidecar must be a regular, non-reparse file. Windows classification uses
`File.GetAttributes`. Unix classification depends on the .NET 11 internal
`SystemNative_LStat` export and its normalized `FileStatus` layout, which is not
a stable application API. Windows is the qualified target; Unix filesystem
behavior is unqualified and not claimed verified.

Workflow coordinates participating processes with a task-specific named OS
mutex. Mutations validate the expected `stateRevision` before applying; stale or
rejected operations persist nothing. Sidecar writes use a same-directory
temporary file, flush it, then replace or move it into place. These mechanisms
do not protect against hostile external filesystem writers or authorize edits
outside Workflow operations.

### User authority

User-authority requirements fail closed: ordinary `add-decision` cannot
manufacture User authority. For `task_apply`, only a canonical User-authority
denial from the ordinary Coordinator path can start the client's native form
confirmation; routine Coordinator applies stay prompt-free. The confirmation is
not a tool argument and does not change the public tool schema.

- A client without the required protocol or form-elicitation capability gets a
  distinct unsupported-native-confirmation diagnostic before any wait.
- Rejection, malformed responses, timeout, or transport loss return the
  confirmation-rejected diagnostic.
- Every failure path persists nothing.

User-required mutations run only through the host's exact-context
prepare/confirm/revalidate/apply seam, which is not model-callable. Do not forge
authority, edit task records directly, or infer permission to mutate user data.

### Integrity receipt

A random 256-bit key is stored under the current account's
`LocalApplicationData/mcp-store/workflow/integrity.key`, outside task files.
Verifying with an existing key never creates directories or rotates or repairs
the key; only creating a new task may bootstrap a missing key.

Every task requires an `integrityReceipt` of `hmac-sha256:` plus 64 lowercase
hexadecimal characters. The HMAC-SHA256 frame binds platform, canonical project
root, requested task ID, and the complete deterministic receipt-excluded task
DTO. A missing, malformed, invalid, or wrong-destination receipt rejects every
task operation. Creation and continuation use the signed atomic writer;
continuation verifies the prior receipt and expected bytes before replacing it.

### Current threat model

The native operator confirmation path and the destination-bound HMAC receipt
provide approval guardrails and detection of unauthenticated persisted-byte
tampering. The HMAC authenticates bytes only while its key stays inaccessible; it
does not prove protected-UI provenance when a caller can access the key. Direct
file-tool permissions are a harness guardrail for normal agent behavior, not
producer enforcement. Shell, script, or MCP code running under the same OS
account may bypass those permissions and read the key, so there is no
forgery-protection guarantee against that actor. Excluding the key from
model-callable tools is a prerequisite for any stronger same-account claim.

Producer installation does not migrate or delete task data, and a source change
does not update an installed producer or consumer pin. Before installing a
producer update, obtain operator authorization and inventory the actual task
data (including deployment copies) against the four-entry root contract. Stop on
unsupported, unreadable, or ambiguous entries and get an explicit disposition.
Preserve real data and immutable published artifacts.

## Operations

`task_get` returns the full task.

`task_status` returns a compact, lenient projection (`validation: notChecked`):
task ID, state and contract revisions, kind, profile, lifecycle, contract state,
and counts by WorkItem state. It returns no task prose, history, evidence,
decisions, or tree.

`task_ready` requires strict registry-backed profile and contract validation. A
valid Draft task is accepted; a missing, unknown, or drifted profile is rejected
regardless of contract state. Contract fingerprint drift matters only after the
task is baselined. It returns `validation: valid`, task ID and revisions, and the
pending WorkItems in tree order with `startable` and typed blockers. Blocker
fields by type:

- `dependency`, `guard`, `question`, `trackingRequired`: `type`, `id`.
- `lifecycle`: `type`, `state`.
- `ancestorState`: `type`, `id` (ancestor WorkItem ID), `state`.
- `ancestorQuestion`: `type`, `id` (question ID), `ancestorId`.
- `denial`: `type` only; used when a start denial has no typed readiness
  blocker.

Ancestor eligibility adds no dependency or guard checks on ancestors.
Pagination defaults to offset 0 and limit 25, accepts limits 1–100, evaluates
eligibility only for the selected page, and shows at most 20 blockers per item
while reporting totals, truncation, and the next offset. A projection reads one
synchronized snapshot and does not persist, emit events, or reserve eligibility;
`task_apply` remains authoritative.

Evidence-kind identifiers are opaque, 1–64-character ASCII identifiers that
start with a lowercase letter and contain nonempty hyphen-separated segments of
lowercase letters and digits. They are compared exactly, with no trimming,
case-folding, or aliasing. Profiles own their evidence-kind vocabulary, such as
`build`, `test`, and `review`.

`task_apply` supports the closed work-item patch operations `addWorkItem`,
`updateWorkItem`, `removeWorkItem`, and `setDependencies`. IDs and references
are validated, dependency cycles and no-op changes are rejected, and removal is
limited to an unreferenced pending leaf. Baselined changes that weaken existing
obligations need trusted User authority and fail closed without it. Reopen
accepts only the singleton target `task` for completed tasks, is
Coordinator-authorized, preserves records, and does not change
`contractRevision`; aborted and nonterminal tasks cannot be reopened.

Operator procedures are in [Verification.md](docs/Verification.md), including
[integrity and native User confirmation](docs/Verification.md#integrity-and-native-user-confirmation-disposable-only).
Cleanup and archive authentication is summarized in [Cleaner.md](docs/Cleaner.md).
These documents are instructions, not execution evidence or authorization to
install or activate a producer.

## Review coverage

A task can bind review to the files it changes. Operator procedure:
[Verification.md](docs/Verification.md#review-coverage-disposable-only).

- `add-guard` and the `addGuard` contract patch accept an optional
  `requirement`: `evidenceRequired` (default) or `coverageRequired`. A coverage
  guard carries its mandate (an evidence-kind identifier) in `kind`, must target
  `task` at `beforeComplete`, and has a fixed `minimumCount` of 1. `producerRole`
  and `independent` apply to the recording producer.
- `task_apply` `track-changes` (`baseRef?`, `includes?`) captures the baseline
  once.
- `task_apply` `record-coverage` (`mandate`, `bindingId`, `snapshotId`, `receipts`,
  optional `producerRole`, `producerId`) records receipts
  `{item, contentId, disposition: reviewed|notApplicable, reason?, findings?}`.
  `bindingId` and `snapshotId` are copied from `task_coverage`; a mismatch with
  the live values fails with `COVERAGE_STALE` before any receipt is validated.
  `notApplicable` requires a `reason`; `reviewed` forbids one. `findings` must be
  valid Evidence IDs. A call takes at most 200 receipts and is all-or-nothing. An
  empty batch fails with `COVERAGE_EMPTY_BATCH` unless the live inventory is
  empty. Each `contentId` must equal the item's current `contentId`, and an item
  that already has a current receipt fails with `COVERAGE_DUPLICATE_RECEIPT`.
- Read-only `task_coverage` takes `projectRoot`, `taskId`, optional `mandate`
  (omit only when exactly one coverage mandate exists; it must name an applicable
  coverage guard), `view` (`remaining` default, or `all`), `offset` (default 0)
  and `limit` (1–100, default 25). It loads the task strictly like `task_ready`,
  so contract or profile drift and validation findings are errors. It returns
  `taskId`, `stateRevision`, `mandate`, `tracking` (`base`, `baseRef`,
  `dirtyCount`, `includes`), `baselineId`, `snapshotId`, `bindingId`, `counts`
  (`reviewed`, `notApplicable`, `remaining`, `stale`, `preexisting`,
  `preexistingUnchanged`), `complete` (no remaining item and a current eligible
  complete record), `clean` (complete and no blocker), `blockers` (`incomplete`,
  `findingsOpen`, `divergent`), `divergent` paths, `findingsOpen` Evidence IDs,
  paged `items` (`path`, `contentId`, `preexisting`, `state`, `findings`),
  `total`, `offset`, `limit` and `nextOffset`. It observes live and persists
  nothing. It is advisory: the gates below re-check at apply.

**Baseline.** `track-changes` runs against the project root, which must be the
Git top level; Workflow never runs `git init`. Without `baseRef`, Base is `HEAD`
(or the empty tree for an unborn `HEAD`). With `baseRef`, Base is
`merge-base <baseRef> HEAD`; the ref must resolve to a commit, and a leading `-`
or whitespace is rejected. A task whose work already started needs `baseRef`.
Paths with uncommitted changes at capture are stored as `Dirty` identities, at
most 200. Base and `Dirty` are write-once; later calls may only append `includes`
(at most 32 literal repository-relative paths or directories, with no `:`,
absolute, `..` or `.git` segment). A `.tasks` include must lie under this task's
`.tasks/<ID>/docs` or `.tasks/<ID>/scripts`; `runtime.json`, `temp`, any other
location under `.tasks` and any other task's directory fail with
`TRACKING_INVALID_INCLUDE` (the `.tasks` segment is compared case-insensitively).
Appending includes changes the baseline ID and so rebinds coverage. Includes
outside `.tasks` given with the first `track-changes` are also checked for
ignored files, which are recorded in `Dirty`. Files under the allowed
`.tasks/<ID>/docs` and `.tasks/<ID>/scripts` includes are never recorded in
`Dirty`, so they are always items that need review.

**Inventory.** Each observation compares the working tree with Base: committed,
staged, unstaged and untracked files, with `--no-renames` (a rename is a deletion
plus an addition). A file's identity is `<mode>:<object id>` or `absent`, hashed
without filters; symbolic links hash their target text and are never followed.
`.tasks/**` is excluded unless an include names a durable `docs` or `scripts`
path of this task; ignored files appear only when an include names them. Every
diff requests full object IDs (40 or 64 hexadecimal characters, never mixed in
one output). A `Dirty` path whose current identity equals its captured identity
is `preexistingUnchanged` and needs no receipt; a `Dirty` path whose current
identity differs from the captured one is always an item with `preexisting: true`,
including a restore to Base or a deletion. Items are sorted ordinally. Git calls
use a scrubbed `GIT_*` environment, no optional locks, no fsmonitor, a 30 s
timeout and bounded output (32 MiB).

**Divergence.** A path is divergent when its staged or committed delivery differs
from the working tree: it appears in both `diff --cached <Base>` and `diff`
(index against working tree), or in both `diff <Base> HEAD` and `diff HEAD`
(skipped for an unborn `HEAD`). Only path membership is compared, so line-ending
conversion never produces divergence. Unchanged pre-existing paths are exempt.
Divergence is not part of `snapshotId`; it only blocks the clean gate.

**Freshness.** A receipt counts only when its record carries the live binding and
`snapshotId` and its producer is eligible under every current guard of the
mandate. The binding hashes the live contract content, the profile fingerprint,
the mandate, the baseline ID and the producer constraints of the mandate's
coverage guards. `snapshotId` hashes the baseline ID and the inventory, so any
inventory change (content or membership) invalidates all receipts, while a
commit that leaves content identical keeps them. Receipts are write-once per
item within one binding and snapshot. `record-coverage` marks its record complete
when every live item then has a current receipt.

**Open findings.** The finding Evidence IDs referenced by any receipt of a
mandate stay open while their Evidence is valid; `supersede-evidence` is the
disposition.

**Gates.** `start` and `task_ready` block a pending WorkItem (`trackingRequired`
blocker) while an applicable coverage guard exists and no baseline was captured.
A mandate is governed when an applicable coverage guard names it; by convention
the mandate equals the review evidence kind. Two gate levels apply, and each runs
for every `task_apply` path against a live observation, persists nothing on
failure, and fails with `TRACKING_REQUIRED` when no baseline exists:
- Discovery: every live item has a current receipt from an eligible producer
  (`COVERAGE_INCOMPLETE`, or `COVERAGE_STALE` when older receipts exist).
- Clean: Discovery, no open finding (`COVERAGE_FINDINGS_OPEN`) and no divergent
  path (`COVERAGE_DIVERGENT`).

Clean applies to `add-evidence` of a governed kind, `verify` with a governed-kind
reference, `complete-work` with an attached governed-kind reference, and
`complete-task` for every governed mandate. `complete-work` that attaches only a
finding referenced by a receipt of a governed mandate needs Discovery for that
mandate. Freshness-dependent commands observe before and after the decision and
reject a changed snapshot with `COVERAGE_STALE`. A waived or not-applicable guard
imposes no coverage requirement.

**Errors.** Messages start with a code:
`TRACKING_REQUIRED`, `TRACKING_NOT_REPOSITORY`, `TRACKING_AMBIGUOUS`,
`TRACKING_INVALID_INCLUDE`, `TRACKING_INVALID_BASE`, `TRACKING_BASE_REQUIRED`,
`TRACKING_BASE_IMMUTABLE`, `TRACKING_TOO_MANY_DIRTY` (200),
`TRACKING_TOO_MANY_ITEMS` (1000 items), `TRACKING_OUTPUT_TOO_LARGE`,
`TRACKING_GIT_UNAVAILABLE`, `TRACKING_GIT_FAILED`, `TRACKING_GIT_TIMEOUT`,
`COVERAGE_OBSERVER_UNAVAILABLE`, `COVERAGE_STALE`, `COVERAGE_INCOMPLETE`,
`COVERAGE_NO_GUARD`, `COVERAGE_MANDATE_REQUIRED`, `COVERAGE_PRODUCER_MISMATCH`,
`COVERAGE_UNKNOWN_ITEM`, `COVERAGE_DUPLICATE_RECEIPT`, `COVERAGE_EMPTY_BATCH`,
`COVERAGE_REASON_REQUIRED`, `COVERAGE_INVALID_FINDING`, `COVERAGE_FINDINGS_OPEN`,
`COVERAGE_DIVERGENT` and `COVERAGE_TOO_MANY_RECEIPTS` (200). `TRACKING_AMBIGUOUS` covers
assume-unchanged, skip-worktree and unmerged index entries,
submodule changes, unsafe or link-crossing paths, and directories where a file is
expected; it fails closed instead of guessing.

**Limitations.**
- Git may run repository-configured clean filters while comparing the working
  tree; this residual is accepted under the same-account threat model above.
- Base is write-once; there is no rebaseline.
- A drifted or changed item is not superseded eagerly: stale receipts are only
  reported and ignored, and `reopen` remains the lifecycle path. There is no
  refresh command and no supersede cascade.
- Only a single repository whose top level is the project root is supported;
  there is no WorkItem-target coverage, rename pairing or non-Git mode.
- A coverage record proves that a producer submitted receipts for the observed
  content, not that the review was correct.

## Build and distribution

The producer targets `net11.0` and runs on the .NET 11 framework. Build with:

```text
dotnet build workflow/Workflow.fsproj -c Release
```

The producer has no automated behavioral test suite. The package gate
`dotnet fsi workflow/tests/distribution/Run.fsx` verifies the archive, manifest,
pin and bytes of the already built and pinned `dist` (it does not build).
Behavior is confirmed by a manual smoke of the extracted distribution (see
[Verification.md](docs/Verification.md)). Adding automated tests requires
explicit, specific approval.

The component-local release scripts build the framework-dependent archive and
consumer pin. The shared resolver owns installation, verification, and launch
(`infrastructure/resolver/README.md`); it validates the distribution manifest
and starts the entry DLL with `dotnet exec`, supplying the manifest-declared
`--profile-catalog <absolute path>` and
`--profile-catalog-sha256 <lowercase SHA-256>` arguments. Consumers must use the
published immutable archive and verified manifest/pin; they must not restore or
build producer source at runtime. See `workflow/release/` for release entry
points and `infrastructure/distribution/README.md` for the shared manifest
contract.
