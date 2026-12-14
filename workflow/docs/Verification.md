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
Load a disposable graph admitted by the previous producer with such a cycle,
confirm reads and unrelated mutations remain possible, and repair it by pure
dependency removals on pending items, including multiple removals when needed.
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
Coordinator decision):

```json
{"projectRoot":"<root>","taskId":"DEMO-1","expectedStateRevision":<current-stateRevision>,"command":{"type":"reopen","reason":"Resume coordinator lifecycle","targets":["task"]}}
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
A task file written by a 4.x producer (with `integrityReceipt`) fails with
`task schema is invalid` and no write.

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

The native form shows only `Approve the execution plan for <TASK-ID>?`.
Before invoking approval, the consumer displays the full effective plan:
contract, WorkItems, guards, exceptions with reasons and effects, and any
profile-drift guard sync. Workflow does not verify what was displayed.

Use the isolated setup of the previous section. On a Draft execution task with
two WorkItems (one depending on the other) and three task-design guards (one
`explicitDecision:user`, one `waivableBy:user`, one `always`/`notWaivable`):

- `task_ready` and `start` report `planApprovalRequired`; bytes and revision are
  unchanged. A research task still starts and baselines without approval.
- `{"type":"approve-plan","notApplicable":[{"guardId":"G3","reason":"..."}]}` for
  the `always` guard, an unknown or repeated guard ID, a blank reason, or a waiver
  of a `notWaivable` guard fails with no prompt and no write.
- `{"type":"approve-plan","notApplicable":[{"guardId":"G1","reason":"..."}],"waive":[{"guardId":"G2","reason":"..."}]}`
  shows the question-only form. Decline:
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
  evidence requirement is rejected; `"requirement":"coverageRequired"` is
  rejected as an unsupported requirement.
- In a Draft, removing a guard that a Decision references, directly or inside a
  `reopenTask:` target, is refused with no write; a baselined guard removal is
  refused as before.

## Compact confirmations (disposable only)

- Objective, scope, non-goal, criterion-text and WorkItem-title changes show only changed words (removed/added); invisible characters are escaped as `\uXXXX`.
- Dependency changes show only removed and added dependencies; removal shows the removed member. Warnings are retained.
- Weakening reclassification shows only changed values, reason, warning and added guards.

## Review evidence (disposable only)

Review is ordinary evidence; these are candidate instructions, not execution
evidence. Use a disposable root, distinct engineer and reviewer `agentId` owners
(for example `rebind-owner` on the implementation and review WorkItems), and pass
the matching `producerId`. Identities are asserted by the operator, not
authenticated.

1. Add `{"type":"add-guard","id":"G2","target":"workItem:W2","checkpoint":"beforeComplete","kind":"review","independent":true}`
   for review WorkItem `W2`, owned by reviewer `R`; implementation `W1` is owned
   by engineer `E`. Add `review` Evidence with `producerId` `R` and complete `W2`
   with it in `evidenceRefs`: expect success.
2. On a fresh fixture, add the same Evidence with `producerId` equal to `W2`'s
   effective owner and complete `W2` with it: expect the guard to deny
   completion with `runtime.json` bytes and `stateRevision` unchanged. Repeat
   with no `producerId`: also denied.
3. Retired surface: `tools/list` shows exactly seven tools and no
   `task_coverage`; `task_apply` rejects `track-changes` and `record-coverage`
   as unknown command types; `add-guard` with `"requirement":"coverageRequired"`
   is rejected. Each rejection persists nothing.
4. Retired persisted shapes: on disposable copies of a valid task, add a
   top-level `tracking` property, a top-level `coverage` property, a
   `certifiedBindingId`/`certifiedSnapshotId` pair on an Evidence record, or a
   guard with `"requirement":"coverageRequired"`. Each copy must fail
   `task_get`, `task_status`, `task_ready`, `task_validate`, `task_apply` and
   `task_clean` with `task schema is invalid` and no write. There is no
   migration: finish or archive such tasks with the 7.2.0 producer before
   switching, because `task_clean` fails closed on them too.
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
3. Verify a `beforeComplete` guard and a task-target guard are unchanged: they
   do not count dependency Evidence.
4. Upgrade of a blocked approved execution task. With the previous producer,
   create two execution tasks: W2 depends on W1, and an `always`/`notWaivable` G1
   as in step 1. Approve the plan, complete W1, and verify an acceptance criterion
   with the Evidence. In variant A, W1 completes with the Evidence in
   `evidenceRefs`; in variant B, it completes without refs. Verify `start` of W2
   is denied on the previous producer, and record each `runtime.json` SHA-256.
   Switch to the candidate without recreating or editing the files, then:
   - Verify `task_get` keeps the plan approval Decision, the verified criterion,
     the done W1 and the Valid Evidence. Verify reads leave the hashes unchanged.
     A `start` of W2 with a stale `expectedStateRevision` returns a revision
     conflict and leaves the hash unchanged.
   - Variant A: `task_ready` shows W2 startable and `start` succeeds.
   - Variant B: `task_ready` still shows the G1 blocker. Apply
     `apply-contract-patch` `addWorkItem` W3, then `setDependencies` W2 ->
     `[W1, W3]` (both Coordinator authority; each records a `contractRevision`
     audit Decision). Start W3, complete it with the existing Evidence in
     `evidenceRefs`, and verify `task_ready` shows W2 startable and `start`
     succeeds. Verify no Evidence was added and the approval and criterion stay
     unchanged.
5. Lifecycle: the guard is checked only at `start`. Superseding the Evidence
   after W2 started leaves W2 active; it prunes the ref from W1 and resets
   criteria that cited it. A `resume` after `wait` or `block` returns W2 to
   `pending`, so it must pass the guard again at its next `start`. After a task `reopen`, a reopened W1
   is pending again while a done W2 stays done; a reopened W2 is pending and
   starts again while a done dependency still references Valid Evidence.

Record each unrun case as unqualified.
