# Mcp.Workflow producer

`workflow/` owns the deterministic Workflow state machine, native stdio MCP host,
and distribution. Consumers own coordination, profile content and pins.

## Profiles

The registry resolves in order: built-in neutral `general` (default), an optional
explicit runtime directory, then `<project-root>/.workflow/profiles/*.json`.
Both directories use the same strict JSON and ordinal file order. An existing ID
overlays its prior definition; a new ID introduces a definition. Duplicate IDs
within a layer, malformed files and invalid overlays reject resolution. A missing
local directory is optional; a configured runtime directory must exist.
Each profile file in either layer is limited to 256 KiB (262144 bytes).
Overlays retain absent sections, merge routing and structured policy under
existing validation, and replace supplied nonempty semantic guidance fields.

`profile_list` takes `projectRoot` and returns compact effective summaries.
`profile_get` additionally takes `profile` and returns the selected effective
policy, capability envelope and semantic guidance. Both use the same resolver
as strict task operations and do not mutate task state.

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
ordinary operations. Unknown fields and unsupported values fail closed.

A task is complete while it has a terminal handoff and Draft while its
`contractFingerprint` is empty. The optional `changeTracking` array holds one
entry per repository that `establish-change-baseline` assigned (see
[Change tracking](#change-tracking)); its strict shape, unique names and the
16-entry bound are validated whenever a task is read. A task without an
assigned repository has no such field. Before changing producer versions, finish and archive tasks
that would be incompatible with the selected producer. Workflow does not
migrate task records or restore previous revisions during a producer rollback.

Workflow 17.2.0 rejects incompatible 13.x task records, 14.0.0 task records
that contain change tracking, and 15.0.0 task records whose reviewed
change-tracking entries lack `snapshot`, without migration. Before activating
17.2.0, complete or archive every such active task with the producer version
that created it.

The task root permits only five entries: a regular `runtime.json` file and
optional `docs/`, `scripts/`, `temp/`, and `.src/` directories. Their nested contents
are opaque to ordinary task operations.

- `scripts/` holds all task-authored script sources, including one-off sources.
- `docs/` holds durable supporting material and evidence, not authoritative
  contract.
- `temp/` is a disposable execution workspace for results.
- `.src/` holds the task's repository clones, removed by `task_clean`.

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
rejected operations persist nothing. A successful apply with no final events
returns the unchanged task without incrementing `stateRevision` or writing the
sidecar; an apply with events persists the result and increments `stateRevision`
once. Sidecar writes use a same-directory
temporary file, flush it, then replace or move it into place. These mechanisms
do not protect against hostile external filesystem writers or authorize edits
outside Workflow operations.

### User authority

User-authority requirements fail closed: ordinary `add-decision` cannot
manufacture User authority. For `task_apply`, only a canonical User-authority
denial from the ordinary Coordinator path can start the client's native form
confirmation; routine Coordinator applies stay prompt-free. The confirmation is
not a tool argument and no argument grants authority. The only related
argument is the optional `previewFingerprint`, which merely selects the prompt
text of a command that still needs a new User decision (see
[Confirmation preview](#confirmation-preview)).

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

### Confirmation preview

`task_preview {projectRoot, taskId, expectedStateRevision, command}` takes the
`task_apply` command schema and is read-only: it never prompts, creates a
Decision, persists or changes a revision, and persists no preview. It prepares
the command through the same profile resolution, task read and User-authority
classification as `task_apply` and returns `taskId`, `stateRevision` and
`requiresUserAuthority`. For a command that needs no User authority that is all
(`false`). For a User-authority command it adds `operation`, `decisionKind`,
`target`, `facts` and `previewFingerprint`. An invalid, stale or
otherwise denied command fails exactly as `task_apply` would, without a prompt.

The authority set includes `approve-plan`; baselined weakening
`apply-contract-patch`; `reconcile-contract-drift` with `acceptExternalContract`;
baselined weakening `reclassify-task`; and `mark-not-applicable` or
`waive-guard` where the guard requires User authority.

Facts and fallback prompts use the canonical command produced by the same
validation `task_apply` runs: contract
patches carry trimmed identifiers and text and sorted dependencies, plan
exception and reclassification reasons are trimmed, and a padded criterion or
WorkItem identifier resolves its target. A padded `setObjective` therefore
previews the trimmed stored objective, a padded criterion identifier shows the
verified-to-pending effect, and dependencies appear sorted. A command that fails
validation fails the preview exactly as it fails `task_apply`. The
`previewFingerprint` binds the command exactly as submitted, so a
differently padded but equivalent command has its own fingerprint.

For User-authority operations, `facts` is structured Coordinator input, not a
ready-to-display prompt or a privacy guarantee about inspectable results. It
includes exact values independently of comparison. For objective, scope,
non-goals, acceptance text and WorkItem title replacements, `comparison.status`
is `unchanged`, `compared` with ordered `removed`/`added` runs, or
`notCompared` with `lengthBudgetExceeded` when the combined UTF-16 length exceeds
2048. Unexpected alignment or reconstruction fails the preview. Conditional
`literals` entries give paths and escaped representations of string facts with
invisible distinctions, including plan and external-contract facts.

The consumer presents the complete proposed value or affected target, a concise
advisory explanation and material effects before apply in either prompt mode.
Show invisible distinctions visibly; do not paste raw comparison/JSON or routine
old values into chat or the fallback. Escape rules for fallback text and
`literals` (literal entries use single-line escapes):
Backslash, line feed and every control, format, separator, private-use,
unassigned, unpaired-surrogate, non-space whitespace or default-ignorable
character is escaped (`\\`, `\n` followed by a cosmetic line break inside
multi-line value blocks, `\uXXXX`, or `\UXXXXXXXX` for a non-printing
supplementary-plane scalar; printable ones such as emoji stay literal). The
default-ignorable set beyond the format category is U+034F, the Hangul and
Khmer fillers, the Mongolian and variation selectors U+180B–U+180F and
U+FE00–U+FE0F, U+3164, U+FFA0 and the supplementary variation selectors
U+E0100–U+E01EF, so a change made only of such a character is visible. Other
combining marks stay literal and render with their base character. A space stays
literal only between two other characters, so leading, trailing and repeated
spaces are visible. Values are not truncated. Facts include:

- `approve-plan`: the effective contract (objective, scope, non-goals,
  acceptance criteria), the WorkItem tree with titles, states and
  dependencies, every effective guard including profile-synced ones with
  origin, policies and disposition, and the named exceptions grouped as not
  applicable and waived, each with guard, reason and disposition.
- `acceptExternalContract`: the current contract text and the recorded
  fingerprint, with `priorTextAvailable: false`.
- Patches, dependency changes, reclassification and guard dispositions: exact
  values and effects as applicable. A reclassification includes what makes it a weakening: the required
  capabilities of the current and the new profile and the capabilities removed
  and added (a kind change is shown as such; a current profile missing from the
  registry is stated and counts as weakening), the existing guards that stay in
  force, and each newly materialized guard with its origin, applicability,
  waiver policy and disposition, or an empty list.

`previewFingerprint` is a SHA-256 hex digest computed statelessly and never
stored. It covers the prepared command, operation, decision kind and target;
task identity, `stateRevision`, `contractRevision`, contract fingerprint and the
serialized stored and effective task; the effective profile context (identifier,
fingerprint and origin of every profile); the guard additions of a
reclassification. The normalized project root is included. Advisory prose,
facts presentation and proof of display are not bound. `task_preview` and
`task_apply` share the calculation.

`task_apply` accepts an optional `previewFingerprint` (64 lowercase hexadecimal
characters). It is read only by the trusted User-authority path; without it,
an ordinary command stays prompt-free, `approve-plan` and
`reconcile-contract-drift` with `acceptExternalContract` use a compact
action/task prompt, and other User-authority commands use an operation-specific
fallback.

- Absent: other User-authority commands use an operation-specific fallback
  followed by `Approve this change?`; `approve-plan` and
  `acceptExternalContract` use their compact action/task prompt. The consumer
  must present the proposal, explanation and material effects before apply.
- Present: the call goes straight to the trusted preparation and never applies
  as an ordinary command first. If the command no longer needs a new User
  decision (for example a profile edit after the preview made a
  reclassification non-weakening) or fails for another reason, the call fails
  with that diagnostic, before any prompt, and persists nothing; a fingerprint
  never turns into an unprompted apply.
- Present and equal to the fingerprint of the request `task_apply` prepared: the
  native prompt names only the action and the task, for example
  `Approve the removal of work item W2 for GHI-2?`, with no diff or explanation.
- Present but different (for example, state, profile or command changed):
  the call fails with `INVALID_TRANSITION` asking for a fresh preview, before any
  prompt, and persists nothing.

Workflow cannot verify what was displayed. A fingerprint does not authorize the
operation or prove presentation; only native acceptance approves, followed by
exact revalidation and atomic apply.

### Trust model

The operator is trusted and agents are fallible but not adversarial. Native
confirmation and revision checks guard ordinary Workflow operations; they do not
detect or prevent direct edits of `runtime.json` outside Workflow, which file-tool
permissions of the harness are expected to keep out of normal agent behavior.

Producer installation does not migrate or delete task data, and a source change
does not update an installed producer or consumer pin. Before installing a
producer update, obtain operator authorization and inventory the actual task
data (including deployment copies) against the task root contract in
[Persisted task state](#persisted-task-state). Stop on unsupported, unreadable,
or ambiguous entries and get an explicit disposition.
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

- `dependency`, `guard`, `question`:
  `type`, `id`.
- `suspension`: `type`, `id` (blocking report ID).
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
closed without it. Reopen applies only to a completed task. The singleton
target `task` reopens its lifecycle; `acceptance:<AC-id>`, `workItem:<W-id>`
and `guard:<G-id>` targets are accepted only when they invalidate at least one
completion requirement. Reopen is Coordinator-authorized, preserves records,
and does not change `contractRevision` or ask native confirmation. Every reopen
path (explicit reopen, profile-drift reopen and evidence invalidation that makes
a complete task incomplete) archives the current handoff once into `completionHistory`.

Lifecycle cycle detection models each WorkItem's start before its finish,
parent start before child start, child finish before parent finish, and
dependency finish before dependent start. Create and topology edits reject
new cycles; existing graphs remain readable and pure dependency removal can
repair them incrementally, subject to the existing authority rules.

### Plan approval

An execution task starts no WorkItem until its plan is approved; `start` and
`task_ready` report `planApprovalRequired`. Research tasks baseline on their
first start. Planning (patches, guards, evidence, questions)
stays available before approval.

`task_apply` command `approve-plan` takes optional `notApplicable` and `waive`
lists of `{guardId, reason}` entries. Each named guard must exist, be
applicable, appear once, have a nonblank reason, and allow that disposition by
its own policy (`explicitDecision:*` or `waivableBy:*`); invalid input fails
before any prompt.
It then asks one native User confirmation showing only
`Approve the execution plan for <TASK-ID>?`. Before invoking it, consumers must
display the full effective plan: contract, WorkItems, guards, exceptions with
reasons and effects, and profile-drift guard sync. `task_preview` returns facts
for that presentation ([Confirmation preview](#confirmation-preview)). Workflow does not
verify what was displayed. On approval one atomic write records a User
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

Weakening patches, reclassification and guard dispositions without a
`previewFingerprint` use operation-specific fallback text with escaped
distinctions and warnings. Plan approval and external-contract acceptance use
compact action/task prompts. A matching fingerprint selects a compact prompt for
every User-authority confirmation; consumers present details before apply.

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
(`add-guard`, `addGuard`, profile guards) rejects it. A baselined guard cannot be removed. In a Draft, a guard that any
Decision references (a `guardDisposition:` target, or a `guard:` entry inside a
`reopenTask:` target) cannot be removed either, because Decisions are kept as
history; such a guard needs a disposition, or the task is recreated.

Operator procedures are in [Verification.md](docs/Verification.md), including
[native User confirmation](docs/Verification.md#native-user-confirmation-disposable-only).
Cleanup and archive behavior is summarized in [Cleaner.md](docs/Cleaner.md).
These documents are instructions, not execution evidence or authorization to
install or activate a producer.

## Review evidence

Review Evidence is ordinary Evidence: it is added, verified, superseded and
attached like any other Evidence. Evidence guards constrain it through the
stated `kind`, `minimumCount`, `producerRole` and `independent` fields. The
separate [change tracking](#change-tracking) inventory records reviewed Git
identities; it does not certify Evidence, and its
[completion coverage](#change-tracking) can block guarded completion.
For inventory replies, review scopes are `review`, `guardian`, `validator`, and
evidence kinds ending in `-review`.

`independent: true` on a WorkItem-target evidence guard requires at least
`minimumCount` distinct valid matching Evidence records, each with a concrete
`producerId` different from the guarded WorkItem's concrete effective owner
`AgentId`. Producer identities are asserted by the single trusted operator;
they are not authenticated. A task-target guard cannot require independence,
because it has no owner identity to differ from.

## Checklists

A checklist records WorkItem-local criteria frozen before work starts, per
mandate. It is evidence of submitted results, not proof that the work is correct.
Criterion files are paths in the project root, never in a task clone.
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
  Evidence remains valid; use `supersede-evidence` to disposition it. Superseding Evidence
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

**Errors.** Declared paths are identified against the project root, which must be
the Git top level; otherwise the call fails with `CHECKLIST_NOT_REPOSITORY`, and
with `CHECKLIST_GIT_UNAVAILABLE` when `git` is not found on an absolute `PATH`
entry. A failed or timed-out Git call reports `CHECKLIST_GIT_FAILED` or
`CHECKLIST_GIT_TIMEOUT`, oversized output reports `CHECKLIST_OUTPUT_TOO_LARGE`,
and a path that is unsafe, non-repository-relative, link-crossing, a directory
where a file is expected or an unreadable reparse point fails with
`CHECKLIST_AMBIGUOUS`; the check fails closed instead of guessing. A command that
needs identities without an observation reports `CHECKLIST_OBSERVER_UNAVAILABLE`.
A `.tasks` file is accepted only under this task's `.tasks/<ID>/docs` or
`.tasks/<ID>/scripts`; any other `.tasks` location fails with
`CHECKLIST_INVALID_INCLUDE`.

**Limitations.** Only one repository whose top level is the project root is
supported; there is no non-Git mode. Identities hash the working-tree bytes with
Git filters disabled, so they describe the bytes Workflow read.

## Change tracking

Change tracking gives a task its own clone of each repository it modifies and
gives a reviewer an incremental inventory of the Git changes in each clone. Git
remains the source of the inventory: Workflow persists only the facts Git cannot
express, namely each repository assignment with its baseline and the latest
identity a reviewer recorded per evidence-kind scope and path. Review coverage
gates guarded completion but proves nothing about code correctness; identities
are caller-asserted. It exposes the `task_changes` tool, which never changes
Task Runtime state or revision but materializes immutable snapshot objects and a
local custom ref in the assigned clone, the `task_inspect` and `task_review`
tools, and the `task_apply` command `establish-change-baseline`. Operator procedure:
[Verification.md](docs/Verification.md#change-tracking-disposable-only).

- `establish-change-baseline {repository, baseBranch?}` assigns one
  repository to an open task. `repository` is a remote HTTPS, SSH, or scp-form URL of 1–2048
  characters. The scp form is `[user@]host:path`: the optional nonempty user
  contains no colon, slash, backslash or `@`; the host has at least two ASCII
  letters, digits, dots or hyphens; and the nonempty path does not start with
  `:` or contain `@` or `::`. The value contains no `://`, whitespace or
  control characters. Workflow clones it in full into
  `.tasks/<ID>/.src/<name>/`, where `<name>` is the last URL segment
  without `.git`, and creates the branch `task/<lower-case ID>` from
  `origin/<baseBranch>`, or from `origin/HEAD` without `baseBranch`. That
  commit is the stored `base`. The checkout the request came from is never read
  or changed. Git runs non-interactively (`GIT_TERMINAL_PROMPT=0`), so a private
  remote needs a configured credential helper. The URL is persisted and
  returned, so an HTTPS URL with user information or any URL with a
  password fails with `CHANGES_INVALID`. The clone has a 10-minute
  deadline and does not clone submodules. `baseBranch` is a literal branch name
  of 1–256 characters without whitespace, control characters or a leading `-`;
  one that is not a branch of the remote fails with `CHANGES_INVALID_BASE_REF`.
  The persisted `changeTracking` entry holds `name`, `url`, `branch`, the
  `baseline` (`base`, `baseBranch`) and `reviewed`; the clone path
  is derived from the task and the name and is never persisted. Each `reviewed`
  entry holds `scope`, `path`, `contentId` and `snapshot`, the lowercase tree
  object id (40 or 64 hex characters) of the snapshot that was reviewed. The
  task schema is strict: a task record whose reviewed entries lack `snapshot`
  fails validation, and Workflow does not migrate existing task records.
- A task tracks at most 16 repositories (`CHANGES_LIMIT`). A different URL with
  a name already assigned, compared without letter case, fails with
  `CHANGES_BASELINE_EXISTS` before any clone.
  Repeating the request for an assigned URL changes nothing; the same URL with
  different `baseBranch` fails with `CHANGES_BASELINE_EXISTS`, and
  an assigned clone that is missing fails with `CHANGES_BASELINE_REQUIRED`
  naming its path. There is no baseline reset. An unassigned entry at the clone
  path is left over from an interrupted allocation and is deleted before the
  clone; a link at `.src` fails closed, so neither the clone nor
  that cleanup can reach outside the task. `task_preview` checks the request
  without cloning or deleting anything.
- `.tasks` runtime state is never part of the inventory.
- `task_changes {projectRoot, taskId, repository, scope, view?, offset?, limit?}`
  never changes Task Runtime state or `stateRevision`. `repository` is the assigned name (1–255 characters); an unknown
  name fails with `CHANGES_BASELINE_REQUIRED`. `scope` is an evidence-kind
  identifier such as `review`. `view` is `remaining` (default) or `all`. Paging
  defaults to offset 0 and limit 25 with limits 1–100. It returns `repository`
  (`name`, `url`, `branch`, `path`), `baseline` (`base`, `baseBranch`),
  `snapshot`, `counts` (`total`, `reviewed`, `new`, `changed`, `removed`,
  `remaining`, `divergent`, `excluded`), `inventoryFingerprint`, up to 50
  `excluded` names, `items`, `total`, `offset`, `limit` and `nextOffset`,
  together with `stateRevision`. Each repository has its own inventory, review
  state and fingerprint.
- `snapshot` is the Git ref `refs/workflow/review/<tree object id>` in the
  assigned clone. It names an immutable tree: the `baseline.base` tree with
  every inventory path replaced by its observed working-tree mode and content,
  and deleted paths removed. Excluded paths (secret-like, ignored, runtime
  state) keep their `baseline.base` content, and excluded working-tree content
  is never read or stored. Review the exact observed content with native Git,
  for example `git diff <baseline.base> <snapshot>`, unaffected by later edits.
  The same content yields the same ref; a ref that names different content is
  never overwritten and fails with `CHANGES_AMBIGUOUS`. The capture stores blobs
  and tree objects (the root and each changed subtree) and creates the ref in
  the clone's object database and
  ref store, using a temporary index file inside the clone's Git directory that
  is deleted afterwards; it never changes the clone's own index, working tree,
  branches or remotes, creates no commit and publishes nothing. The ref is
  outside `refs/heads` and `refs/tags`, so branch and tag pushes do not carry
  it. Only `task_changes` captures a snapshot; `task_review`,
  `reviewInventory` and completion coverage do not.
- Each item carries `reviewBase`, the Git ref to diff that path against: the
  `baseline.base` commit while the requested scope has no recorded entry for the
  path, otherwise `refs/workflow/review/<tree id>` of the snapshot stored with the
  scope's entry for that path. With native Git, `git diff <reviewBase> <snapshot>
  -- <path>` shows exactly what changed since the scope last reviewed the path,
  for a full round and for a partial one, because each path keeps its own base.
  Deletions diff correctly because a snapshot tree holds a deleted path as a
  missing entry. Scopes and repositories do not share bases. Removed records carry no `reviewBase`.
  A `reviewBase` ref names an object in the assigned clone only, so the diff is
  available until archival or cleanup deletes the clone.
- `task_inspect {projectRoot, taskId, repository, scope, snapshot, path, reviewBase, contentId}`
  lets assigned reviewers inspect one path from a snapshot without changing task
  state or capturing a snapshot. It validates `reviewBase` against the persisted
  review base and `contentId` against the immutable snapshot tree entry.
  Success returns `{ok: true, inspection: {taskId, repository, scope, snapshot,
  path, reviewBase, contentId, patch}}`. The patch is strict UTF-8 text, capped
  at 64 KiB without truncation. Errors use the standard structured error
  envelope: stale identity returns `CHANGES_STALE`, unsafe paths
  `CHANGES_INVALID`, non-regular entries or non-UTF-8 diff output
  `CHANGES_AMBIGUOUS`, and oversized output `CHANGES_OUTPUT_TOO_LARGE`.
  A Git-classified binary path returns Git's textual binary summary as the
  patch without its content; binary content is a coverage limitation.
- The inventory is the union of paths that differ from the base in the working
  tree, the index, the commits between base and `HEAD`, the working tree against
  the index and the working tree against `HEAD`, plus untracked non-ignored
  files. Git ignore rules remove matching paths even when tracked, using
  repository `.gitignore` files, `.git/info/exclude`, and `core.excludesFile`.
  Renames are reported as a deletion and an
  addition. It holds at most 1000 paths (`CHANGES_INVENTORY_TOO_LARGE`). Each
  item has `path`, `contentId` (the working-tree identity), `indexId` (the
  staged identity, `absent` when the index holds no entry), `reviewBase`, `state`,
  `divergent` and `changes` (any of
  `committed`, `staged`, `unstaged`). Identities are `<mode>:<object id>` or
  `absent`; `HEAD` identities are used internally (a path with neither an index
  nor a `HEAD` entry is untracked for `divergent`) and covered by the
  fingerprint, but are not listed.
- A path's `state` per scope is `reviewed` when its exact current working-tree
  identity is the latest one recorded for that scope, `changed` when a different
  identity is the latest recorded, and `new` when none was. Exactly one identity
  is kept per scope and path: recording a new one replaces the old one, so
  restoring older reviewed content reports `changed` and needs a new review.
  A recorded path that no longer appears is `removed` and is listed only in the
  `all` view until a later successful `task_review` prunes it. Scopes do not
  share review state.
- `task_review {projectRoot, taskId, expectedStateRevision, repository, scope, snapshot, items:[{path, contentId}]}`
  is a mutation with the same `expectedStateRevision` compare-and-swap as
  `task_apply`; `task_apply` has no review command and rejects `record-review`
  as an unsupported command type. It needs an open
  task and an assigned repository name (`CHANGES_BASELINE_REQUIRED`) and changes
  only that repository's review state. `repository` has 1–255 characters and
  `scope` is an evidence-kind identifier of at most 64 characters. `snapshot` is the full
  `refs/workflow/review/<tree id>` ref that `task_changes` returned for the
  contents reviewed; a value of any other shape fails with `CHANGES_INVALID`
  before Git runs. Supply 1–200 items with unique paths;
  each must be in the current inventory (`CHANGES_UNKNOWN_PATH`) with exactly
  the live `contentId` (`CHANGES_STALE`; list again). The snapshot must also
  exist in the clone as a ref that points directly at a tree with that id, and
  its tree must hold, for every submitted path, exactly the submitted
  `contentId` (a missing entry matches `absent` only); otherwise the call
  fails closed with `CHANGES_STALE`, with no state change. Verification uses
  native `git ls-tree` with the same strict mode, blob and object id parsing as
  the other listings, rejects a submodule entry, and reports Git failures and
  oversized output with the existing `CHANGES_GIT_*` and
  `CHANGES_OUTPUT_TOO_LARGE` codes. Verification follows the unknown-path,
  live-identity and `CHANGES_NOOP` checks and precedes the second observation.
  It records the identity of
  the working tree only, together with the snapshot's tree id for each fresh
  entry. Entries not updated keep their stored snapshot. A call whose items
  are all already the latest identity fails with `CHANGES_NOOP` and changes no
  snapshot. A successful call also drops the stored entries,
  in every scope, of paths absent from the current inventory, so history cannot
  accumulate. Each repository retains at most 2000 active scope and path
  identities (`CHANGES_LIMIT`); an inventory of up to 1000 paths can fill that
  bound with two scopes, and a third scope that reviews the full inventory is
  refused.
- A successful `task_review` returns only
  `{ok: true, review: {taskId, stateRevision, contractRevision, repository, scope, submitted, coverage}}`.
  `stateRevision` and `contractRevision` are the persisted revisions, so
  consecutive submissions need no `task_status` between them. `submitted` is the
  accepted item count. `coverage` has `total`, `reviewed`, `new`, `changed`,
  `removed` and `remaining` for the submitted repository and scope only, with the
  same count semantics as `task_changes`; the response carries no task state,
  sibling scopes, sibling evidence or other repositories. Use `task_changes` to
  page the inventory and `task_status` to read the current revision after a
  conflict. The fresh observation follows persistence and is point-in-time, not
  a cross-call snapshot. If it fails, the registration still succeeds and
  `coverage` contains `error` (`code`, `message`) instead. Caller cancellation
  stops only this observation; the persisted review stays recorded. Errors use the
  standard error envelope and the existing codes.
- After `add-evidence` with a review scope, a task with assigned repositories
  receives `reviewInventory` next to `task`. Its `repositories` array has one
  entry per assigned repository with `repository` and `scopes`, an ordinally
  sorted array of distinct applicable guard review kinds (excluding waived and
  not-applicable guards) and the command's scope. Each scope entry has `scope`,
  `total`, `reviewed`, `new`, `changed`, `removed` and `remaining`, using the same
  count semantics as `task_changes`. The fresh observation follows persistence;
  if it fails, the apply still succeeds and `reviewInventory` contains `error`
  (`code`, `message`) instead. Caller cancellation stops only this observation;
  the persisted command stays applied. Without an assigned repository it is
  omitted.
- Completion coverage applies when a repository is assigned: `complete-work` checks
  applicable WorkItem-target `beforeComplete` review-scope guards for that
  WorkItem, and `complete-task` checks applicable task-target `beforeComplete`
  review-scope guards. Review scopes are `review`, `guardian`, `validator` and
  kinds ending in `-review`; waived and not-applicable guards are skipped. Every
  assigned repository is observed, and each scope must have the current identity
  recorded for every inventory path of every repository. New or changed paths
  block with `CHANGES_UNREVIEWED`, listing at most 20 `repository:scope:path`
  items in ordinal order and a count of any remaining items. Record a review with `task_review` for
  each repository and scope or waive the guard. Removed paths and divergence
  alone never block, although a divergent path that is new or changed does. A
  racing repository edit fails with `CHANGES_STALE`; an unavailable or missing
  observation of any repository fails closed. Without an assigned repository
  completion behavior is unchanged and changes are not observed.
  `add-evidence` is never blocked by coverage.
- Delivery readiness. `remaining` lists every path that is not `reviewed`
  **or** is `divergent`, so a reviewed path stays listed while `divergent` is
  true. Review and `divergent` describe the working tree and the index; they do
  not describe a commit that has not been made. Completion coverage does not
  certify delivery readiness: an empty `remaining` view (`counts.remaining` of
  0) means that every inventory path has its current
  working-tree identity reviewed and, for tracked paths, equal to the staged
  identity. Any change to an index or `HEAD` identity changes
  `inventoryFingerprint` even when the working tree and the relation flags do
  not, so a consumer that paged or reviewed before the change restarts at
  offset 0.
- `divergent` is a property of the current repository state alone and does not
  depend on attribution. For a path with an index entry or a `HEAD` entry
  (a tracked path) it is `true` exactly when `indexId` differs from `contentId`:
  the index, which a commit records, does not hold the working-tree bytes. That
  includes an unstaged-only edit (the index still holds the `HEAD` bytes), a
  staged revision followed by a different working-tree edit, an unstaged
  deletion, and a path removed from the index but still present on disk. It is
  `false` when the two are equal, including a staged deletion whose file is
  gone. The relation flags (`changes`) do not decide it. An untracked path has
  no index entry and no `HEAD` entry (`indexId` is `absent`); it is never
  `divergent`, because there is no index entry to disagree with, and a commit of
  the index does not include it. A consumer recognises that state from `indexId`
  being `absent` while `contentId` is not, and must stage the path before it
  counts as a deliverable. A path that matches an ignore rule is never listed,
  tracked or not; a deliverable that matches one must be un-ignored first.
- Final delivery sequence. Reviewing the working tree is not a statement about
  the revision that is delivered. A consumer that delivers Git content uses
  this sequence in each clone, which reuses only `task_changes`, `task_review`
  and Git:
  1. Make every intended deliverable tracked: stage the files, and for an
     untracked path stage it explicitly (`indexId` is `absent` until then). A
     path that is not staged is not part of the next commit.
  2. Review the working tree and record each `contentId` with `task_review`.
  3. Refresh with `task_changes` (view `remaining`). A `divergent` path means the
     index differs from the working tree: stage the reviewed bytes and refresh
     again. Unstaging a tracked path does not clear it (an unstaged edit is
     still `divergent`). Continue only when `counts.remaining` is 0, or when
     every remaining path is either deliberately not a deliverable or a reviewed
     intended deliverable covered by the narrow conversion or mode exception
     under Limitations (verified and reported explicitly in step 4).
  4. Commit the index, then verify the actual committed change set and each
     deliverable against what was reviewed (the recorded list alone is not
     sufficient):
     - Enumerate every path changed between the repository's verified baseline
       commit (`baseline.base`) and `HEAD`, for example `git diff --name-status
       <base> HEAD` (with rename/copy detection as needed). Every changed path
       must be one of the reviewed deliverables whose committed identity matches
       below (or the documented conversion or mode exception), or an explicitly
       reconciled path. Any additional path — a staged path that was not in the
       reviewed list, a hook-added change, or a path recorded in `excluded` that
       was never reviewed — must be reconciled under the task contract
       (restore/amend or review and record it) before acceptance.
     - For each deliverable, the `HEAD` object (`git ls-tree HEAD -- <path>`)
       must equal the reviewed `contentId` (`<mode>:<object id>`). A reviewed
       deletion has `contentId` `absent`, so its correct committed result is
       also absent from `HEAD` and matches; an unexpected absence for a reviewed
       present file is a mismatch. On any unexpected mismatch, restore or amend
       and review again; never accept it on the strength of the earlier
       working-tree review. A reviewed intended deliverable that mismatches only
       because of the documented conversion or mode limitation is not accepted
       silently and does not become a zero-remaining delivery: confirm the
       actual committed change/object and record the explicit delivery decision
       and limitation as described under Limitations.
  Workflow performs none of steps 1, 3 (the decision) or 4; they are Git
  operations by the consumer, and steps 2 to 3 are the only part Workflow
  reports. Publishing the task branch from the clone (push, pull request) is a
  consumer Git operation under the consumer's own approval rules.
- Secret-like paths are detected by name only and the rule is deliberately
  conservative, so it can exclude unrelated names: a directory segment of
  `.ssh`, `.gnupg`, `.aws`, `.kube`, `.azure`, `secret(s)` or `credential(s)`; a
  file name equal to `.env`, `.envrc`, `.netrc`, `.npmrc`, `.pypirc`, `.pgpass`,
  `token(s)` and a few browser-store names; a name starting with `.env.`,
  `.env_`, `id_rsa`, `id_ed25519`, `credential`, `secret`, `.token` and similar;
  ending in `.env`, `.pem`, `.key`, `.p12`, `.pfx`, `.jks`, `.kdbx`, `.session`,
  `.token`, `.secret`, `_token`, `-secret` and similar; or containing
  `credential`, `private-key` or `sessionstore`. Because matching is by prefix,
  suffix and substring, names such as `secretary.ts` or `keyboard.key` are
  excluded too; the list above is a summary, and `ChangePaths.secretLike` is the
  rule. Content is never scanned. A matching discovered path is never read,
  hashed or recorded and appears by name in `excluded`; a persisted path that
  matches is rejected. Tracked secret-like names are taken from the index before Git
  inspects any working-tree content and are excluded from the working-tree diffs
  and status by pathspec. A tracked secret-like file that changed only in the
  working tree is therefore not reported, and the name appears in `excluded` only
  when the index, a commit or an untracked listing reports it. More tracked
  secret-like paths than fit one command line fail with `CHANGES_AMBIGUOUS`.
- A submodule (gitlink) change, an unmerged or intent-to-add entry, a link
  (symbolic link or junction) as a discovered file, a directory
  where a file is expected, an unsafe path or a path that is not valid UTF-8
  fails closed with `CHANGES_AMBIGUOUS`. Any assume-unchanged or skip-worktree
  index entry anywhere in the repository (including a sparse checkout) does too,
  because it can hide a change from Git; it is checked before discovery. A
  clone path that is not a Git top level reports `CHANGES_NOT_REPOSITORY`; the
  other Git failures, including a failed clone, report
  `CHANGES_GIT_UNAVAILABLE`, `CHANGES_GIT_FAILED`, `CHANGES_GIT_TIMEOUT`
  (observations have a 90-second deadline) and `CHANGES_OUTPUT_TOO_LARGE`.
  `CHANGES_INVALID_BASE_REF`, `CHANGES_INVALID`,
  `CHANGES_LIMIT` and `CHANGES_OBSERVER_UNAVAILABLE` complete the
  set. A rejected call leaves Task Runtime state unchanged and publishes no
  snapshot ref, though a failed `task_changes` capture can leave unreferenced
  blob and tree objects in the clone's object database; a failed clone can leave an unassigned
  directory, which the next request for that name deletes.

**Cost.** Each `task_changes` call, and each of the two observations of a
`task_review` call, reruns Git over the whole clone, and guarded completion
observes every assigned repository: about
`10 + 3 * ceil(N/200)` Git processes for N inventory paths (the index and `HEAD`
listings add `2 * ceil(N/200)`). A `task_changes` call also captures the
snapshot with about 5 further Git processes, plus one when the ref is newly
created; the hash batches that identify the contents also store them. A
successful `task_review` call that passes the earlier checks adds snapshot
verification: one ref resolution, one object-type check and `ceil(M/200)`
`ls-tree` processes for M submitted paths. A review round over N paths takes
`2 + ceil(N/100) + ceil(N/200)` consumer tool calls. A `task_review` response
is bounded and does not grow with the retained identities. Each successful
`task_review` call performs one additional Git observation of the submitted
repository, and each eligible `add-evidence` reply one per reported repository;
the counts-only `reviewInventory` member scales with the number of repositories
and review scopes, not inventory paths. Measured figures are in the verification record.

**Limitations.** Only tasks that assign a repository use Git; an ordinary or
read-only task, including one outside a repository, allocates nothing. A full
clone costs the network transfer and disk space of the whole repository.
Archival deletes clones with uncommitted or unpublished work, so publish what
must survive first; the deletion boundary is in [Cleaner.md](docs/Cleaner.md).
A consumer points `TEMP`, `TMP` and `TMPDIR` at the task's `temp` directory,
because files outside it are never deleted. Identities hash working-tree
bytes with Git filters disabled, so they describe the bytes Workflow read; the
Git commands that decide which paths changed still run under the repository's
own configuration, so repository-configured clean filters and attributes remain
part of the trusted repository-config model (only `core.fsmonitor`, external
diff and textconv are neutralised). `task_changes` reads the task under its lock
and observes Git afterwards, so it is a point-in-time view with no cross-page
snapshot: restart at offset 0 when `inventoryFingerprint` or `stateRevision`
changes. The fingerprint covers paths, working-tree, index and `HEAD`
identities, relation flags and excluded names for the whole inventory.
`task_review` observes the whole repository before and after deciding and
fails with `CHANGES_STALE` if the observed state of any submitted path (working
tree, index, `HEAD` or relations) differs between the two observations; edits to
other paths, and any edit made after the second observation, cannot be excluded.
Recorded identities are asserted by the caller and do not prove which bytes a
reviewer read. A tool-name grant authenticates neither the caller nor a task,
repository or scope assignment: `task_review` accepts any valid task id, assigned
repository name and evidence-kind scope, and does not evaluate caller role
strings. `task_inspect` is scoped by task identity, repository, scope, snapshot
and path, but has no per-Assignment caller binding. Its trust model relies on
coordinator Assignment scoping and non-adversarial agents. Because `contentId`
hashes the raw working-tree bytes with filters
disabled and reports regular files with the filesystem executable mode, while
the index holds the bytes after Git's own conversion and Git's own mode, a
converted or mode-differing path reports `indexId` different from `contentId`
even right after it is staged, and is therefore `divergent`. That includes a
clean filter, `text`/`eol` attributes, `core.autocrlf`, and a mode difference
(such as a tracked `100755` file on Windows reporting `100644` for the working
tree): the signal over-reports and never hides a mismatch, and the final
delivery sequence's committed-content comparison fails for the same reason. Such
a path cannot be cleared through Workflow. It is the sole narrow exception to
the final delivery sequence's zero-remaining and matching-identity requirements:
the path stays in `remaining`, and its committed identity is expected to differ
from the raw `contentId`. Concrete consumer action: do not change repository or
global Git settings to try to clear `remaining` and do not re-review to try to
clear the mismatch. When a reviewed intended deliverable remains there for this
documented conversion or mode reason, the consumer independently inspects the
actual staged and committed change (for example `git diff --cached -- <path>`,
`git diff <base> HEAD -- <path>`, and `git show HEAD:<path>`), confirms the
converted bytes or mode are intended, and records the limitation and that
verification in the task report and its delivery decision. The consumer reports
the limitation explicitly instead of claiming a zero count or a matching
identity; any other unresolved path, unexpected diff or unexpected mismatch
still blocks delivery.

## Shared backlog

`report` and `backlog_review` (native `workflow_report` and
`workflow_backlog_review`) maintain one project-wide backlog at
`<projectRoot>/.tasks/backlog.json`. The file is strictly
`{"reports":[...],"reviews":[...]}`. Reports are immutable and reviews are
append-only; a review never modifies a report. A missing file initializes as
empty. Malformed or nonconforming content, any text that is not exactly the
canonical serialization the producer writes (reordered keys, other whitespace or
newlines, a trailing newline, a BOM), a directory, or a
reparse point fails closed with `PERSISTENCE_FAILURE` and is never overwritten.
The path resolves through the same path-safety and Windows directory-boundary
checks as task sidecars, and each write is an atomic replace under a per-file
lock, so concurrent calls serialize and receive distinct ids. On Windows the final
replace retries up to five attempts in total, with 25, 50, 100 and 200 ms pauses,
for transient sharing violations, lock violations and unable-to-remove-replaced
failures, holding the lock and the staged temp file throughout; exhaustion or any
other failure returns `PERSISTENCE_FAILURE` and leaves the existing file unchanged.

- `report {projectRoot, taskId?, component, expected, observed, evidence[],
  occurredAt?, blocking, workaround?}` appends report `R<n>`. `component` is a
  single line of at most 200 characters; `expected`, `observed` and
  `workaround` have at most 4000; `evidence` has 1 to 50 entries of at most
  2000. `occurredAt` is an ISO-8601 UTC timestamp ending in `Z` and defaults to
  the server UTC time. `blocking` is required and explicit. The result carries
  `report` and `taskSuspension`.
- `backlog_review {projectRoot, reportIds[], duplicateOf?, relatedReportIds?,
  classification, rootCause, currentlyRelevant, relevanceFinding, evidence[],
  priority, dependencies?, proposals?}` appends review `V<n>`. Every listed
  report id must exist, and the three id lists must be disjoint and
  duplicate-free. `classification` is `systemic` or `isolatedAgentMistake`;
  `priority` is `low`, `medium`, `high` or `critical`. Each proposal is
  provider-neutral: `action` `create` (no `workItemRef`) or `update` (requires
  `workItemRef`), plus `title` and `summary`; at most 20. Workflow records
  proposals and creates no work item.

### Blocking suspension

A blocking report whose `taskId` names an open task takes the backlog lock and
then the task lock and persists a suspension (`reportId`, `reason`,
`suspendedAt`) with a state-revision increment. An existing suspension is
preserved (`alreadySuspended`). A non-blocking report, a report without
`taskId`, and a task that is complete, archived, missing or unreadable are
record-only; `taskSuspension` is `notSuspended` with `reason` `nonBlocking`,
`noTask`, `taskComplete`, `taskArchived`, `taskMissing` or `taskUnavailable`.
The report is recorded even when the suspension cannot be persisted. Suspension
reads the task without the profile registry, so an unresolvable profile does not
prevent suspending a readable open task.

Report persistence and task suspension are separate writes. An interruption
(process exit, host termination) between them can leave a durable blocking
report with no suspension and no tool response; Workflow does not recover this
automatically. Before continuing, check the backlog report and `task_status` for
the task: when the report is present and the task is not suspended, treat the
task as blocked by that report and do not retry the `report` call blindly, since
a retry appends another report.

A suspended task is not ready: `task_status` and `task_ready` show a
`suspension` object (`reportId`, `reason`, `suspendedAt`), and each pending
WorkItem in `task_ready` whose start is denied reports a `suspension` blocker
with the blocking report id. It refuses every other mutating command with
`INVALID_TRANSITION` naming `resume-task` and the blocking report id, on
`task_apply`, `task_preview` and the trusted path alike. Only
`resume-task {resolution}` lifts it: `resolution` is a non-empty single line
stating how the blocking report was resolved. The preview `facts` (`resumeTask`:
`blockingReport`, `suspensionReason`, `resolution`) and the native confirmation
name the blocking report `R<n>`. Approval is a trusted User decision (see
[User authority](#user-authority)) attesting that report is resolved; it
records the decision `attested blocking report R<n> resolved: <resolution>` for
target `other:resume:<taskId>:R<n>` and clears the suspension in the same
transition. Rejection or cancellation persists nothing, and a tool argument
never grants it.

## MCP host

The fifteen tools are served over stdio by the official MCP SDK through the shared
[`infrastructure/mcp`](../infrastructure/mcp/README.md) adapter. `protocol/Mcp.fs` owns the tool catalog and request schemas;
[release/Config.json](release/Config.json) owns the runtime inventory.
The protocol is pinned to `2025-11-25` because OpenCode prefers `2026-07-28`,
whose multi-round-trip elicitation is unqualified. Current host behavior:
`initialize` always answers `2025-11-25`; capabilities are `tools.listChanged`
and `logging`; transport errors follow [`dotnet/README.md`](../dotnet/README.md);
the form has an SDK request id, `mode: "form"` and no `additionalProperties`
(extra content keys still deny). The host checks the call's cancellation token
after the answer and before the grant; a cancellation that arrives after that
check does not stop the approved apply.

## Build and distribution

The producer uses the repository toolchain. Build, package gates and the no-automated-tests
rule are in [AGENTS.md](../AGENTS.md); the manual smoke is in
[Verification.md](docs/Verification.md). The shared resolver
(`infrastructure/resolver/README.md`) installs, verifies and launches the archive
with `dotnet exec <entry-dll> --profiles-directory <absolute-directory>`.
The Resolver input is `profilesDirectory`, an existing absolute directory.
Direct standalone execution may omit the flag. Consumers use the published
immutable archive and verified pin, never producer source.
