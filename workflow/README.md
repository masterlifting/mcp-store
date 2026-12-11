# Mcp.Workflow producer

`workflow/` owns the Workflow producer: the deterministic state machine, native
stdio MCP host, and Workflow distribution. Downstream harnesses own their
coordination and consumer pins. Project profiles and overlays live under
`<project-root>/.workflow/profiles`. Only the neutral `general` profile is
built in and it is the default. The launch catalog is hash-validated but is not
a profile definition source.

This breaks compatibility for records using the former built-in `software` or
`harness` profiles: those IDs must resolve to consumer-supplied definitions. A
file with one of those IDs is a complete project definition, not an overlay on
removed content, so omitted fields default to empty instead of inheriting the
former built-ins.

Inspection and enforcement stay separate. `task_get` and `task_status` read a
structurally valid record leniently, so a missing or drifted profile remains
visible for reconciliation. `task_ready` and `task_validate` resolve the profile
registry and report `PROFILE_DRIFT`; normal mutations require a registered
profile, a Draft contract absorbs a drifted profile, and a baselined task uses
the existing reconciliation, reclassification, or reopen rules before further
state changes. No migration or compatibility aliases are supplied.

Producer source and release inputs live in this component; `workflow/dist/`
contains generated distribution artifacts and consumer pins. Neither source
changes nor generated artifacts update a consumer's installed producer or pin.

## Persisted task state

`.tasks/<TASK-ID>/runtime.json` is the sole task-state authority. It uses a
strict task format with no format version field. A task file that does not
match the format fails with a `task schema is invalid` error that suggests
recreating the task. Workflow never migrates or rewrites the file outside
ordinary operations. Task files written by 4.x producers (they carry
`integrityReceipt`) are rejected this way, and 4.x producers cannot read tasks
written by 5.0.0; recreate such tasks.

Since 6.0.0 the sidecar has no `lifecycle` or `contractState` keys. A task is
complete while it has a terminal handoff and Draft while `contractFingerprint`
is empty; sidecars containing either removed key (all 5.x task files) are
rejected and the task must be recreated.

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

- A client without form elicitation gets a distinct
  unsupported-native-confirmation diagnostic before any prompt.
- Rejection, dismissal, cancellation, a malformed or error answer, end of input,
  or transport loss return the confirmation-rejected diagnostic.
- Every denial path persists nothing.

The confirmation is one SDK form elicitation. Only an `accept` with content
exactly `{"confirm": true}` approves; then the exact-binding and stale-state
revalidation applies and the atomic apply is not interrupted. Workflow sets no
timer; the client's own tool limit is independent. At end of input open forms
are denied and running calls finish without a response, so re-read the task
rather than retry.

User-required mutations run only through the host's exact-context
prepare/confirm/revalidate/apply seam, which is not model-callable. Do not forge
authority, edit task records directly, or infer permission to mutate user data.

### Trust model

The operator is trusted and agents are fallible but not adversarial. Native
confirmation and revision checks guard ordinary Workflow operations; they do not
detect or prevent direct edits of `runtime.json` outside Workflow, which file-tool
permissions of the harness are expected to keep out of normal agent behavior.

Producer installation does not migrate or delete task data, and a source change
does not update an installed producer or consumer pin. Before installing a
producer update, obtain operator authorization and inventory the actual task
data (including deployment copies) against the four-entry root contract. Stop on
unsupported, unreadable, or ambiguous entries and get an explicit disposition.
Preserve real data and immutable published artifacts.

## Operations

`task_get` returns the full task.

`task_status` returns a compact, lenient projection (`validation: notChecked`):
task ID, state and contract revisions, kind, profile, and counts by WorkItem
state (`pending`, `active`, `waiting`, `blocked`, `done`, `skipped`). It returns
no task prose, history, evidence, decisions, or tree.

