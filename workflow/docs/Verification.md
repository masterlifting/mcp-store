# Workflow manual verification

These are operator instructions, not producer execution evidence. Use only a
disposable project root and candidate build. Do not use an active consumer
runtime, production task root, release output, or live credentials.

The integrity-receipt authentication and protected native-confirmation
qualification below is a separate operator gate. It does not authorize
installation, cutover, or activation. Existing task records and installed
runtimes remain untouched; there is no migration, recovery, rebinding, or
compatibility alias.
See [the current threat model](../README.md#current-threat-model). This narrower
workflow check does not require OS-level key isolation; producer and
installed-runtime qualification remain unverified, and removing that gate does
not qualify either one.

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

Prepare the disposable project's profile catalog from an existing pinned
consumer/project catalog and its published digest. Do not assume a new root
contains `.workflow/profiles/catalog.json`, invent a profile, or calculate a
new digest as a substitute for the pinned value. Build from the repository
into an isolated candidate directory; do not invoke release scripts:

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

Omit `profile` only if the producer's default is intended and available; to
test a selected profile, supply its exact ID from the pinned catalog.

## Compact projections

On the disposable task, call `task_status` and verify it returns only
`validation: notChecked`, `taskId`, `stateRevision`, `contractRevision`, `kind`,
`profile`, `lifecycle`, `contractState`, and fixed WorkItem progress counts.
Confirm no title/prose, history, evidence, decisions, or WorkItem tree is
included. This status read is lenient and must not mutate the task.

Call `task_ready` with no pagination arguments and verify strict registry-backed
validation plus a tree-order `pending` list. Each item contains `workItemId`,
`startable`, and typed blockers; confirm dependencies, guards, open questions,
lifecycle, and ancestor state/question cases as available in disposable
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

Complete a disposable task through normal commands, retaining its terminal
handoff and history. Approve the plan first; approval establishes the contract
baseline. Record actual evidence and verify the acceptance criterion before
completion (`add-evidence` requires `id`, `kind`, `source`, and `summary`;
`verify` takes the criterion ID and evidence refs). The command shapes are
`{"type":"start","workItemId":"W1"}`,
`{"type":"complete-work","workItemId":"W1","result":"Done","evidenceRefs":[]}`,
and `{"type":"complete-task","state":"complete","evidenceSummary":"Manual fixture complete","next":"None"}`;
read current state between writes. Once task lifecycle is `complete`, apply the
singleton task reopen without `decisionRef` (it auto-mints the matching
Coordinator decision):

```json
{"projectRoot":"<root>","taskId":"DEMO-1","expectedStateRevision":<current-stateRevision>,"command":{"type":"reopen","reason":"Resume coordinator lifecycle","targets":["task"]}}
```

Expect lifecycle `open`, previous handoff archived, all records/history
retained, `stateRevision` +1, and unchanged `contractRevision`. Then add
remediation and re-verification work using two separate `addWorkItem` patches;
make the verification item depend on the remediation item. Confirm both are
pending, completed evidence/ownership/history remain unchanged, and the
`contractRevision` is +1 per successful patch while the profile fingerprint is
unchanged. A task-only reopen does not invalidate a completion requirement;
Baselined remains Baselined. Reject mixed, duplicate, empty, nonterminal,
aborted-task, and repeated reopen requests without persistence. Targeted reopen
is still subject to its invalidation requirement and authorization. Read and
validate the reopened record, including historical reopen decision target
decoding.

Attempt an obligation/scope amendment and a Baselined WorkItem weakening without
trusted User authority; expect a fail-closed structured authority error with
required authority/remediation details. Test a mixed dependency add/drop to
confirm it is weakening. On an aborted fixture, verify singleton `task` reopen
is rejected structurally before authorization; targeted remediation followed
by re-verification is the supported composition. Do not perform a live cutover
or treat these instructions as executed verification evidence.

## Integrity and native User confirmation (disposable only)

This section qualifies the candidate only. Do not use a real project, task,
account data, or installed runtime. Use separate disposable workspace,
application-data, and profile-catalog paths outside real account data; OS-account
isolation is not required for this narrower workflow check. Resolve the effective
application-data directory without creating it; confirm it is exactly the
intended disposable location. Stop before any create/persist call if that guard
fails or is ambiguous. The key path name is
`<resolved-LocalApplicationData>/mcp-store/workflow/integrity.key`; never open,
print, copy, or otherwise inspect key bytes. Use the pinned profile catalog and
digest, and attach only the isolated candidate server to the client.

The narrower check does not require a separate key-exclusion gate. Harness
permission activation and tests remain pending; do not treat application
behavior as proof of tool exclusion or this procedure as evidence that those
permissions are active.

Using a newly created disposable task, verify routine Coordinator
operations remain prompt-free and every persisted task operation
(create/read/status/ready/validate/apply/clean/archive) authenticates before
trusting or changing state. The native tool response omits the persistence
receipt, so inspect the disposable `runtime.json` only to verify task state and
receipt behavior; do not inspect any key material. Confirm the receipt is
exactly `hmac-sha256:` followed by 64 lowercase hex characters. Its
authenticated frame is UTF-8
`Mcp.Workflow.TaskIntegrity\0` followed by four unsigned-32-bit
big-endian-length-prefixed fields: platform (`windows` or `unix`), canonical
project root, requested task ID, and canonical receipt-excluded task
payload. Verify on restart that the receipt is accepted and state is unchanged.

For the protected path, use the client's actual native `task_apply` confirmation
flow with a canonical operation that requires User authority. An actual
authorized operator must separately approve one request and decline another;
do not synthesize a User Decision, pass a trust flag/tool argument, or use a
generic signer/import API. On approval, verify exactly one User Decision,
exactly one state-revision increment, the intended disposition/mutation, and a
changed valid receipt are persisted atomically. On decline, verify signed
runtime bytes are
byte-identical, with no Decision/revision/disposition change. Perform a second,
distinct protected User operation on the same task, then restart and verify the
resulting receipt/state again; this checks continuation rather than first-sign
only behavior. Human approval/rejection is later operator evidence, not
established by these instructions. Key-exclusion evidence pertains only to the
stronger same-account claim and is not established here. Do not report OS-key
isolation as passed or infer an automatic qualification waiver from this
narrower procedure.

On a disposable task, add a valid `beforeComplete` coverage guard with
`"waiver":"waivableBy:user"`, using the profile's approved mandate and a
configured `producerRole` with `"independent":true`. Call `waive-guard` for it,
record the revision and `runtime.json` bytes, and read the native form: it must
show the `Waive guard?` action, the guard id, target and checkpoint, the coverage
mandate, producer role and independence criteria, and that the required coverage
will be waived. Decline, then verify the same revision and bytes. This check does
not approve the waiver or qualify approval behavior.

On a disposable copy of a task file that does not match the strict format,
invoke a read and verify the `task schema is invalid` error and byte-for-byte
no-write rejection.
Do not migrate, rewrite, or adopt it. Copy a valid task/runtime to a different
task ID and to a different project root in disposable locations; verify each
destination mismatch fails closed without changing either copy. Do not attempt
short-name, case, volume, or other identity rebinding.

Exercise a client without form elicitation and malformed native
responses as distinct bounded fail-closed diagnostics, with unchanged state and
no pending mutation. Workflow applies no confirmation timer. Leave one real form
unanswered for more than 120 seconds and verify the call is still pending, then
answer it: accepting the exact displayed operation must persist exactly one User
Decision and one revision increment. Separately verify that decline, dismissal,
client cancellation, closing stdin while the form is open, and a stale task
state each fail closed with unchanged runtime bytes and no stranded waiter (the
server exits at end of input and a later identical call prompts normally). Also
close stdin right after an admitted mutation and verify it commits with no stray
task-root entry (its response is not sent). The client's own tool execution limit is independent; record
the observed limit. If the client disconnects after approval, the apply may
commit without delivering its response; re-read the task rather than retrying.
Do not expose a model-controlled timeout. Record each unrun case as unqualified. No lost-key recovery, key rotation/repair, migration, archive
rebinding, release, install, live switch, or activation is part of this
procedure. Any later installation/cutover requires separate exact operator
authorization; these instructions are not that authorization.

## Plan approval (disposable only)

Use the isolated setup of the previous section. On a Draft execution task with
two WorkItems (one depending on the other) and three task-design guards (one
`explicitDecision:user`, one `waivableBy:user`, one `always`/`notWaivable`):

- `task_ready` and `start` report `planApprovalRequired`; bytes and revision are
  unchanged. A research task still starts and baselines without approval.
- `{"type":"approve-plan","notApplicable":["G3"]}` for the `always` guard, an
  unknown or repeated guard ID, or a waiver of a `notWaivable` guard fails with
  no prompt and no write.
- `{"type":"approve-plan","notApplicable":["G1"],"waive":["G2"]}` shows the
  `Approve execution plan?` form with the contract, WorkItem tree with
  dependencies, guards and both proposed exceptions. Decline: bytes unchanged.
  Change the task during an open form, then accept: stale rejection, no write.
- Accept on unchanged state: one revision increment, Baselined contract, a User
  `userDecision` on `planApproval:<taskId>`, a User `applicabilityDecision` for
  G1 and `waiverDecision` for G2 with the same `confirmationRef`, and both
  dispositions set. `start` then succeeds; a repeated `approve-plan` is refused.
- After approval, `addWorkItem`, evidence, a failed and retried verification and
  `complete-work` need no prompt; a weakening patch still asks its own
  confirmation.
- `add-guard` with `"target":"task"`, `"independent":true` and the default
  evidence requirement is rejected; a coverage guard of that shape is accepted.
- On a copy of a task baselined by the previous producer with such a guard and
  no approval: `start` reports `planApprovalRequired`; `approve-plan` asks once
  and keeps the recorded fingerprint; `removeGuard` of that guard asks its own
  `Remove guard?` confirmation and then removes it; any other baselined guard
  removal is still refused.

## Review coverage (disposable only)

Use a disposable Git repository as the project root (its top level must be the
root) with a pinned catalog whose profile defines the mandate kind (for example
`review`). These steps are candidate instructions, not execution evidence; the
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
15. Software/harness obligation (AC-002): on a `software` or `harness` profile task whose materialized `review` obligation is applicable, omit the WorkItem coverage guard. Expect a `mandateRequired` blocker from `task_ready` and a refused `start`, and `COVERAGE_NO_GUARD` from `add-evidence` of `review`, `verify` referencing it, `complete-work` and `complete-task`, including `complete-work` on already active work. Then add the guard and expect these paths to proceed to their coverage gates. On a profile without that obligation, expect no implicit mandate.
16. Certification and staleness (AC-003): at snapshot A, with complete coverage, `add-evidence` of `review`; verify `task_get` shows `certifiedBindingId` and `certifiedSnapshotId` on that record and none on ordinary Evidence. Verify acceptance and complete the review WorkItem. Change content to snapshot B and record complete B receipts; expect `verify`, `complete-work` and `complete-task` that use the A verdict to fail with `COVERAGE_STALE`, and a verdict-free review completion to fail with `COVERAGE_REVIEW_REQUIRED`. Record a fresh verdict and fresh acceptance and expect success. Control: a commit with identical content leaves the verdict and receipts current.
17. Checkpoints (AC-004): with a certified verdict and a completed review WorkItem, change content and call `resume` on a waiting WorkItem, then repeat with ordinary `complete-work` of an unrelated WorkItem. Each accepted call should persist, in one revision, the superseded verdict, Pending criteria and a reopened review WorkItem; repeat on an already superseded stamp and expect no second reset. Repeat with unchanged content and expect no invalidation. `task_ready` before the accepted checkpoint shows persisted state only; re-read after it. Rejected commands persist nothing. Edit a file between the two observations, if the harness allows, and expect `COVERAGE_STALE`.
18. Explicit supersede (AC-003): `supersede-evidence` a certified verdict that acceptance cites together with an unrelated reference; expect the criterion to be Pending, not Verified through the unrelated reference.
19. Independence (AC-005): with distinct engineer `E` and reviewer `R` owners, expect `record-coverage` and the verdict from `R` to be accepted and the same from `E` to fail with `COVERAGE_PRODUCER_MISMATCH`. Give `R` an additional implementation WorkItem and expect `R` to be rejected. With two guards for the mandate, expect a producer to be accepted only when every guard accepts it.
20. Empty scope (AC-006): with an empty inventory (baseline taken and no change), expect `task_coverage` `complete: false`, `complete-task` or a Clean `add-evidence` to fail with `COVERAGE_INCOMPLETE`, a single empty `record-coverage` to succeed, `complete: true` thereafter, and a second empty submission to fail with `COVERAGE_DUPLICATE_RECEIPT`. After a later content change, expect the old record to be reported stale and an empty submission with items present to fail with `COVERAGE_EMPTY_BATCH`.
21. Deletion and recreation (AC-007): remove a file that exists at Base from the index (`git rm --cached`), recreate it in the working tree as an untracked file, and record complete coverage. Expect `COVERAGE_DIVERGENT` naming the path on the clean gate. Repeat with the deletion committed instead of staged. Expect `record-coverage` and a finding-only `complete-work` to still succeed. If the result differs, record the precise behavior as a known limit and regression evidence. Also verify that an unchanged pre-existing worktree file is not reported, and note that this does not prove its index or `HEAD` state.

Record each unrun case as unqualified.
