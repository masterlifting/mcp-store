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

Prepare the disposable project's launch catalog from an existing pinned
consumer/project catalog and its published digest. Keep that launch artifact
outside the project's `.workflow/profiles` directory, which is the
profile-definition discovery path: every top-level JSON there is parsed as a
profile definition. Do not invent a profile or calculate a new digest as a
substitute for the pinned value. Build from the repository into an isolated
candidate directory; do not invoke release scripts:

The catalog is hash-validated at launch and does not supply profile definitions.
Place any consumer profile definitions needed by these checks under the
disposable project's `.workflow/profiles`; `general` is built in and is the
default.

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
workspace boundary). Use the actual pinned catalog path and lowercase digest:

```text
dotnet exec <absolute-candidate-path>/Mcp.Workflow.dll --profile-catalog <absolute-pinned-catalog-path> --profile-catalog-sha256 <pinned-lowercase-sha256>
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
the exact ID of its definition under `.workflow/profiles`.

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
installed runtime. Use a disposable workspace, the pinned profile catalog and
digest, and attach only the candidate server to the client.

For the protected path, use the client's actual native `task_apply` confirmation
flow with a canonical operation that requires User authority. An actual
authorized operator must separately approve one request and decline another;
do not synthesize a User Decision or pass a trust flag/tool argument. On
approval, verify exactly one User Decision, exactly one state-revision increment
and the intended disposition/mutation are persisted atomically. On decline,
verify `runtime.json` is byte-identical, with no Decision/revision/disposition
change. Human approval/rejection is later operator evidence, not established by
these instructions.

On a disposable task, add a valid `beforeComplete` coverage guard with
`"waiver":"waivableBy:user"`, using the profile's approved mandate and a
configured `producerRole` with `"independent":true`. Call `waive-guard` for it
and read the native form: it must show the `Waive guard?` action, the guard id,
target and checkpoint, the coverage mandate, producer role and independence
criteria, and that the required coverage will be waived. Decline, then verify
the same revision and bytes.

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
  repeated `approve-plan` is refused, and `track-changes` without `baseRef` is
  refused (`TRACKING_BASE_REQUIRED`).
- On another task, approve with an exception for an `explicitDecision:coordinator`
  guard: the disposition counts as satisfied and the task stays readable.
- After approval, `addWorkItem`, evidence, a failed and retried verification and
  `complete-work` need no prompt; a weakening patch still asks its own
  confirmation.
- `add-guard` with `"target":"task"`, `"independent":true` and the default
  evidence requirement is rejected; a coverage guard of that shape is accepted.
- In a Draft, removing a guard that a Decision references, directly or inside a
  `reopenTask:` target, is refused with no write; a baselined guard removal is
  refused as before.

## Compact confirmations (disposable only)

- Objective, scope, non-goal, criterion-text and WorkItem-title changes show only changed words (removed/added); invisible characters are escaped as `\uXXXX`.
- Dependency changes show only removed and added dependencies; removal shows the removed member. Warnings are retained.
- Weakening reclassification shows only changed values, reason, warning and added guards.

## Review coverage (disposable only)

Use a disposable Git repository as the project root (its top level must be the
root) with a pinned launch catalog and any needed consumer profile definitions.
Use a mandate kind such as `review`. These steps are candidate instructions, not execution evidence; the
feature has no automated tests.

1. Create a task, then add a guard `{"type":"add-guard","id":"G1","target":"task","checkpoint":"beforeComplete","kind":"review","requirement":"coverageRequired"}`. Verify `start` and `task_ready` report a `trackingRequired` blocker, and that a `beforeStart` coverage guard is rejected (a `workItem:<id>` target at `beforeComplete` is accepted; see scenarios 14–20).
2. With uncommitted edits present, call `{"type":"track-changes"}`. Verify `task_coverage` shows `dirtyCount`, and that a second call with `baseRef` is rejected (`TRACKING_BASE_IMMUTABLE`). Repeat on a started task without `baseRef` (`TRACKING_BASE_REQUIRED`), on a non-repository root, and with a subdirectory root (`TRACKING_NOT_REPOSITORY`).
3. Change files: one committed, one staged, one unstaged, one untracked, one renamed with `git mv`. Verify `task_coverage` with `view: all` lists each (the rename as a deletion plus an addition), excludes `.tasks/**`, and lists an ignored file only after `includes` names it. Verify an unchanged pre-existing edit is counted as `preexistingUnchanged`, and a later edit to it is an item with `preexisting: true`.
4. Mark one file `git update-index --assume-unchanged` and verify observation fails with `TRACKING_AMBIGUOUS`; restore it.
5. Call `complete-task` after all work and acceptance are done: expect `COVERAGE_INCOMPLETE`. Submit `record-coverage` with `bindingId`, `snapshotId` and receipts copied from `task_coverage` (`contentId` as read). Verify rejection and no persistence for unknown item, wrong `contentId`, duplicate item, `notApplicable` without `reason`, a finding that is not valid Evidence, and a producer that violates `producerRole` or independence.
6. Record a complete batch, then `complete-task`: expect success. On a second fixture, edit a reviewed file before `complete-task` and expect `COVERAGE_STALE`; commit identical content and verify coverage is kept; change the contract, the profile or the guard's producer constraints, or append an `include`, and verify receipts no longer count.
7. Confirm rejected calls leave `runtime.json` bytes and `stateRevision` unchanged, and that `task_coverage` itself persists nothing.
8. Gates: with one changed file unreviewed, expect `COVERAGE_INCOMPLETE` from `add-evidence` of kind `review`, `verify` referencing that evidence, `complete-work` attaching it, and `complete-task`, each with unchanged `runtime.json`. With no baseline expect `TRACKING_REQUIRED` from the same commands. With every item reviewed and a finding Evidence referenced by a receipt, expect `add-evidence` of `review` to fail with `COVERAGE_FINDINGS_OPEN`, `complete-work` attaching only the finding to succeed (Discovery), and `add-evidence` of `review` to succeed after `supersede-evidence` of the finding.
9. Stale binding and snapshot: call `record-coverage` with a `bindingId` or `snapshotId` copied before an edit to a file, a contract change or an include append; expect `COVERAGE_STALE` with nothing persisted. Submit a receipt for an item that already has a current receipt (`COVERAGE_DUPLICATE_RECEIPT`) and an empty batch while items exist (`COVERAGE_EMPTY_BATCH`). Edit any file after a complete record and verify every earlier receipt is listed as remaining.
10. Divergence: stage a change to a file, restore the working tree to Base without unstaging, record complete coverage and expect `COVERAGE_DIVERGENT` naming that path on the clean gate while `record-coverage` and a `complete-work` that attaches only a finding still succeed. Repeat with the change committed and the working tree restored. On a repository with `core.autocrlf=true`, stage a CRLF file and verify no divergence is reported.
11. Pre-existing work: start with a modified pre-existing file, restore it to Base or delete it, and verify it is listed with `preexisting: true`. Start with an ignored file named in the first `includes` and verify an edit to it is listed.
12. Runtime includes: through `task_apply`, expect `TRACKING_INVALID_INCLUDE` for `.tasks/<ID>`, `.tasks/<ID>/runtime.json`, `.tasks/<ID>/temp`, another task's directory and a differently cased `.TASKS` form of each, and success for `.tasks/<ID>/docs` and `.tasks/<ID>/scripts`.
13. `task_coverage` with a mandate that no applicable coverage guard names must fail with `COVERAGE_NO_GUARD`; on a drifted profile or contract it must fail instead of reporting `complete`; with a finding open or a divergent path it must report `clean: false` and the matching `blockers`.

The scenarios below cover the typed review WorkItem, certification, checkpoint,
empty-scope and Git deletion behavior. Use separate disposable repositories, assign
distinct engineer and reviewer `agentId` owners (for example `rebind-owner` on the
implementation and review WorkItems), and pass the matching `producerId` and
`producerRole`. Independent identities are asserted by the operator, not
authenticated. Each expected outcome is a candidate expectation, not evidence;
record any mismatch as a producer finding rather than adjusting the expectation.

14. Typed review WorkItem (AC-002): add `{"type":"add-guard","id":"G2","target":"workItem:W2","checkpoint":"beforeComplete","kind":"review","requirement":"coverageRequired","independent":true}` for a review WorkItem `W2` and start/complete the implementation work. Directly `complete-work` `W2` with no `evidenceRefs`, with an unrelated Evidence reference and with incomplete coverage; expect `COVERAGE_INCOMPLETE`, `COVERAGE_STALE` or `COVERAGE_REVIEW_REQUIRED` as applicable, `W2` still Active, dependents not startable and `runtime.json` unchanged. With complete coverage and still no attachment, or an uncertified or unrelated attachment, expect `COVERAGE_REVIEW_REQUIRED`. Record a receipt-backed finding and expect `complete-work` attaching only that finding to succeed without a Clean verdict; the finding must still block a later Clean `add-evidence`.
15. Explicit guard and regression observation (AC-002): on a separate task without any applicable coverage guard, expect no automatic review-mandate refusal from readiness, start, evidence, verification or completion solely because review coverage is absent; other guards and gates still apply. Author an applicable WorkItem coverage guard and verify the governed review gates in scenarios 14 and 16–20 apply, including the requested producer independence.
16. Certification and staleness (AC-003): at snapshot A, with complete coverage, `add-evidence` of `review`; verify `task_get` shows `certifiedBindingId` and `certifiedSnapshotId` on that record and none on ordinary Evidence. Verify acceptance and complete the review WorkItem. Change content to snapshot B and record complete B receipts; expect `verify`, `complete-work` and `complete-task` that use the A verdict to fail with `COVERAGE_STALE`, and a verdict-free review completion to fail with `COVERAGE_REVIEW_REQUIRED`. Record a fresh verdict and fresh acceptance and expect success. Control: a commit with identical content leaves the verdict and receipts current.
17. Checkpoints (AC-004): with a certified verdict and a completed review WorkItem, change content and call `resume` on a waiting WorkItem, then repeat with ordinary `complete-work` of an unrelated WorkItem. Each accepted call should persist, in one revision, the superseded verdict, Pending criteria and a reopened review WorkItem; repeat on an already superseded stamp and expect no second reset. Repeat with unchanged content and expect no invalidation. `task_ready` before the accepted checkpoint shows persisted state only; re-read after it. Rejected commands persist nothing. Edit a file between the two observations, if the harness allows, and expect `COVERAGE_STALE`.
18. Explicit supersede (AC-003): `supersede-evidence` a certified verdict that acceptance cites together with an unrelated reference; expect the criterion to be Pending, not Verified through the unrelated reference.
19. Independence (AC-005): with distinct engineer `E` and reviewer `R` owners, expect `record-coverage` and the verdict from `R` to be accepted and the same from `E` to fail with `COVERAGE_PRODUCER_MISMATCH`. Give `R` an additional implementation WorkItem and expect `R` to be rejected. With two guards for the mandate, expect a producer to be accepted only when every guard accepts it.
20. Empty scope (AC-006): with an empty inventory (baseline taken and no change), expect `task_coverage` `complete: false`, `complete-task` or a Clean `add-evidence` to fail with `COVERAGE_INCOMPLETE`, a single empty `record-coverage` to succeed, `complete: true` thereafter, and a second empty submission to fail with `COVERAGE_DUPLICATE_RECEIPT`. After a later content change, expect the old record to be reported stale and an empty submission with items present to fail with `COVERAGE_EMPTY_BATCH`.
21. Deletion and recreation (AC-007): remove a file that exists at Base from the index (`git rm --cached`), recreate it in the working tree as an untracked file, and record complete coverage. Expect `COVERAGE_DIVERGENT` naming the path on the clean gate. Repeat with the deletion committed instead of staged. Expect `record-coverage` and a finding-only `complete-work` to still succeed. If the result differs, record the precise behavior as a known limit and regression evidence. Also verify that an unchanged pre-existing worktree file is not reported, and note that this does not prove its index or `HEAD` state.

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
   the finding. Confirm failed refs also block coverage Clean. After all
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
    back to an older pass, and open findings still block checklist and coverage
    Clean. Supersede findings and retry. Separately fill the round with retained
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
