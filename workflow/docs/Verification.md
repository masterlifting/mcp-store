# Workflow manual verification

These are operator instructions, not producer execution evidence. Use only a
disposable project root and candidate build. Do not use an active consumer
runtime, production task root, release output, or live credentials.

The native-confirmation qualification below is a separate operator gate. It does
not authorize installation, cutover, or activation. Existing task records and
installed runtimes remain untouched. See [the trust model](../README.md#trust-model).

## Isolated setup and recovery

Choose absolute paths for the repository, disposable root, candidate output,
and backups, keeping disposable data separate from real account data. Before
writing, identify the actual runtime/configuration paths and task-data paths
involved. Back up the disposable root's `.tasks` and
`.workflow` data using your protected backup procedure, with backups outside
the root and candidate directory. Do not copy `.env`, credentials, sessions,
or unrelated secrets; handle any necessary secret separately with your
approved protected-secret procedure. Preserve the backup unchanged. If a
verification fails, stop the candidate and restore only the identified
disposable task/config data from backup after confirming it has no intervening
changes; do not blindly overwrite changed data. Remove only the candidate
directory you created when rolling back. Never remove or overwrite a
pre-existing installation.

Build from the repository into an isolated candidate directory; do not invoke
release scripts. Direct standalone execution may omit the explicit
`--profiles-directory <existing absolute directory>` flag. Local profiles go
under the disposable project's `.workflow/profiles`; `general` is the default.

```powershell
$repo = 'D:\repos\private\mcp-store'
$root = 'D:\workflow-check\project'
$candidate = 'D:\workflow-check\candidate'
New-Item -ItemType Directory -Force $root,$candidate | Out-Null
Push-Location $repo
dotnet build workflow/Workflow.fsproj -c Release -o $candidate
Pop-Location
```

Configure an MCP client to launch the candidate with the disposable root as its
working directory (the server trusts `Environment.CurrentDirectory` as the
workspace boundary). For standalone verification:

```text
dotnet exec <absolute-candidate-path>/Mcp.Workflow.dll
```

Keep the server attached to that client. The examples below are **MCP tool
arguments**, not JSON-RPC envelopes. Replace `<root>` and IDs as appropriate.
Call `task_get` to read the current `stateRevision` before each `task_apply`;
use that returned value as `expectedStateRevision`, never a hardcoded stale
revision. `task_create` has no expected revision. A minimal disposable task can
be created with:

```json
{"projectRoot":"<root>","taskId":"DEMO-1","title":"Manual workflow check","kind":"execution","acceptanceCriteria":[{"id":"AC1","text":"Manual check complete"}],"workItems":[{"id":"W1","title":"Baseline work","children":[]}]}
```

Omit `profile` to use the default; to test a selected consumer profile, supply
the exact ID of a resolved definition.

## Profile layers and discovery

Use a disposable shared directory outside the projects with a profile
`{"id":"example","description":"Shared example","semanticGuidance":{"common":"Shared guidance"}}`.
Launch with `--profiles-directory <absolute-directory>` in two disposable
workspaces. Call `profile_list` and `profile_get` for `example`; confirm matching
fingerprints, selected guidance only in `profile_get`, and no per-project copy.
Add `{"id":"example","semanticGuidance":{"common":"Local guidance"}}` and a new
local profile to one root. Verify local-only IDs, retained shared description,
replacement guidance, and fingerprint changes only in that root. Create a task
using `example`; compare its fingerprint, validate and check readiness. Edit the
profile and verify strict validation reports drift. Reject malformed files,
duplicate IDs within either layer, and missing explicitly configured directories.
Repeat standalone without the flag for `general` and project-only profiles.

## Compact projections

On the disposable task, call `task_status` and verify it returns only
`validation: notChecked`, `taskId`, `stateRevision`, `contractRevision`, `kind`,
`profile`, and fixed WorkItem progress counts (`pending`, `active`, `waiting`,
`blocked`, `done`, `skipped`).
Confirm no title/prose, history, evidence, decisions, or WorkItem tree is
included. This status read is lenient and must not mutate the task.

Call `task_ready` with no pagination arguments and verify strict registry-backed
validation plus a tree-order `pending` list. Each item contains `workItemId`,
`startable`, and typed blockers; confirm dependencies, guards, open questions,
        `lifecycle`, and ancestor state/question cases as available in disposable
fixtures. Missing, unknown, or drifted profiles must reject the read even when
the task contract is Draft. A valid Draft research task with a valid profile
remains startable; a Draft execution task shows `planApprovalRequired` until
`approve-plan`. Contract fingerprint drift is meaningful only after baselining.
There is no Draft profile state. Add enough pending items to verify offset/limit pagination
(default 0/25, maximum limit 100), `total`, `nextOffset`, revisions, and the
20-blocker per-item cap with total/truncation indicators. A later valid
`task_apply` start is authoritative; the projection does not reserve eligibility.
Compare task bytes and revisions before/after both reads to verify no persistence
or event/revision side effects. These steps are candidate smoke instructions, not
execution evidence.

## Decision target boundary

On a fresh Draft fixture with only `W1`, capture the task bytes and
`stateRevision`, then submit this public command:

```json
{"type":"add-decision","kind":"userDecision","targets":["workItemPatch:W2"],"rationale":"Check runtime-only target rejection"}
```

Expect rejection because `workItemPatch` is runtime-generated audit provenance,
not an `add-decision` input. Verify no Decision was added, the revision is
unchanged, and the persisted task bytes exactly match the captured bytes. Then
add `W2` using the Draft `addWorkItem` command from the next section and retry a
public decision using an ordinary public target such as `other:operator-review`;
that input remains accepted. Do not use `workItemPatch` as caller input even
after `W2` exists.

On a separate disposable Baselined fixture, use a normal authorized WorkItem
patch flow to generate its audit Decision. Read, restart/reload, and read again
to confirm the runtime-generated `workItemPatch` target and audit Decision are
preserved by history decoding and replay. These are operator steps, not executed
verification evidence.

## Contract patch checks

For every call below, obtain the latest state revision with `task_get` first.
In `task_apply` arguments, wrap the command shown as
`{"type":"...",...}` in `command`, alongside `projectRoot`, `taskId`, and
`expectedStateRevision`.

- Create a Draft task as above, then add a fresh root item and an immediate
  child under eligible pending/active ancestry. Verify generated hierarchy,
  inherited acceptance references, pending state, and empty result/evidence/
  owner. For example: `{"type":"apply-contract-patch","patch":{"type":"addWorkItem","id":"W2","title":"Additional work","dependsOn":[]}}`, then add child `W1.1` with `parentId":"W1"`.
- On a fresh Draft execution fixture, approve the plan (see
  [Plan approval](#plan-approval-disposable-only)), which establishes the
  contract baseline. Read with `task_get` to confirm Baselined state and current
  revisions before patching.
  Apply `addWorkItem` without `decisionRef`; it should succeed as a
  Coordinator-authorized patch. A dependency-only strengthening should also
  succeed without a reference. `updateWorkItem`, eligible `removeWorkItem`, and
  any dependency edit that drops an old prerequisite (including mixed add/drop)
  must fail closed for missing trusted User authority. `add-decision` cannot
  manufacture User authority. Where an authorized User ingress exists, verify
  the successful patch advances both revisions once and retains the exact patch
  hash and WorkItem target in readable rationale with before/after snapshots;
  reusing a decision should preserve it and append an audit Decision linked by
  `authorizedBy`.
- Reject duplicate/malformed/non-immediate IDs, terminal parent, non-pending
  rename, no-op title, duplicate dependencies, equal dependency sets supplied in
  different orders, unknown/self/ancestor/descendant
  dependency and a cycle. Reject removal of the last, active/done/owned/
  evidenced/result-bearing, non-leaf, incoming-dependency, or
  history-referenced item. Verify no rejected request persists a revision or
  payload change.
- For stale CAS, submit a valid patch using a previously observed revision
  after another successful write. Expect conflict and unchanged task bytes.

## Lifecycle, history, and authority

On disposable fixtures, verify a pending, waiting, blocked, done or skipped
ancestor yields an `ancestorState` blocker and denies descendant start without
changing bytes or revision. Start ancestors explicitly in order and confirm each
checks its own prerequisites and guards; starting a child changes only that
child. Verify an open ancestor question still blocks start and that readiness
agrees with start, including direct done-dependency evidence guards.

For lifecycle cycles, exercise both create and topology patches with a parent
depending on an item that depends on its child, and the reverse finish-mediated
arrangement. Expect rejection without persistence; include acyclic controls.
On an isolated structurally valid fixture with an existing lifecycle cycle,
confirm reads and unrelated mutations remain possible, and repair it by pure
dependency removals on pending items, including multiple removals when needed.
Such a fixture is for read/repair qualification only, not a supported creation path.
For a baselined task use the actual trusted native User confirmation; do not
forge authority. Check declined confirmation leaves bytes and revisions intact.
Record these candidate checks as evidence only when actually performed.

Complete a disposable task through normal commands, retaining its terminal
handoff and history. Approve the plan first; approval establishes the contract
baseline. Record actual evidence and verify the acceptance criterion before
completion (`add-evidence` requires `id`, `kind`, `source`, and `summary`;
`verify` takes the criterion ID and evidence refs). The command shapes are
`{"type":"start","workItemId":"W1"}`,
`{"type":"complete-work","workItemId":"W1","result":"Done","evidenceRefs":[]}`,
and `{"type":"complete-task","state":"complete","evidenceSummary":"Manual fixture complete","next":"None"}`;
read current state between writes. Once the task has a terminal handoff, apply the
singleton task reopen without `decisionRef` (it auto-mints the matching
Coordinator decision). Replace the example revision with the current numeric
`stateRevision` before calling:

```json
{"projectRoot":"<root>","taskId":"DEMO-1","expectedStateRevision":0,"command":{"type":"reopen","reason":"Resume coordinator lifecycle","targets":["task"]}}
```

Expect the task to be open, previous handoff archived, all records/history
retained, `stateRevision` +1, and unchanged `contractRevision`. Then add
remediation and re-verification work using two separate `addWorkItem` patches;
make the verification item depend on the remediation item. Confirm both are
pending, completed evidence/ownership/history remain unchanged, and the
`contractRevision` is +1 per successful patch while the profile fingerprint is
unchanged. A task-only reopen does not invalidate a completion requirement;
Baselined remains Baselined. Reject mixed, duplicate, empty, nonterminal,
and repeated reopen requests without persistence. Targeted reopen
is still subject to its invalidation requirement and authorization. Read and
validate the reopened record, including historical reopen decision target
decoding.

Attempt an obligation/scope amendment and a Baselined WorkItem weakening without
trusted User authority; expect a fail-closed structured authority error with
required authority/remediation details. Test a mixed dependency add/drop to
confirm it is weakening. Do not perform a live cutover
or treat these instructions as executed verification evidence.

## Native User confirmation (disposable only)

This section qualifies the candidate only. Do not use a real project, task or
installed runtime. Use a disposable workspace and attach only the candidate
server to the client.

For the protected path, use the client's actual native `task_apply` confirmation
flow with a canonical operation that requires User authority. An actual
authorized operator must separately approve one request and decline another;
do not synthesize a User Decision or pass a trust flag/tool argument. On
approval, verify exactly one User Decision, exactly one state-revision increment
and the intended disposition/mutation are persisted atomically. On decline,
verify `runtime.json` is byte-identical, with no Decision/revision/disposition
change. Human approval/rejection is later operator evidence, not established by
these instructions.

On a disposable task, add a valid `beforeComplete` WorkItem evidence guard of
kind `review` with `"waiver":"waivableBy:user"`, a configured `producerRole` and
`"independent":true`. Call `waive-guard` for it and read the native form: it
must show the `Waive guard?` action, the guard id, target and checkpoint, the
evidence kind, producer role and independence criteria, and that the guard's
requirement will be waived. Decline, then verify the same revision and bytes.

On a disposable copy of a task file that does not match the strict format,
invoke a read and verify the `task schema is invalid` error and no write. Copy a
valid task to a different task ID and verify the identity mismatch fails closed.

Exercise a client without form elicitation and malformed native responses as
distinct bounded fail-closed diagnostics, with unchanged state and no pending
mutation. Workflow applies no confirmation timer: leave one real form unanswered
for more than 120 seconds and verify the call is still pending, then accept it.
Separately verify that decline, dismissal, client cancellation, closing stdin
while the form is open, and a stale task state each fail closed with unchanged
runtime bytes and no stranded waiter. If the client disconnects after approval,
the apply may commit without delivering its response; re-read the task rather
than retrying. Record each unrun case as unqualified. Installation or cutover
requires separate exact operator authorization.

## Plan approval (disposable only)

`approve-plan` always asks the compact `Approve the execution plan for
<TASK-ID>?` prompt. Before invoking it, the consumer must display the full
effective plan (using `task_preview` facts: contract, WorkItems, guards, exceptions
with reasons and effects, and any profile-drift guard sync). Supplying a
matching `previewFingerprint` binds the prepared request, not the presentation;
without one the compact prompt remains. Workflow does not verify what was displayed.

Use the isolated setup of the previous section. On a Draft execution task with
two WorkItems (one depending on the other) and three task-design guards (one
`explicitDecision:user`, one `waivableBy:user`, one `always`/`notWaivable`):

- `task_ready` and `start` report `planApprovalRequired`; bytes and revision are
  unchanged. A research task starts and baselines without approval.
- `{"type":"approve-plan","notApplicable":[{"guardId":"G3","reason":"..."}]}` for
  the `always` guard, an unknown or repeated guard ID, a blank reason, or a waiver
  of a `notWaivable` guard fails with no prompt and no write.
- `{"type":"approve-plan","notApplicable":[{"guardId":"G1","reason":"..."}],"waive":[{"guardId":"G2","reason":"..."}]}`
  requests the compact `Approve the execution plan for <TASK-ID>?` form while
  `task_preview` returns plan facts. Decline:
  bytes unchanged. Change the task during an open form, then accept: stale
  rejection, no write.
- Accept on unchanged state: one revision increment, Baselined contract, a User
  `userDecision` on `planApproval:<taskId>`, a User `applicabilityDecision` for
  G1 and `waiverDecision` for G2 with the same `confirmationRef` and the given
  reasons as rationale, and both dispositions set. `start` then succeeds; a
  repeated `approve-plan` is refused.
- On another task, approve with an exception for an `explicitDecision:coordinator`
  guard: the disposition counts as satisfied and the task stays readable.
- After approval, `addWorkItem`, evidence, a failed and retried verification and
  `complete-work` need no prompt; a weakening patch still asks its own
  confirmation.
- `add-guard` with `"target":"task"`, `"independent":true` and the default
  evidence requirement is rejected; an unknown `requirement` is rejected.
- In a Draft, removing a guard that a Decision references, directly or inside a
  `reopenTask:` target, is refused with no write; a baselined guard removal is
  refused.

## Compact confirmations (disposable only)

- For weakening patches, reclassification and guard dispositions, the prompt without a fingerprint is an operation-specific fallback ending in `Approve this change?`; plan approval and external-contract acceptance use compact prompts. Present the complete proposal or affected target, a concise advisory explanation and material effects before apply in both modes, with invisible distinctions visible and without raw comparison/JSON or routine old values in chat or fallback.
- Facts for the five text replacements include exact current and proposed values and comparison status: `unchanged`, `compared` with ordered removed/added runs, or `notCompared` with `lengthBudgetExceeded` above 2048 combined UTF-16 units. Check boundary and over-boundary fixtures, repeated words and insertion/deletion ordering. Unexpected reconstruction or alignment fails preview.
- Dependency facts include current, proposed and removed dependencies. Fallback shows removed and new dependencies. Weakening reclassification facts include capabilities, retained and newly materialized guards; fallback includes the proposed changes, reason and warning.
- Verify conditional `literals` paths and escapes for invisible BMP characters (including U+034F and U+FE0F), non-printing supplementary scalars (including U+E0100–U+E01EF), and plan and external-contract facts. Ordinary backslashes alone do not create an entry.
- Canonical values: with surrounding spaces, a `setObjective` text, a criterion or WorkItem identifier, dependency identifiers (also unsorted), a plan exception reason and a reclassification reason appear trimmed and sorted by `task_apply` validation; the apply stores the same values (a reclassification reason is validated for display and is not persisted). A padded identifier of a verified criterion shows the verified-to-pending warning, and the apply stores the same trimmed values the preview showed.

## Confirmation preview (disposable only)

These are candidate instructions, not execution evidence, and they do not
qualify any client's presentation of the native form. Use a disposable root and
a client that supports form elicitation; contract and plan content is in the
[README](../README.md#confirmation-preview).

1. `tools/list` shows `task_preview` with the same `command` schema as
   `task_apply`, and `task_apply` with the optional `previewFingerprint`.
2. Read-only. On a Draft execution task with guards (one `explicitDecision:user`,
   one `waivableBy:user`), capture `runtime.json` bytes and `stateRevision`, call
   `task_preview` with `approve-plan` and named exceptions (reasons with a tab,
   a backslash, a line break, a zero-width space and trailing and repeated
   spaces), and verify no prompt appeared and the bytes and revision are
   unchanged. Verify `requiresUserAuthority` is `true`, the operation, decision
   kind and target match the authority block of an ordinary `task_apply` denial,
   and `facts` contains the contract, the WorkItem tree with states and
   dependencies, every effective guard, and the exceptions grouped as not
   applicable and waived with reason and disposition. Verify corresponding
   `literals` entries show invisible characters as escapes (`\uXXXX`, or
   `\UXXXXXXXX` for a non-printing supplementary scalar such as U+E0001).
   A baselined `setObjective` that only appends U+034F, U+FE0F or U+E0100 shows
   the character in exact facts and escaped literals, and an emoji stays literal. A second call
   returns identical facts and `previewFingerprint`, including from
   another server process.
3. Classification and errors. An ordinary command (for example `add-question`)
   returns `requiresUserAuthority: false` and no facts or fingerprint. An unknown
   guard, a blank reason, a stale `expectedStateRevision`, an unknown task and a
   malformed command fail as `task_apply` fails, with no prompt and no write.
4. Other operations on a baselined task: `setObjective`, `setScope`,
   `setNonGoals`, criterion and WorkItem title updates, criterion and WorkItem
   removal and a dependency drop return operation-specific facts and effects.
   `mark-not-applicable` and `waive-guard`
   include the guard and proposed disposition; a weakening `reclassify-task` includes
   values, reason, the required capabilities of the current and new profile with
   those removed and added (a same-kind profile change that drops a required
    capability and adds no guard includes the removal and an empty list of newly
    materialized guards; a current profile missing from the registry is
    indicated), the existing guards that stay in force, the newly materialized guards
   with origin, applicability, waiver
   and disposition. `reconcile-contract-drift` with
   `acceptExternalContract` on a task whose persisted contract was edited out of
   band includes the current contract and `priorTextAvailable: false`.
5. Binding. Apply with the returned `previewFingerprint` on unchanged state: the
   native prompt is the one-line action and task question without details; decline
   leaves bytes and revision unchanged and accept applies once. Without
   `previewFingerprint`, a weakening patch or reclassification prompt is an
   operation-specific fallback followed by `Approve this change?`, while `approve-plan` uses
   `Approve the execution plan for <TASK-ID>?` and `acceptExternalContract` uses
   `Accept the externally edited contract for <TASK-ID>?` (`task_preview`
   returns plan or contract facts). With a fingerprint of another command, a
   fingerprint taken before any state change, profile edit or revision change,
   or a malformed value, `task_apply` fails (`INVALID_TRANSITION` or
   `INVALID_INPUT`) without a prompt and without a write. An ordinary command
   applied with a fingerprint is rejected, never applied. A fingerprint is never
   applied as an ordinary command: after a preview of a weakening
   `reclassify-task`, edit the target profile so it requires every capability the
   current profile requires (the reclassification no longer needs User authority,
   revision unchanged) and apply with the earlier fingerprint: it fails
   (`INVALID_TRANSITION`, the command does not require a new User decision) with no
   prompt, no write and the revision unchanged, while the same command without a
   fingerprint applies prompt-free. A command that fails for another reason keeps
   its own diagnostic. A client without form
   elicitation still gets the unsupported-confirmation diagnostic, with or without a
   fingerprint, while `task_preview` still answers.

Record each unrun case as unqualified.

## Review evidence (disposable only)

Use a disposable task with W2 owned by engineer `E` and distinct reviewer `R`.
Bind the WorkItem owner explicitly; identities are asserted, not authenticated.
Approve the plan before starting execution work.

1. Add `{"type":"add-guard","id":"G2","target":"workItem:W2","checkpoint":"beforeComplete","kind":"review","independent":true}`
   while W2 is Pending. Start W2, add valid review Evidence with `producerId`
   `R`, then complete W2 with that Evidence in `evidenceRefs`: expect success.
2. On fresh equivalent fixtures, attempt completion using Evidence whose
   `producerId` equals the effective owner `E`, or is absent; expect denial
   with bytes and revision unchanged. Repeat with no concrete owner ID.
3. With `minimumCount` 2, one independent record plus one owner-produced
   record is insufficient; two distinct matching independent records satisfy
   the guard. Repeated references do not increase the count.
4. Verify `tools/list` matches the current catalog in `protocol/Mcp.fs`.
   Unknown tools, commands and guard requirements are refused. On disposable
   copies, introduce unknown properties in the task and nested Evidence;
   verify reads and mutations of the existing task, including cleanup, reject the invalid schema
   without writing. Restore the valid bytes before continuing.

## Change tracking (disposable only)

These are candidate instructions, not execution evidence. Use a disposable
project root, one or more disposable remote repositories with a committed
baseline file and a Git identity configured locally, and the candidate build.
Pass each remote URL to `establish-change-baseline`; edits below are made in the clone
`.tasks/<ID>/.src/<name>/`, never in the source. Read the current revision
before each `task_apply` and compare `runtime.json` bytes and `stateRevision`
around every rejected call; both must remain unchanged. `task_changes` takes
`projectRoot`, `taskId`, `repository` (the assigned name) and `scope` (for
example `review`); `task_review` takes `projectRoot`, `taskId`,
`expectedStateRevision`, `repository`, `scope`, `snapshot` and `items`; the
other calls below are `task_apply` commands.
Contract details are in the [README](../README.md#change-tracking). Git runs
under the repository's own configuration (only `core.fsmonitor`, external diff
and textconv are neutralised), so repository-configured clean filters and
attributes are part of the trusted repository-config model; the concurrency
fixture in item 8 relies on that.

Guarded completion coverage. In disposable tasks with satisfied evidence and
otherwise valid completion requirements, establish a baseline and create an
inventory change. Configure applicable review-scope `beforeComplete` guards
targeting a WorkItem and the task, with multiple scopes. Verify `complete-work`
checks only that WorkItem's guards and `complete-task` checks only task-target
guards; each applicable scope blocks new paths with `CHANGES_UNREVIEWED` until
its identities are recorded. Verify waived and not-applicable guards are skipped
and `add-evidence` succeeds without coverage. Change a recorded identity and
verify completion blocks as `changed` until recorded again. Verify ordinal
scope/path ordering and the 20-item bound and remainder count. Restore a reviewed
path out of the inventory and verify `removed` alone does not block; separately
review a divergent working-tree identity and verify divergence alone does not
block, while a new or changed divergent identity does. Force observation failure
and verify completion fails closed; arrange a racing edit between observations
and verify `CHANGES_STALE`. With two assigned repositories, verify the
`CHANGES_UNREVIEWED` items name `repository:scope:path` and completion succeeds
only after both repositories are reviewed. Repeat completion on a task without
an assigned repository and verify its existing behavior without a change
observation. For each rejection verify `stateRevision` and `runtime.json` bytes
remain unchanged.

1. Allocation. Capture `runtime.json` bytes and `stateRevision`, then apply
   `{"type":"establish-change-baseline","repository":"<remote-url>"}`.
   Verify the bytes change and `stateRevision` increases by one.
   Verify `.tasks/<ID>/.src/<name>/` is a full clone on branch
   `task/<lower-case ID>` at the source's `origin/HEAD` commit, that `task_get`
   shows one `changeTracking` entry with `name`, `url`, `branch`, `baseline`
   (`base` equal to that commit, no `baseBranch`) and an empty
   `reviewed` list, and no clone path. Capture the bytes and revision and repeat
   the request with that revision: nothing changes; verify the returned revision
   and `runtime.json` bytes remain identical. Repeat it with different
   `baseBranch`: `CHANGES_BASELINE_EXISTS`. Delete the clone and
   repeat: `CHANGES_BASELINE_REQUIRED` naming the clone path.
2. Baseline requests. Reject, each on a fresh task without persistence or a new
   directory: a `baseBranch` that is not a branch of the remote, has
   whitespace or a leading `-` (`CHANGES_INVALID_BASE_REF`); a blank or
   over-256-character `baseBranch` and a `repository` over 2048 characters
   (`INVALID_INPUT`); an `https` URL with user information or any URL with a
   password (`CHANGES_INVALID`); a second URL whose last segment gives an
   assigned name in any letter case (`a/lib` and `b/Lib.git`,
   `CHANGES_BASELINE_EXISTS`, the first clone untouched); a seventeenth
   repository (`CHANGES_LIMIT`); local paths, `file://`, HTTP and other
   unsupported URL schemes (`CHANGES_INVALID`); `ext::calc`, `word::data`, and
   `user:pass@host:path` (`CHANGES_INVALID`, no write). Accept
   `git@host:org/repo.git` and `ssh://user@host/path` as URL forms. Verify ignored tracked and
   untracked files and `.tasks` files are outside the inventory, and Git
   negation rules are respected. `task_preview` of each rejected request returns the same code and
   creates no directory. Recovery: leave an unassigned directory with a
   read-only file at the clone path and verify the next request deletes it and
   clones; make `.src` a junction to an outside directory and verify the
   request fails closed and the junction target is untouched. Isolation: assign
   two repositories, edit both clones, and verify `task_changes` and
   `task_review` for one name neither list nor change the other's paths, the
   fingerprints differ, and an unknown name fails with
   `CHANGES_BASELINE_REQUIRED`. Concurrency: two tasks in one project root that
   assign the same source in parallel get separate clones; two parallel applies
   on one task at the same revision give one success and one revision conflict.
3. Review rounds. After the baseline, edit one file, add one and delete one
   tracked file. `task_changes` lists them `new` with `committed`, `staged` or
   `unstaged` relations, and returns `snapshot`. Verify `snapshot` is
   `refs/workflow/review/<tree id>` in the clone and that
   `git diff --raw <baseline.base> <snapshot>` shows exactly the edited,
   added and deleted paths with their working-tree content; edit the file
   again and confirm the earlier ref still shows the earlier content, the
   next call returns a different ref, and a repeated call on unchanged
   content returns the same ref. Confirm the clone's index, working tree,
   branches and `.git` directory hold no `workflow-review-*` file afterwards,
   `git push` of branches does not transfer the ref, and `runtime.json` bytes
   and `stateRevision` are unchanged by the call. In a disposable clone, point
   the returned ref at different content with
   `git update-ref --no-deref <snapshot> <other-object>` (this intentionally
   tampers the clone), call `task_changes` on unchanged content, and expect
   `CHANGES_AMBIGUOUS`, the ref still at `<other-object>`, and no
   `workflow-review-*` temporary index file in the clone's Git directory.
   Stage the edited file and the deletion before recording
   them (or record the untracked added path): an unstaged tracked edit or
   deletion is `divergent` and stays in `remaining` even after review. Record a
   review for two of them with the returned `snapshot` and their listed
    `contentId` values: expect success, `task_get` showing each recorded entry
    with `snapshot` equal to the tree id of the submitted ref,
   a revision increment, and the next `remaining` view without the staged paths
   while `view: "all"` shows them `reviewed`. A different scope shows them `new`
   again. Re-submit the same items: expect `CHANGES_NOOP` and unchanged bytes.
   Submit an unlisted path (`CHANGES_UNKNOWN_PATH`), a wrong `contentId`
   (`CHANGES_STALE`), a duplicate path, an empty list or more than 200 items
   (`CHANGES_INVALID`), and an unsafe or secret-like path; each fails without
   persistence. Snapshot binding: each failure below leaves `runtime.json` bytes
    and `stateRevision` unchanged. Omit `snapshot`, or pass a value that is not
    `refs/workflow/review/<lowercase 40 or 64 hex>` (a branch name, an
    uppercase id, a ref with a suffix): rejected, malformed values with
    `CHANGES_INVALID`. Pass a well-formed ref that names no ref in the clone:
    `CHANGES_STALE`. Point a snapshot ref at a commit, or at a different tree,
    with `git update-ref --no-deref` in a disposable clone and submit it:
    `CHANGES_STALE`. Submit the ref of an older snapshot that lacks a submitted
    path or holds a different identity for it: `CHANGES_STALE`. Submit `absent`
    for a path the snapshot still holds, or a present identity for a path the
    snapshot lacks: `CHANGES_STALE`. Items in the snapshot but not submitted
    are ignored. A snapshot holding a submodule entry for a submitted path
    fails with `CHANGES_AMBIGUOUS`. Record for an unassigned repository name:
   `CHANGES_BASELINE_REQUIRED`.
4. Visibility and latest-identity retention. With a reviewed file: leave it
   unchanged and confirm it stays `reviewed` across rounds and
   fingerprint-stable; edit it and confirm `changed`; record the new identity
   (it replaces the old one in place, so `task_get` shows one entry per scope
   and path); restore the earlier exact content and confirm it reports
   `changed` and needs a new review (identities are not append-only); add a
   new file, delete a reviewed one and confirm it appears as `removed` only in
   the `all` view until a later successful `task_review` prunes it; rename a
   file and confirm a deletion plus an addition. Stage a change without
   committing it, and separately commit it; both stay in the inventory.
   Retention bound: with one active path left after many historical paths, a
   `task_review` prunes the historical entries and succeeds rather than
   reporting `CHANGES_LIMIT`.
    Review bases. Before any review, every `task_changes` item has
    `reviewBase` equal to `baseline.base`. Record two of three paths from
    snapshot S1: those two report `refs/workflow/review/<S1 tree id>`, the third
    still reports `baseline.base`. An unchanged refresh returns the same S1
    snapshot, so `git diff <reviewBase> <snapshot> -- <path>` is empty for the
    two recorded paths and shows the change for the unrecorded third path.
    Edit one recorded path and record only it from snapshot S2: its base
    becomes S2, the other recorded path keeps S1, and a `CHANGES_NOOP` call
    leaves every stored snapshot unchanged. Edit a path after
    review: its base is still the older snapshot while its state is `changed`,
    and the diff shows only the edit. Delete a reviewed path: its `reviewBase`
    snapshot shows the earlier content and the `all` view lists the removed
    record without `reviewBase`. A second scope and a second repository report
    their own bases independently. Remove the clone through `task_clean`: the
    refs are gone with it.
    Cost: a successful `task_review` performs snapshot verification as one
    `rev-parse`, one `cat-file -t` and `ceil(M/200)` `ls-tree` processes for M
    submitted paths; confirm with process tracing on a disposable clone.
    A task record whose reviewed entry lacks `snapshot` is rejected by
    `task_validate` with no migration; confirm with a disposable task.
5. Divergence and delivery. `divergent` is exact
   index-versus-working-tree identity mismatch for a path with an index or
   `HEAD` entry; untracked paths are never `divergent`.
   - Staged delivery identity: commit A; stage B with the working tree at W
     (B differs from W); record W. The path is `reviewed` and `divergent` and
     stays in the `remaining` view (`counts.remaining` 1). Stage C and restore
     the working tree to W: the working-tree `contentId` and the relation flags
     are unchanged, `indexId` and `inventoryFingerprint` change, and the path
     is still `remaining`. Staging the reviewed bytes resolves divergence and
     empties `remaining`; `view: "all"` still lists it as `reviewed`. Unstaging
     (index back to `HEAD` while the working tree is W) does not: the index
     still differs from W, so the path stays `divergent`.
   - Review counterexample 1: baseline A, commit B, stage A, restore the working
     tree to B. The relation flags are `staged: false`, `committed: true`,
     `unstaged: true`, `headChanged: false`; the path is `divergent` (index A,
     working tree B), and a recorded B stays in `remaining`, because the next
     commit would deliver A.
   - Review counterexample 2: baseline A, commit B, stage C with the working
     tree at C. The relation flags are `staged: true`, `committed: true`,
     `unstaged: false`, `headChanged: true`; the path is not `divergent` (index
     equals working tree), and a recorded C leaves `remaining`.
   - Untracked paths: an untracked file has `indexId` `absent`, is not
     `divergent`, and a commit of the index does not contain it. Staging it gives
     it an `indexId` equal to `contentId`, and still not `divergent`; editing it
     after staging is `divergent`.
   - Final consumer sequence (README, "Final delivery sequence"): stage the
     reviewed deliverables; record the `contentId` values; refresh until
     `counts.divergent` and `counts.remaining` are 0, except for the narrow
     reviewed intended-deliverable conversion/mode exception in the next bullet,
     which remains counted and requires its explicit inspection/reporting; commit;
     enumerate the actual committed change set against the verified repository baseline
     (`git diff --name-status <base> HEAD`) and reconcile every path that is not
     a reviewed deliverable (including an extra staged path, a hook-added change,
     or a path recorded in `excluded`); compare `git ls-tree HEAD -- <path>` with
     the reviewed `contentId` for each deliverable. A reviewed deletion has
     reviewed identity `absent` and matches an absent path in `HEAD`; a reviewed
     present file missing from `HEAD` is a mismatch. A staged revision that
     differs from the reviewed bytes is `divergent` and stays unresolved before
     the commit; a commit that differs is caught by the final comparison. On any
     unexpected mismatch restore/amend and review again; the conversion/mode
     exception's expected mismatch is never silently accepted and is verified and
     reported explicitly. Also stage and commit an extra path that was never
     reviewed and confirm the baseline diff exposes it so the consumer rejects or
     reconciles it before acceptance.
   - Conversion and mode limit: a path whose staged bytes are converted by Git
     (a clean filter, `text`/`eol` attributes or `core.autocrlf`) or whose Git
     mode differs from the filesystem mode (for example a tracked `100755` file
     on Windows) is `divergent` after it is staged, because `contentId` hashes
     raw bytes with the filesystem mode; the signal over-reports. This is the sole
     narrow exception to the zero-remaining and matching-identity requirements;
     the reviewed intended deliverable stays counted and its committed identity
     differs from the raw `contentId`. Concrete fixture: commit `.gitattributes`
     with `crlf.txt text`, establish a baseline, write `a\r\nb\r\nc\r\n` to
     `crlf.txt`, run `git add crlf.txt`, and record the raw `contentId`. The
     reviewed path stays `divergent` in `remaining` even after staging and refresh
     (`counts.remaining` 1), and after commit its `HEAD` identity differs from the
     reviewed raw identity. Concrete consumer action: do not disable repository or
     global Git settings or claim a zero `remaining` count or matching identity;
     independently inspect the actual staged and committed diff/object (`git diff
     --cached -- crlf.txt`, `git diff <base> HEAD -- crlf.txt`, `git show
     HEAD:crlf.txt`), confirm the intended LF content was delivered, and report
     the limitation explicitly in the consumer delivery decision. Any other
     unresolved path or unexpected mismatch still blocks delivery. Workflow adds
     no certification machinery for this path.
6. Exclusions and ambiguity. Create `.env`, `.envrc`, `.env_local`,
   `prod.env`, a `*.pem` file, `secrets/x.txt`, `credentials/x.txt` and a
   `.ssh/id_ed25519` file; verify they are listed by name only in `excluded`
   and `counts.excluded`, absent from `items` and `reviewed`, and never
   read or hashed. Also modify a tracked secret-like file in the working tree
   only: it must not appear in `items`, and Git must not be asked to read it
   (it is excluded from working-tree diffs and status by pathspec; a tracked
   secret-like file changed only in the working tree is not listed). Introduce a
   submodule (gitlink), an intent-to-add entry, an unmerged path and a link
   (symbolic link or junction) as a discovered change: each fails closed with `CHANGES_AMBIGUOUS`
   and no write. An assume-unchanged or skip-worktree flag on any index entry,
   including on a path unrelated to the change, fails every baseline capture
   and observation with `CHANGES_AMBIGUOUS`, even when Git discovery omits the
   path.
7. Stale, limits and paging. Add more files than one page and verify offset,
   `limit` (1–100), `total` and `nextOffset`. Change the inventory between two
   pages and verify `inventoryFingerprint` and/or `stateRevision` change, so a
   consumer restarts at offset 0; there is no cross-page snapshot. Exceed 1000
   paths for `CHANGES_INVENTORY_TOO_LARGE`. The retention bound is 2000
   *active* scope and path identities: two scopes can review a 1000-path
   inventory, and a third scope reviewing all of it fails with `CHANGES_LIMIT`
   (the bound is honest, not unbounded). Reject `task_changes` with a bad
   `scope`, `view`, `offset`, `limit` or an unknown argument.
8. Concurrent mutation. Workflow observes Git twice around `task_review`.
   To force a change between the two observations without a timing race, use a
   disposable repository whose tracked, modified file that sorts first
   (`0-gate.txt`) has a repository-configured clean filter
   (`filter.gate.clean`, selected in `.gitattributes`) that counts its own
   invocations and blocks on the Nth. Calibrate N as the invocations per
   observation, then block invocation N+1 (the first of the second observation)
   and, while Workflow is frozen there, edit a submitted path, then release it:
   expect `CHANGES_STALE`, unchanged `runtime.json` bytes and `stateRevision`.
   Repeat with an edit to an unrelated path: expect success and a revision
   increment. Repeat with only the *index* content of a submitted path replaced
   (stage new content, restore the working tree): expect `CHANGES_STALE` with
   the working-tree `contentId` unchanged. Residual race: a change made after
   Workflow's second observation, or to a path outside the submitted items, is
   not detected, so identities prove only the bytes Workflow read, not what a
   reviewer read.
9. Non-Git and ordinary tasks. In a root that is not a repository, create,
   start, complete, read and clean an ordinary task without assigning a
   repository: all succeed, no `.src` exists and the sidecar has no
   `changeTracking`. Archival of a task with clones follows the
   [cleanup qualification](Cleaner.md#manual-qualification).
10. Persisted-state rejection. On disposable copies, tamper with
    `changeTracking`: an object instead of an array, an unknown key, a non-oid
    `base`, an invalid `baseBranch`, duplicate names, more than 16 entries,
    duplicate or secret-like `reviewed` paths, two `reviewed` entries for the
    same scope and path, an invalid `scope`, or more than 2000 reviewed entries. Each copy must fail
    `task_get`, `task_status`, `task_ready`, `task_validate`, `task_changes`, `task_apply` and
    `task_clean` with `INVALID_INPUT` and no write: a structural problem such
    as an unknown key reports `task schema is invalid`, and a value problem
    reports the specific change-tracking message (for example `change baseline
    base must be a full lowercase object id`). Restoring the original bytes
    restores reads. Unknown top-level keys are rejected as in
     [Review evidence](#review-evidence-disposable-only). `task_review` fails the
    same way on each tampered copy.
11. `task_review` surface. Verify `tools/list` shows fifteen tools including
    `task_review` with exactly the required fields `projectRoot`, `taskId`,
    `expectedStateRevision`, `repository`, `scope`, `snapshot` and `items`, and
    `additionalProperties: false` at the top level and in each item. Verify
    `task_apply` rejects `{"type":"record-review",...}` with `INVALID_INPUT`,
    unchanged `runtime.json` bytes and `stateRevision`, and that its command
    schema has no `record-review` branch. Compact response: after a successful
    `task_review` on a task with two scopes that have review guards and a second
    assigned repository, verify the result is exactly
    `{ok, review:{taskId, stateRevision, contractRevision, repository, scope,
    submitted, coverage}}`; `stateRevision` equals the `task_status` value and
    increased by one; `submitted` equals the accepted item count; `coverage` has
    exactly `total`, `reviewed`, `new`, `changed`, `removed` and `remaining` and
    matches the `task_changes` counts for that repository and scope; and the
    result carries no `task`, `reviewInventory`, other scope, other repository,
    evidence, decision, finding or checklist member. A second consecutive call
    with the returned `stateRevision` succeeds without a `task_status` call.
    Reject with unchanged bytes and revision: a stale `expectedStateRevision`
    (`CONFLICT` naming the expected and actual revisions), a negative or missing
    `expectedStateRevision`, a missing or unknown top-level property, an unknown
    item property, an empty or over-200 `items`, an invalid `scope`, a `snapshot`
    over 85 characters, a `snapshot` ending in a trailing line feed (rejected
    before Git observation), a `repository` over 255 characters, and the failure
    cases of item 3 through `task_review`. Create a real nested Git path longer
    than 512 characters (several directory components) in the disposable clone:
    `task_changes` returns it, and `task_review` accepts and registers it with
    its returned `contentId` and `snapshot`, so every eligible inventory
    identity can be submitted. Make the post-persistence observation fail
    (remove the clone after the registration is persisted, or use a disposable
    observer failure): expect the registration persisted and `coverage` equal to
    `{error:{code,message}}`. Cancel the call after persistence if the client
    allows it: the registration stays recorded. Verify a task record written
    through `task_review` is readable by `task_get` with the unchanged `reviewed`
    entry shape (`scope`, `path`, `contentId`, `snapshot`) and that guarded
    completion still reports `CHANGES_UNREVIEWED` for unreviewed paths. The
    tool-name grant authenticates no caller: a call for any valid task id,
    assigned repository and scope is accepted; this is the documented residual
    limitation, not a case to fix in the tool.
12. `task_inspect` surface. Verify `tools/list` exposes the required
    `projectRoot`, `taskId`, `repository`, `scope`, `snapshot`, `path`,
    `reviewBase` and `contentId` fields. Inspect a `task_changes` item and
    compare its UTF-8 patch with the per-path snapshot diff; verify task bytes,
    revision and snapshot refs remain unchanged. Check stale identity, unsafe
    path, a non-regular entry or non-UTF-8 diff, and output over 64 KiB return
    structured `CHANGES_STALE`, `CHANGES_INVALID`, `CHANGES_AMBIGUOUS` and
    `CHANGES_OUTPUT_TOO_LARGE` errors, respectively, without truncation; a
    Git-classified binary path returns its textual binary summary as the patch.

Record each unrun case as unqualified.

## Shared backlog (disposable only)

Use a disposable project root. Never run these against a real
`.tasks/backlog.json`.

1. Surface. `tools/list` shows `report` and `backlog_review` with
   `additionalProperties: false`; `report` requires `projectRoot`, `component`,
   `expected`, `observed`, `evidence` and `blocking`.
2. Initialization and append. With no `backlog.json`, a non-blocking `report`
   without `taskId` creates it as `{"reports":[...],"reviews":[]}`; ids are
   `R1`, `R2`; `occurredAt` defaults to UTC and an explicit value must end in
   `Z`. A report with a `taskId` returns `taskSuspension` `notSuspended`.
3. Fail closed. On copies, make the file invalid JSON, add an unknown root key,
   an unknown record key, a wrong id, a duplicate property, or reorder keys
   non-canonically (`{"reviews":[],"reports":[]}`), or add a trailing newline, a BOM or
other whitespace; make the path a directory. Each `report` and
   `backlog_review` fails `PERSISTENCE_FAILURE` and the bytes are unchanged.
4. Validation. Reject with no write: missing or unknown arguments, empty
   `evidence`, over-limit text, a bad `occurredAt`, a `reportIds` entry that does
   not exist, overlapping `reportIds`/`duplicateOf`/`relatedReportIds`, an
   `update` proposal without `workItemRef`, a `create` proposal with one, and a
   bad `classification` or `priority`.
5. Review immutability. After `backlog_review`, compare the `reports` array
   bytes before and after: unchanged; the review is `V1` and `V2` on the next.
6. Blocking suspension. On an open active task, a blocking `report` returns
   `suspended` with the new `stateRevision`; `task_status` and `task_ready` show
   the suspension and the task is not ready; a mutating `task_apply` or
   `task_preview` is refused with `INVALID_TRANSITION` naming `resume-task` and
   the blocking report id.
   A second blocking report returns `alreadySuspended` and leaves the first
   suspension unchanged. `resume-task {resolution}` on a non-suspended task is
   refused. On a suspended task, `task_preview` returns `resumeTask` facts with
   `blockingReport`, `suspensionReason` and `resolution`; the native
   confirmation names the blocking report and asks the User to confirm it is
   resolved. Decline or cancel leaves the suspension and bytes unchanged. Accept
   clears the suspension and records a User decision for
   `other:resume:<taskId>:<reportId>` with rationale
   `attested blocking report <reportId> resolved: <resolution>`.
7. Record-only. A blocking report for a complete task, an archived task, a
   missing task and a task whose `runtime.json` is invalid records the report
   and returns `notSuspended` with the matching reason and unchanged task bytes.
8. Concurrency. Run several `report` calls in parallel: all succeed with
   distinct consecutive ids and valid JSON.
9. Suspended baseline. On a suspended open task with an assigned repository, list
   the files under the task's `.src/` directory, leave an unassigned partial
   directory at a new repository's clone path, then call `task_preview` and
   `task_apply` with `establish-change-baseline` for that repository. Both are
   refused with the suspension `INVALID_TRANSITION` naming `resume-task` and the
   report id, the preview is not classified as an ordinary command, and the
   `.src/` listing, including the partial directory, is unchanged with no clone
   or remote operation.
10. Malformed profile registry. On a readable open task, make the profile overlay
    invalid, then send a blocking `report` for it: it returns `suspended` and the
    task shows the suspension. For a complete, archived, missing and unreadable
    task the report is recorded and the task bytes are unchanged.
11. Interrupted report. On a copy, terminate the server after the report is
    written and before the task changes (or simulate it by appending the blocking
    report to `backlog.json` on a copy). `backlog.json` holds the report and the
    task has no suspension. Confirm that nothing recovers the task on restart
    and that a repeated `report` appends a further report rather than repairing
    the first.
12. Replacement stress. Under a fixture root inside a repository tree and again
    under an external temp root, repeat many rounds of concurrent `backlog_review`,
    `report` and mixed calls. Assert no `PERSISTENCE_FAILURE`, consecutive ids
    matching the responses, preserved earlier reports (and unchanged report bytes
    for review-only rounds), and no leftover `.*.tmp` files.
13. Persistent replacement failure. On Windows, hold `backlog.json` open for read
    with read/write sharing and without delete sharing (for example a
    `FileStream` with `FileShare.ReadWrite`), then call `report`. Reading and
    validation succeed and replacement is denied with a retryable sharing error,
    so the five bounded attempts run and exhaust within a bounded time. The call
    returns `PERSISTENCE_FAILURE`, `backlog.json` bytes are unchanged and no
    `.*.tmp` file remains. Releasing the hold lets the next call succeed. An
    exclusive handle or a read-only attribute does not exercise the retry loop.

Record each unrun case as unqualified.

## Frozen checklists (disposable only)

Use a disposable project root and candidate build. These are candidate
instructions, not execution evidence. Start from a fresh task and read the
current revision before each `task_apply`.

1. Add a WorkItem checklist guard with `requirement: "checklistRequired"`,
   `kind: "review"`, target `workItem:W1`, checkpoint `beforeStart`. Verify
   `task_ready` shows a `guard` blocker and `start` is denied with
    `CHECKLIST_REQUIRED`. With a pending ancestor, verify the child is blocked
    by ancestor state; start the ancestor only after satisfying its own guard.
2. Verify guard validation rejects a task target, wrong checkpoint,
   `minimumCount` other than 1, producer role or independence, coordinator
   applicability/waiver policy. Confirm user-level allowed policies are
   accepted. Through both `add-guard` and `addGuard`, reject Active and Done
   targets without changing bytes or revision. For Active work, block, resume,
   add the guard, register a checklist and start again. Confirm existing records
   remain readable.
3. Try registration with a malformed criterion ID, duplicate ID, blank text,
   rooted path, `..`, `.git` segment or `:`. Expect rejection and no write.
4. Register criteria, then test changed text, dropped earlier criterion and
   files that do not retain the earlier set. Each must fail. Identical
   re-registration of the latest round on the same WorkItem must fail; adding
   files while preserving identity must succeed.
5. Try recording results before start; expect refusal. After start, verify
   malformed `passed`/`failed` refs (empty, too many, or invalid Evidence),
   and `notApplicable` with blank reason or any refs, are rejected.
6. Complete work with a missing result and verify `CHECKLIST_INCOMPLETE` lists
   its missing criterion ID. Record it, edit a declared file, and verify
   `CHECKLIST_STALE` lists that criterion as stale. A file edit must not stale
   criteria that do not declare it. Read `task_get` and verify its
   `checklistStatus` reports the current round's completeness, outcome, missing
   and stale IDs; unscoped criteria require no Git observation.
7. Change the contract/profile binding and verify all results for that mandate
   are stale. Register an identical criterion on another WorkItem and verify
   no result carries forward from the other WorkItem. Same-WorkItem successor
   rounds carry forward unchanged criteria; a different mandate does not reuse
   results.
8. Record a failed result referencing valid finding Evidence. Verify
   `complete-work` accepts the completed discovery result, but `complete-task`
   reports `CHECKLIST_FINDINGS_OPEN` until `supersede-evidence` dispositions
   the finding. After all
   findings are dispositioned, make the latest round stale and expect
   `complete-task` to deny with `CHECKLIST_STALE`; record fresh results on
   the done WorkItem's latest round and verify `complete-task` succeeds.
   Also use E1 only as a passed checklist ref and E2 for the acceptance
   criterion, complete the WorkItem and task, then `supersede-evidence E1`:
   expect the task open and the handoff archived once. Record a fresh result
   with valid Evidence on the done WorkItem's latest round and complete again.
9. Try `removeWorkItem` on an item with checklist rounds; expect refusal.
10. For rejected calls above, compare `runtime.json` bytes and `stateRevision`
    with the prior values; both must remain unchanged.
11. On a disposable latest round at 1000 results, record fresh results and verify
    compaction retains each criterion's latest result and every older failed result
    with any valid finding, in order, without changing earlier rounds. Confirm
    unchanged criteria carry forward, a newer stale or failed result never falls
    back to an older pass, and open findings still block checklist completion.
    Supersede findings and retry. Separately fill the round with retained
    open findings so an append cannot fit: expect `CHECKLIST_INVALID` and unchanged
    bytes and revision. Check a below-limit append leaves all history intact.

Record each unrun case as unqualified.

## Before-start evidence guards (disposable only)

Use a disposable project root and candidate build. These are candidate
instructions, not execution evidence.

1. Add `evidenceRequired` guard G1 (kind `verify`, `minimumCount` 1) on
   `workItem:W2` at `beforeStart`, where W2 depends on W1. Add the Evidence and
   complete W1 with it in `evidenceRefs`. Verify `task_ready` shows no guard
   blocker for W2 and `start` of W2 succeeds.
2. Negatives, each on a fresh task with `start` of W2 denied by the guard and
   `runtime.json` bytes and `stateRevision` unchanged: Evidence recorded but not
   attached to W1; W1 not yet `done`; the Evidence superseded after W1
   completed; wrong `kind` or `producerRole`; the same Evidence attached twice
   (or to W1 and W2) with `minimumCount` 2; `independent: true` where the
   producer equals W2's effective owner.
3. Verify a WorkItem-target `beforeComplete` guard counts its own Evidence
   references, not dependency references; a task-target guard counts valid
   matching task Evidence without requiring WorkItem references.
4. On an approved execution task, with W1 done and its Evidence valid but not
   referenced by W1, verify an acceptance criterion with that Evidence, then
   verify W2 remains blocked by G1. Capture the task bytes,
   approval Decision and verified acceptance criterion. A stale revision
   start fails without a write. Add prerequisite W3 by contract patch, set
   W2 dependencies to [W1, W3], start W3 and complete it with the existing
   Evidence in `evidenceRefs`. Verify W2 becomes startable and starts; the
   approval, acceptance criterion and original Evidence remain intact.
   Verify the Coordinator-authorized patches record contract revision Decisions.
5. Lifecycle: the guard is checked only at `start`. Superseding the Evidence
   after W2 started leaves W2 active; it prunes the ref from W1 and resets
   criteria that cited it. A `resume` after `wait` or `block` returns W2 to
   `pending`, so it must pass the guard again at its next `start`. After a task `reopen`, a reopened W1
   is pending again while a done W2 stays done; a reopened W2 is pending and
   starts again while a done dependency still references Valid Evidence.

Record each unrun case as unqualified.