`task_ready` requires strict registry-backed profile and contract validation. A
valid Draft task is accepted; a missing, unknown, or drifted profile is rejected.
Contract fingerprint drift matters only after the task is baselined (has a
recorded fingerprint); Draft has no recorded fingerprint. It returns `validation: valid`, task ID and revisions, and the
pending WorkItems in tree order with `startable` and typed blockers. Blocker
fields by type:

- `dependency`, `guard`, `question`, `trackingRequired`:
  `type`, `id`.
- `planApprovalRequired`: `type` only.
- `lifecycle`: `type`, `state`.
- `ancestorState`: `type`, `id` (ancestor WorkItem ID), `state`.
- `ancestorQuestion`: `type`, `id` (question ID), `ancestorId`.
- `denial`: `type` only; used when a start denial has no typed readiness
  blocker.

Every ancestor must already be Active; starting a WorkItem changes only that
WorkItem. Open ancestor questions also block it. Start each ancestor explicitly,
so its own dependencies and guards are checked at its start.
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
are validated, newly introduced lifecycle cycles and no-op changes are rejected, and removal is
limited to an unreferenced pending leaf without checklist rounds. Baselined
changes that weaken existing obligations need trusted User authority and fail
closed without it. Reopen
accepts only the singleton target `task` for completed tasks, is
Coordinator-authorized, preserves records, and does not change
`contractRevision`. Every reopen path (explicit reopen, profile-drift reopen,
and evidence invalidation that makes a complete task incomplete) archives the
current handoff once into `completionHistory`. Reopen is Coordinator-authorized
and asks no native confirmation.

Lifecycle cycle detection models each WorkItem's start before its finish,
parent start before child start, child finish before parent finish, and
dependency finish before dependent start. Create and topology edits reject
new cycles; existing graphs remain readable and pure dependency removal can
repair them incrementally, subject to the existing authority rules.

### Plan approval

An execution task starts no WorkItem until its plan is approved; `start` and
`task_ready` report `planApprovalRequired`. Research tasks are unchanged and
baseline on their first start. Planning (patches, guards, `track-changes`,
evidence, questions) stays available before approval. A baselined contract
counts as started work, so `track-changes` set up after approval needs `baseRef`.

`task_apply` command `approve-plan` takes optional `notApplicable` and `waive`
lists of `{guardId, reason}` entries. Each named guard must exist, be
applicable, appear once, have a nonblank reason, and allow that disposition by
its own policy (`explicitDecision:*` or `waivableBy:*`); invalid input fails
before any prompt.
It then asks one native User confirmation showing only
`Approve the execution plan for <TASK-ID>?`. Before invoking it, consumers must
display the full effective plan: contract, WorkItems, guards, exceptions with
reasons and effects, and profile-drift guard sync. Workflow does not verify what
was displayed. On approval one atomic write records a User
`userDecision` targeting `planApproval:<taskId>`, baselines a Draft contract,
and per exception adds a User `applicabilityDecision` or `waiverDecision` with
the same confirmation reference and the reason as rationale, and sets the
disposition; a User Decision meets any disposition
authority, including coordinator-level policies. A task is approved once; Coordinator
Decisions never count. Later changes follow the existing patch, disposition and
User-authority rules; the approval is a historical fact, not approval of every
later plan version.

A started research task that is reclassified to execution is already baselined:
further starts need `approve-plan`, which then does not re-baseline.

Accepting an externally edited contract shows only
`Accept the externally edited contract for <TASK-ID>?`; consumers must display
the drifted contract before invoking it. Other baselined confirmations show
only changed words (removed/added, with invisible differences escaped),
removed/added dependencies, or (for weakening reclassification) changed values,
reason, warning and added guards. Warnings remain visible.

Guard evidence scope: a task-target `evidenceRequired` guard counts task Evidence;
a WorkItem-target `evidenceRequired` guard counts the Evidence the WorkItem
references from its own completion. At `beforeStart` it also counts the references of
its completed (`done`) direct dependencies, so attach the required Evidence when
completing a prerequisite WorkItem that the guarded WorkItem depends on. A
`beforeStart` guard is checked only at `start`: later supersession does not stop
active work, but a WorkItem that returns to `pending` (`resume`, `reopen`) must
pass it again.

A task-target `evidenceRequired` guard with `independent: true` can never be
satisfied, because independence is proven against a WorkItem owner. Authoring
(`add-guard`, `addGuard`, profile guards) rejects it; coverage guards are
unaffected. A baselined guard cannot be removed. In a Draft, a guard that any
Decision references (a `guardDisposition:` target, or a `guard:` entry inside a
`reopenTask:` target) cannot be removed either, because Decisions are kept as
history; such a guard needs a disposition, or the task is recreated.

Operator procedures are in [Verification.md](docs/Verification.md), including
[native User confirmation](docs/Verification.md#native-user-confirmation-disposable-only).
Cleanup and archive behavior is summarized in [Cleaner.md](docs/Cleaner.md).
These documents are instructions, not execution evidence or authorization to
install or activate a producer.

## Review coverage

A task can bind review to the files it changes. Operator procedure:
[Verification.md](docs/Verification.md#review-coverage-disposable-only).

- `add-guard` and the `addGuard` contract patch accept an optional
  `requirement`: `evidenceRequired` (default) or `coverageRequired`. A coverage
  guard carries its mandate (an evidence-kind identifier) in `kind`, must apply at
  `beforeComplete`, and has a fixed `minimumCount` of 1. Its target is `task` or an
  existing `workItem:<id>`. The target, not a title, result, evidence reference or
  agent identity, declares a WorkItem a review WorkItem (see
  [Review WorkItems](#review-workitems)). Coverage scope stays task-wide per
  mandate. `producerRole` and `independent` apply to the recording producer and to
  the verdict producer.
- `task_apply` `track-changes` (`baseRef?`, `includes?`) captures the baseline
  once.
- Authoring, profile guard sync and targeted restoration reject newly introduced
  conflicts between applicable producer roles for a mandate. An applicable
  evidence guard of the governed kind also constrains its certified verdict.
  Omitted roles are unconstrained. Existing conflicts remain readable and are
  not repaired automatically; dispositions remain available under their policies.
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
  complete record; this is required for an empty inventory too), `clean`
  (complete and no blocker), `blockers` (`incomplete`, `findingsOpen`,
  `divergent`), `divergent` paths, `findingsOpen` Evidence IDs, paged `items`
  (`path`, `contentId`, `preexisting`, `state`, `findings`), `total`, `offset`,
  `limit` and `nextOffset`. It observes live and persists nothing. It is advisory:
  the gates below re-check at apply, using the same completeness predicate.
- A governed verdict Evidence record carries read-only `certifiedBindingId` and
  `certifiedSnapshotId` fields in `task_get` once it was certified (see
  [Certification](#certification)). They are not `add-evidence` input.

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
conversion never produces divergence. A path that Base-diff shows as deleted but
that is present in the working tree (an untracked recreation) is also divergent,
in its staged and committed forms, even when the path intersections above miss it.
Unchanged pre-existing paths are exempt, and so is any path outside the inventory's
inclusion boundary. Divergence is not part of `snapshotId`; it only blocks the
clean gate.

The exemption is an accepted risk: a pre-existing worktree file that is unchanged
from its captured identity is not reviewed, and that does not prove that the index
or `HEAD` state of the file stayed unchanged. There is no delivery-state model. The
trusted operator inspects how those files will be delivered.

**Freshness.** A receipt counts only when its record carries the live binding and
`snapshotId` and its producer is eligible under every current guard of the
mandate. The binding hashes the live contract content, the profile fingerprint,
the mandate, the baseline ID and the producer constraints of the mandate's
coverage guards. `snapshotId` hashes the baseline ID and the inventory, so any
inventory change (content or membership) invalidates all receipts, while a
commit that leaves content identical keeps them. Receipts are write-once per
item within one binding and snapshot. `record-coverage` marks its record complete
when every live item then has a current receipt. An empty inventory is certified
by exactly one empty `record-coverage` submission per binding and snapshot; a
second one fails with `COVERAGE_DUPLICATE_RECEIPT`, and an empty submission never
overwrites existing coverage. Without that current eligible complete record,
coverage is not complete even when no item remains.

**Independence.** `independent: true` and `producerRole` on a coverage guard
constrain the producers of both coverage records and verdicts. The independence
check compares the producer's asserted `producerId` with the effective owner
agent IDs of the task's WorkItems, except the exact targets of applicable coverage
guards for the same mandate (their children stay ordinary owners). An identity
that owns both a review WorkItem and an implementation WorkItem is therefore
excluded. All applicable guards of the mandate must accept the producer. The same
eligibility applies when a record is submitted, when a verdict is certified and
when either is used. Producer roles and IDs are asserted by the single trusted
operator; they are not authenticated.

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

### Review WorkItems

A `coverageRequired` guard on `workItem:<id>` at `beforeComplete` makes that
WorkItem a review WorkItem for the guard's mandate. Completing it with
`complete-work` requires, for every applicable guard targeting it:

- Discovery or better: current complete coverage for the mandate; and
- an attached certified, current, eligible verdict of the mandate (Clean), or an
  attached still-valid finding referenced by a current eligible record of the
  mandate (Discovery). If both are attached, Clean is the stronger gate. Empty,
  unrelated, stale or uncertified attachments never substitute, even when coverage
  is complete.

A missing, unrelated or uncertified attachment fails with
`COVERAGE_REVIEW_REQUIRED`; an attached stale verdict, or a finding that no
current record references, fails with `COVERAGE_STALE`. A historical Complete
receipt alone never satisfies a review WorkItem. A Discovery completion may remain
Done for remediation, while the finding still blocks Clean while it is valid. For
other WorkItems the existing gated-reference behavior applies, requiring current
eligible receipts and certified verdicts.

There is no implicit review mandate. Author an applicable coverage guard to
require governed review, including certification, freshness and any desired
producer independence. Without such a guard, review evidence is ordinary evidence
and those governed gates do not apply.

### Certification

A governed verdict is certified when `add-evidence` of the mandate's kind passes
its Clean gate and the producer is eligible: the producer writes the inseparable
`certifiedBindingId` and `certifiedSnapshotId` onto that Evidence record. There
is no public input for them. Ordinary Evidence
has none. A stamp matches the live coverage binding (contract, profile, mandate and
guard policy) and snapshot; divergence stays a gate-only condition. Governed
Evidence that is unstamped, or whose producer is no longer eligible, cannot satisfy
a governed requirement or guard. Fresh receipts at a later snapshot do not certify an
earlier semantic verdict: using a verdict (`verify`, `complete-work`, and
`complete-task` for any valid stamped Evidence) needs a stamp matching the live
binding and snapshot, otherwise `COVERAGE_STALE`.

### Checkpoints

Observation (before and after the decision, under the task lock, with one
atomic write) applies to the gated commands, `record-coverage`,
`resume`, and ordinary `complete-work` while tracking and an applicable coverage
guard exist, even without verdict references. It applies to nothing else; there is
no watcher or scheduled scan, and generic `start` and trusted-confirmation paths
are not observed. A rejected command persists nothing, so staleness found by it is
not recorded.

An accepted observed checkpoint on an open task also supersedes every valid
certified verdict whose binding or snapshot is no longer live, in the same write:
criteria that were Verified are reset to Pending when any certified verdict lapsed
(not only those citing it), review WorkItems completed on a lapsed verdict are
reopened, and readiness cascades normally. Old receipts, finding Evidence,
completion history and explicit finding resolutions are kept; an already
superseded stamp does not trigger a second reset. Explicitly superseding a
certified verdict through `supersede-evidence` likewise resets any criterion that
relied on it, even when it also cites other references. A content-identical commit
leaves certification and receipts current.

`task_ready` is a read-only projection of persisted state and does not observe.
Persisted staleness appears only after an accepted observed checkpoint (for example
recording fresh receipts), so re-read after one. The authoritative final readiness
checks use the live observation.

**Errors.** Messages start with a code:
`TRACKING_REQUIRED`, `TRACKING_NOT_REPOSITORY`, `TRACKING_AMBIGUOUS`,
`TRACKING_INVALID_INCLUDE`, `TRACKING_INVALID_BASE`, `TRACKING_BASE_REQUIRED`,
`TRACKING_BASE_IMMUTABLE`, `TRACKING_TOO_MANY_DIRTY` (200),
`TRACKING_TOO_MANY_ITEMS` (1000 items), `TRACKING_OUTPUT_TOO_LARGE`,
`TRACKING_GIT_UNAVAILABLE`, `TRACKING_GIT_FAILED`, `TRACKING_GIT_TIMEOUT`,
`COVERAGE_OBSERVER_UNAVAILABLE`, `COVERAGE_STALE`, `COVERAGE_INCOMPLETE`,
`COVERAGE_NO_GUARD`, `COVERAGE_REVIEW_REQUIRED`, `COVERAGE_MANDATE_REQUIRED`, `COVERAGE_PRODUCER_MISMATCH`,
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
- Stale receipts are only reported and ignored; there is no refresh command.
  Certified verdicts lapse only at accepted observed checkpoints, and `reopen`
  reopens a completed task when invalidation makes it incomplete.
- `task_ready` cannot show staleness that no accepted checkpoint has persisted.
- Only a single repository whose top level is the project root is supported;
  there is no rename pairing or non-Git mode.
- A coverage record proves that a producer submitted receipts for the observed
  content, not that the review was correct.
- Independence is judged between asserted identities of one trusted operator; it is
  not authentication and does not defend against a hostile producer.
- Unchanged pre-existing worktree content is exempt from divergence, and later
  index or `HEAD` changes to it are not detected.

## Checklists

A checklist records WorkItem-local criteria frozen before work starts, per
mandate. It is evidence of submitted results, not proof that the work is correct.
Operator procedure:
[Verification.md](docs/Verification.md#frozen-checklists-disposable-only).

- `add-guard` / `addGuard` accepts `requirement: "checklistRequired"` with the
  mandate in `kind`. It targets `workItem:<id>` at `beforeStart`; applicability
  is `always` or `explicitDecision:user`, and waiver is `notWaivable` or
  `waivableBy:user`. The target must be Pending when the guard is added.
  For Active work, block, resume, add the guard, register the checklist, then
  start again. Producer role and independence are not supported. An
  applicable guard without a registered round gives `task_ready` a `guard`
  blocker and denies `start` with a `CHECKLIST_REQUIRED` prefix.
- Register with `register-checklist
  {workItemId, mandate, criteria:[{id, text, files?}]}`. The task must be open
  and the WorkItem Pending. Supply 1–100 criteria, unique `C`-number IDs,
  nonblank text, and repository-relative safe paths; duplicates, rooted paths,
  `..`, `.git` segments and `:` are rejected. At most 32 distinct files are
  allowed per round. Registration does not observe Git.
- Criterion identity is per task and mandate: an existing ID keeps its text
  and files may only grow; later rounds must retain all earlier IDs. Retire a
  criterion with a `notApplicable` result. Identical re-registration of the
  latest round on that WorkItem is rejected. More rounds may follow
  wait/block then resume, or be registered on another Pending WorkItem.
- Record with `record-checklist-results
  {workItemId, mandate, producerRole?, producerId?, results:[{id, outcome,
  evidenceRefs?, reason?}]}`. The WorkItem must be Active, Waiting, Blocked
  or Done (re-verification) and have a current round. Each result ID must be unique and in that round.
  `passed` and `failed` need 1–16 valid Evidence refs; `notApplicable` needs a
  nonblank reason and no refs. Producer fields are asserted correlation only;
  eligibility is not enforced.
  Each call accepts at most 100 results; a task holds at most 50 rounds and a
  round at most 1000 results. On overflow, the latest result per criterion and
  older failed results with still-valid finding Evidence are retained in order;
  other results in that round are discarded. Earlier rounds are unchanged.
  If the retained results still exceed the limit, the call fails with
  `CHECKLIST_INVALID` and persists nothing.
- For scoped criteria, Workflow identifies declared files through the Git
  observer before and after recording and stamps their identities. The binding
  covers live contract content, profile fingerprint and mandate. A change
  between observations rejects the call with `CHECKLIST_STALE`; retry it.
- Evaluation uses the latest result for the same criterion definition within
  the same WorkItem and mandate, so a resumed successor round carries forward
  identical criteria; other WorkItems never share results. A changed file
  identity stales only criteria declaring that file. Binding changes stale
  results; passed refs must remain valid Evidence. Mandates do not share
  results. Failed results count as complete for discovery.
- `complete-work` requires a round for each applicable checklist guard and
  fresh current results for every criterion in each current round. It reports
  `CHECKLIST_REQUIRED`, `CHECKLIST_INCOMPLETE` or `CHECKLIST_STALE`, with
  missing and stale criterion IDs distinguished. `complete-task` re-checks the
  latest round per WorkItem and mandate the same way (earlier rounds are
  history); to recover, record fresh results on that round (allowed while the
  WorkItem is done and the task is open). It
  also reports `CHECKLIST_FINDINGS_OPEN` while a failed result's finding
  Evidence remains valid; use `supersede-evidence` to disposition it. Failed
  refs also count as open findings for coverage Clean gates. Superseding Evidence
  referenced by a latest-round `passed` result reopens a completed task and
  archives its handoff once; re-verify on the done WorkItem. `removeWorkItem`
  is refused when it has checklist rounds.
- `task_get` returns the task and, when it has rounds, a `checklistStatus`
  array with one entry per latest WorkItem/mandate round: `{workItemId,
  mandate, completeness, outcome, missing, stale}`. Completeness is `none`,
  `partial` or `complete`; outcome is `notAssessed`, `defects` or `noDefects`.
  Scoped criteria are identified once through Git and an observer error fails
  the read; unscoped rounds need no Git.
- Accepted limits: R1 tracks only declared files, so a newly relevant
  undeclared file invalidates nothing. R3 keeps criterion identity stable,
  allows files only to grow, retains earlier IDs of the mandate in later rounds
  and has no edit, withdrawal or round-withdrawal command. Results are stamped
  with the live identities at submission; Workflow cannot prove which bytes the
  producer read.

## MCP host

The eight tools are served over stdio by the official MCP SDK through the shared
[`infrastructure/mcp`](../infrastructure/mcp/README.md) adapter; schemas,
validation and payloads are unchanged. The runtime closure adds
`DiffPlex.dll`, `ModelContextProtocol.Core.dll` and
`Microsoft.Extensions.AI.Abstractions.dll`.
The protocol is pinned to `2025-11-25` because OpenCode prefers `2026-07-28`,
whose multi-round-trip elicitation is unqualified. Accepted SDK differences:
`initialize` always answers `2025-11-25`; capabilities are `tools.listChanged`
and `logging`; transport errors follow [`dotnet/README.md`](../dotnet/README.md);
the form has an SDK request id, `mode: "form"` and no `additionalProperties`
(extra content keys still deny). The host checks the call's cancellation token
after the answer and before the grant; a cancellation that arrives after that
check does not stop the approved apply.

## Build and distribution

The producer targets `net11.0`. Build, package gates and the no-automated-tests
rule are in the repository `AGENTS.md`; the manual smoke is in
[Verification.md](docs/Verification.md). The shared resolver
(`infrastructure/resolver/README.md`) installs, verifies and launches the archive
with `dotnet exec`, supplying the manifest-declared
`--profile-catalog <absolute path>` and
`--profile-catalog-sha256 <lowercase SHA-256>` arguments. Consumers use the
published immutable archive and verified pin, never producer source.
