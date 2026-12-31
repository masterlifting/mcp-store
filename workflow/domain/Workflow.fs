module Workflow

open System
open System.IO
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text
open System.Text.Encodings.Web
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks
open Common.CE
open Microsoft.Win32.SafeHandles

let private awaitOperational (work: Task<'T>) : Async<'T> = Async.Await work

let private awaitComplete (work: Task) : Async<unit> = Async.Await work

[<Literal>]
let InvalidTaskSchemaPrefix = "task schema is invalid"

[<Literal>]
let InvalidTaskSchemaHint = "recreate the task with the current producer"

[<Literal>]
let SuspensionRefusalPrefix = "task is suspended by blocking report"

[<Literal>]
let GeneralProfileId = "general"

[<Literal>]
let SidecarFileName = "runtime.json"

type Kind =
    | Execution
    | Research

[<RequireQualifiedAccess>]
type EvidenceKind = private EvidenceKind of string

type EvidenceSource = EvidenceSource of string

type EvidenceValidity =
    | Valid
    | Superseded of string

type Evidence = {
    Id: string
    Kind: EvidenceKind
    Source: EvidenceSource
    Subject: string option
    ProducerRole: string option
    ProducerId: string option
    Reference: string option
    Summary: string
}

type EvidenceRecord = { Evidence: Evidence; Validity: EvidenceValidity }

type AcceptanceState =
    | Pending
    | Verified of string list

type Acceptance = { Id: string; Text: string; State: AcceptanceState }

// task semantic contract has two phases. Draft absorbs ordinary
// Coordinator design; execution plan approval (or a research task's first
// StartWorkItem) establishes the baseline and records the contract fingerprint that later writes must match.
type ContractState =
    | Draft
    | Baselined

// the contract-critical semantic content that is fingerprinted.
// The canonical snapshot travels as a command payload for drift restoration; it
// is never persisted as a second writable contract.
type ContractContent = {
    Objective: string
    Scope: string
    NonGoals: string
    AcceptanceCriteria: (string * string) list
}

// Guards are the mechanically enforceable Profile/task-design policy. Only
// Applicable guards participate in satisfaction; any other disposition requires
// a matching target-bound Decision.
[<RequireQualifiedAccess>]
type MinimumAuthority =
    | CoordinatorAuthority
    | UserAuthority

type EvidenceRequirement = {
    Kind: EvidenceKind
    MinimumCount: int
    ProducerRole: string option
    RequireIndependentProducer: bool
}

// Content identity of one repository path: "<mode>:<oid>", or "absent".
type FileIdentity = { Path: string; ContentId: string }

// The latest reviewed identity of a changed path, one per evidence-kind scope and path, with the id of
// the snapshot tree that was reviewed.
type ReviewedChange = { ReviewScope: EvidenceKind; Identity: FileIdentity; Snapshot: string }

type ChangeBaseline = { Base: string; BaseBranch: string option }

type ChangeTracking = {
    Name: string
    Url: string
    Branch: string
    Baseline: ChangeBaseline
    Reviewed: ReviewedChange list
}

type ChangeBaselineRequest = { Repository: string; BaseBranch: string option }

// Snapshot is the full review snapshot ref returned by task_changes.
type ReviewSubmission = {
    Repository: string
    ReviewScope: EvidenceKind
    Snapshot: string
    Items: FileIdentity list
}

type ReviewInspection = {
    Repository: string
    ReviewScope: EvidenceKind
    SnapshotTree: string
    Path: string
    ReviewBase: string
    ContentId: string
}

type ReviewInspectionRequest = {
    TaskId: string
    Repository: string
    Scope: string
    Snapshot: string
    Path: string
    ReviewBase: string
    ContentId: string
}

// Git facts about one inventory path: its working-tree, index and HEAD identities and which comparisons contain it.
type ObservedChange = {
    Identity: FileIdentity
    IndexId: string
    HeadId: string
    Staged: bool
    Committed: bool
    Unstaged: bool
    HeadChanged: bool
}

type ChangeObservation = { Changes: ObservedChange list; Excluded: string list }

type ChecklistCriterion = { Id: string; Text: string; Files: string list }

type ChecklistOutcome =
    | Passed of evidenceRefs: string list
    | Failed of findingRefs: string list
    | NotApplicableCriterion of reason: string

type ChecklistResult = {
    CriterionId: string
    Outcome: ChecklistOutcome
    Files: FileIdentity list
    BindingId: string
    ProducerRole: string option
    ProducerId: string option
    RecordedAt: DateTimeOffset
}

type ChecklistRound = {
    WorkItemId: string
    Mandate: EvidenceKind
    Criteria: ChecklistCriterion list
    Results: ChecklistResult list
}

type ChecklistRoundStatus = {
    WorkItemId: string
    Mandate: EvidenceKind
    Missing: string list
    Stale: string list
    Failed: string list
    Assessed: int
}

type GuardRequirement =
    | EvidenceRequired of EvidenceRequirement
    | ChecklistRequired of mandate: EvidenceKind

type GuardTarget =
    | TaskTarget
    | WorkItemTarget of string

type GuardCheckpoint =
    | BeforeStart
    | BeforeComplete

type GuardOrigin =
    | ProfileMaterialized
    | TaskDesign

type ApplicabilityPolicy =
    | Always
    | ExplicitDecision of MinimumAuthority

type WaiverPolicy =
    | NotWaivable
    | WaivableBy of MinimumAuthority

[<RequireQualifiedAccess>]
type GuardDisposition =
    | Applicable
    | NotApplicable of string
    | Waived of string

type Guard = {
    Id: string
    Target: GuardTarget
    Checkpoint: GuardCheckpoint
    Origin: GuardOrigin
    Requirement: GuardRequirement
    Applicability: ApplicabilityPolicy
    Waiver: WaiverPolicy
    Disposition: GuardDisposition
}

// a ProfileMaterialized Guard paired with the ProfileGuardSpec.Key
// that materialized it. Carrying the key through the sync event lets evolve persist
// stable key provenance without changing the Guard record/wire shape, so sync
// correlates by key rather than by indistinguishable structured content.
type MaterializedGuard = { Guard: Guard; Key: string option }

// Task-design input for AddGuard; Origin is assigned by the runtime.
type GuardSpec = {
    Id: string
    Target: GuardTarget
    Checkpoint: GuardCheckpoint
    Requirement: GuardRequirement
    Applicability: ApplicabilityPolicy
    Waiver: WaiverPolicy
}

// Profiles are the primary task-design extension point. A Profile
// is task policy, never a permission grant; the capability envelope describes
// what the task may use, and mandatory policy is materialized as typed Guards.
type CapabilityEnvelope = { Required: string list; Default: string list; Allowed: string list }

type ProfileRouting = { Positive: string list; Negative: string list }

type RoleDefault = { Purpose: string; Role: string }

// A profile guard is task-class policy: it cannot reference task-specific
// WorkItem IDs, so its Target is always TaskTarget. TaskKind optionally scopes
// the obligation to one Kind; None applies it to both Kinds. Kind scoping keeps
// implementation/build/test gates out of research tasks without prose.
type ProfileGuardSpec = {
    Key: string
    Target: GuardTarget
    Checkpoint: GuardCheckpoint
    Requirement: EvidenceRequirement
    Applicability: ApplicabilityPolicy
    Waiver: WaiverPolicy
    TaskKind: Kind option
}

type ProfilePolicy = {
    Guards: ProfileGuardSpec list
    RequiredSections: string list
    RoleDefaults: RoleDefault list
}

type SemanticGuidance = { Common: string; Research: string; Execution: string }

type ProfileDefinition = {
    Id: string
    Description: string
    IdPrefix: string option
    Routing: ProfileRouting
    CapabilityEnvelope: CapabilityEnvelope
    Policy: ProfilePolicy
    SemanticGuidance: SemanticGuidance
}

// Origin records how the effective profile was formed.
type ProfileOrigin =
    | BuiltIn
    | Global
    | Project
    | Overlay

type EffectiveProfile = { Definition: ProfileDefinition; Fingerprint: string; Origin: ProfileOrigin }

// Optional-section shapes for project overlay files: an absent field retains the
// shared value; a present field must not weaken it.
type CapabilityEnvelopeOverlay = {
    Required: string list option
    Default: string list option
    Allowed: string list option
}

type ProfilePolicyOverlay = {
    Guards: ProfileGuardSpec list option
    RequiredSections: string list option
    RoleDefaults: RoleDefault list option
}

type SemanticGuidanceOverlay = { Common: string option; Research: string option; Execution: string option }

type ProfileOverlay = {
    Id: string
    Description: string option
    IdPrefix: string option
    Routing: ProfileRouting option
    CapabilityEnvelope: CapabilityEnvelopeOverlay option
    Policy: ProfilePolicyOverlay option
    SemanticGuidance: SemanticGuidanceOverlay option
}

// one explicit operation-based patch model. Runtime never judges
// fuzzy textual materiality; every mutation is a typed operation.
type AcceptanceDraft = { Id: string; Text: string }

type WorkItemDraft = { Id: string; Title: string; ParentId: string option; DependsOn: string list }

[<RequireQualifiedAccess>]
type ContractPatch =
    | AddAcceptanceCriterion of AcceptanceDraft
    | AddGuard of GuardSpec
    | RemoveGuard of string
    | UpdateAcceptanceCriterion of string * string
    | RemoveAcceptanceCriterion of string
    | SetObjective of string
    | SetScope of string
    | SetNonGoals of string
    | AddWorkItem of WorkItemDraft
    | UpdateWorkItem of string * string
    | RemoveWorkItem of string
    | SetDependencies of string * string list

// reconciliation is not a special authority path. Restoring the
// recorded canonical contract is Coordinator-authorized and fingerprint-verified;
// accepting an out-of-band rewrite is a User-authorized material change.
[<RequireQualifiedAccess>]
type ReconciliationPlan =
    | RestoreCanonicalContract of ContractContent
    | AcceptExternalContract

// durable logical work ownership. Role is the stable responsibility;
// AgentId is the optional concrete identity used to prove independent production.
// Provider/session/instance identities are never persisted as authority.
type Owner = { Role: string; AgentId: string option }

// reopening is explicit and must name the state it invalidates.
// Qualified access keeps these cases from colliding with the GuardTarget type
// and its WorkItemTarget case.
[<RequireQualifiedAccess>]
type ReopenTarget =
    | AcceptanceCriterionTarget of string
    | WorkItemTarget of string
    | GuardTarget of string
    | TaskTarget

// Terminal completion handoff prose, structurally validated only.
type TerminalHandoff = { State: string; EvidenceSummary: string; Next: string }

// Decisions are first-class provenance entities with stable IDs and typed
// authorization targets. Ordinary input is Coordinator-only; User/ProfilePolicy
// provenance is trusted only through an adapter-issued attestation.
type DecisionAuthority =
    | User
    | Coordinator
    | ProfilePolicy

type DecisionKind =
    | UserDecision
    | DesignDecision
    | Assumption
    | PolicyApplication
    | ContractRevision
    | ApplicabilityDecision
    | WaiverDecision

type DecisionTarget =
    | PlanApprovalTarget of string
    | WaiveAcceptanceTarget of string
    | GuardDispositionTarget of string
    | SkipWorkItemTarget of string
    | RequirementChangeTarget of string
    | ReopenTaskTarget of string * ReopenTarget list
    | ContractPatchTarget of string
    | WorkItemPatchTarget of string
    | QuestionResolutionTarget of string
    | ReclassificationTarget of string
    | OtherDecisionTarget of string

// Caller input; the runtime assigns Id/Authority/CreatedAt when the Decision is created.
type DecisionDraft = { Kind: DecisionKind; Targets: DecisionTarget list; Rationale: string }

type Decision = {
    Id: string
    Authority: DecisionAuthority
    Kind: DecisionKind
    Targets: DecisionTarget list
    Rationale: string
    CreatedAt: DateTimeOffset
    ConfirmationRef: string option
}

type DecisionRef = DecisionRef of string

// Fail-closed authority remediation until the trusted User-authority ingress
// exists: a blocked operation reports the exact typed authorization it needs so
// callers do not probe with add-decision, which only creates Coordinator authority.
[<RequireQualifiedAccess>]
type DecisionRefStatus =
    | Absent
    | Mismatched
    | Present

type AuthorityMetadata = {
    RequiredAuthority: MinimumAuthority
    Operation: string
    DecisionKind: DecisionKind option
    Target: DecisionTarget option
    DecisionRefStatus: DecisionRefStatus
}

// Reopen applies to a complete task and is Coordinator-authorized.
type ReopenRequest = { Reason: string; DecisionRef: DecisionRef option; Targets: ReopenTarget list }

// reclassification changes Kind and/or Profile while
// preserving history. Both fields are optional; at least one must change.
type ReclassificationRequest = { Kind: Kind option; Profile: string option; Reason: string }

// Questions are blocking domain entities. TaskWide questions stop
// every pending WorkItem and task completion; WorkItems-scoped questions stop
// only the referenced WorkItems.
type QuestionImpact =
    | TaskWide
    | WorkItems of string list

type QuestionState =
    | Open
    | Resolved of DecisionRef

type QuestionDraft = { Id: string; Text: string; Impact: QuestionImpact }

type Question = { Id: string; Text: string; Impact: QuestionImpact; State: QuestionState }

// Persisted WorkItem states; ResumeCondition/Blocker/SkipDisposition travel with
// the state instead of living as separate WorkItem fields.
type SkipDisposition =
    | Optional
    | NotApplicable
    | Waived

type ResumeCondition = ResumeCondition of string
type Blocker = Blocker of string
type ObservationRef = ObservationRef of string

type WorkItemState =
    | PendingWork
    | ActiveWork
    | WaitingWork of ResumeCondition
    | BlockedWork of Blocker
    | DoneWork
    | SkippedWork of SkipDisposition

// Readiness is derived, never persisted.
type ReadinessReason =
    | PlanApprovalRequired
    | WorkItemNotPending
    | UnmetDependency of string
    | UnmetGuard of string
    | OpenQuestion of string
    | TaskSuspended of reportId: string

type Readiness =
    | Ready
    | NotReady of ReadinessReason list

type WorkItem = {
    Id: string
    Title: string
    State: WorkItemState
    Result: string option
    AcceptanceRefs: string list
    DependsOn: string list
    // Durable logical owner; None inherits the nearest ancestor's owner.
    Owner: Owner option
    // Valid Evidence explicitly attached by completion; scope for WorkItemTarget Guards.
    EvidenceRefs: string list
    Children: WorkItem list
}

// Recursive create-time shape; DependsOn/Children are same-task only.
type WorkItemSpec = {
    Id: string
    Title: string
    DependsOn: string list
    Children: WorkItemSpec list
}

// A blocking report suspends the task until a User-authorized resume.
type Suspension = { ReportId: string; Reason: string; SuspendedAt: DateTimeOffset }

type TaskModel = {
    Id: string
    Title: string
    Created: DateTimeOffset
    Kind: Kind
    Profile: string
    ProfileFingerprint: string
    // contract-critical semantic prose plus the baseline anchor.
    Objective: string
    Scope: string
    NonGoals: string
    ContractFingerprint: string
    ContractRevision: int
    StateRevision: int
    Evidence: EvidenceRecord list
    AcceptanceCriteria: Acceptance list
    Guards: Guard list
    // stable key provenance for ProfileMaterialized Guards. Maps a
    // materialized Guard.Id to the ProfileGuardSpec.Key that produced it so sync
    // preserves/disposes by key instead of transferring identity between
    // same-content keys. Task-design guards have no entry.
    ProfileGuardKeys: Map<string, string>
    Decisions: Decision list
    Questions: Question list
    WorkItems: WorkItem list
    // current terminal handoff; superseded handoffs are retained
    // in CompletionHistory so a reopen never deletes completion prose.
    TerminalHandoff: TerminalHandoff option
    CompletionHistory: TerminalHandoff list
    Checklists: ChecklistRound list
    ChangeTracking: ChangeTracking list
    Suspension: Suspension option
}

type WorkItemCompletion = { Result: string; EvidenceRefs: string list }

type ChecklistRegistration = { WorkItemId: string; Mandate: EvidenceKind; Criteria: ChecklistCriterion list }

type ChecklistSubmission = {
    WorkItemId: string
    Mandate: EvidenceKind
    ProducerRole: string option
    ProducerId: string option
    Results: (string * ChecklistOutcome) list
}

// One guard exception proposed with the plan approval and the reason shown to the User.
type PlanException = { GuardId: string; Reason: string }

// Guard exceptions proposed with the plan approval.
type PlanExceptions = { NotApplicable: PlanException list; Waived: PlanException list }

type TaskCommand =
    | ApprovePlan of PlanExceptions
    | StartWorkItem of string
    | CompleteWorkItem of string * WorkItemCompletion
    | WaitWorkItem of string * ResumeCondition
    | BlockWorkItem of string * Blocker
    | ResumeWorkItem of string * ObservationRef option
    | RebindOwner of string * Owner * string
    | AddEvidence of Evidence
    | SupersedeEvidence of string * string
    | VerifyAcceptanceCriterion of string * string list
    | AddGuard of GuardSpec
    // AddGuard carries the caller's GuardSpec; GuardAdded is the decide-produced
    // event carrying the validated Guard (Origin/Disposition assigned by runtime).
    | GuardAdded of Guard
    // guard disposition commands carry the optional pre-existing
    // DecisionRef; GuardDispositionSet is the decide-produced event form.
    | MarkGuardNotApplicable of string * DecisionRef option
    | WaiveGuard of string * DecisionRef option
    | GuardDispositionSet of string * GuardDisposition
    // AddDecision assigns the Coordinator authority and the decision ID.
    | AddDecision of DecisionDraft
    | DecisionAdded of Decision
    | AddQuestion of QuestionDraft
    | QuestionOpened of Question
    | ResolveQuestion of string * DecisionRef
    | QuestionResolved of string * DecisionRef
    // owner rebinding event; produced by decide from RebindOwner.
    | OwnerRebound of string * Owner
    // targeted reopen command; decide normalizes it into TaskReopened.
    | ReopenTask of ReopenRequest
    // targeted reopen event; produced by decide from ReopenTask.
    | TaskReopened of ReopenRequest
    // baseline event emitted immediately before the first material
    // StartWorkItem; carries the freshly recorded contract fingerprint.
    | ContractBaselined of string
    // post-baseline contract patches may carry an optional
    // pre-existing target-bound DecisionRef; ContractPatchApplied is the
    // decide-produced event. The bool records whether the patch was baselined
    // (and therefore created contractRevision history).
    | ApplyContractPatch of ContractPatch * DecisionRef option
    | ContractPatchApplied of ContractPatch * bool
    // drift reconciliation is converted into ordinary authority
    // rules rather than bypassing them.
    | ReconcileContractDrift of ReconciliationPlan
    | ContractDriftReconciled of ReconciliationPlan
    // profile selection/reclassification and profile drift
    // reconciliation. ReclassifyTask/ReconcileProfileDrift are command forms;
    // TaskReclassified/ProfileDriftReconciled are the decide-produced events.
    | ReclassifyTask of ReclassificationRequest
    | TaskReclassified of Kind * string * string
    | ReconcileProfileDrift
    | ProfileDriftReconciled of string
    // The complete resulting ProfileMaterialized guard set for the current
    // Effective Profile, each paired with its persisted key provenance; evolve
    // replaces only profile-materialized guards and refreshes the key map.
    | ProfileGuardsSynced of MaterializedGuard list
    | CompleteTask of TerminalHandoff
    // Observed commands: they are executed only by the observer-backed apply entry,
    // which turns them into the decide-produced events below.
    | RegisterChecklist of ChecklistRegistration
    | RecordChecklistResults of ChecklistSubmission
    | ChecklistRegistered of ChecklistRound
    | ChecklistResultsRecorded of workItemId: string * mandate: EvidenceKind * results: ChecklistResult list
    // Change tracking is observed through Git before it is decided, like checklist freshness.
    | EstablishChangeBaseline of ChangeBaselineRequest
    | ChangeBaselineEstablished of ChangeTracking
    | RecordReview of ReviewSubmission
    | ReviewRecorded of repository: string * recorded: ReviewedChange list * pruned: ReviewedChange list
    // Lifts a report suspension; the command carries the resolution of the blocking report and requires User authority.
    | ResumeTask of string
    | TaskResumed

// Binding confirmation to command, revision, and requirement prevents reuse for another operation.
type internal TrustedDecisionContext = private {
    TaskId: string
    StateRevision: int
    Command: TaskCommand
    Operation: string
    Kind: DecisionKind
    Target: DecisionTarget
    ConfirmationRef: string
}

// Required capabilities the authority check compares for a reclassification; CurrentRequired is None when
// the task's profile is no longer in the registry, which the check treats as weakening.
type internal ProfileCapabilities = { CurrentRequired: string list option; TargetRequired: string list }

type internal TrustedDecisionRequest = {
    TaskId: string
    StateRevision: int
    Command: TaskCommand
    Operation: string
    Kind: DecisionKind
    Target: DecisionTarget
    // A drifted Draft includes profile guards that apply will sync.
    Task: TaskModel
    GuardAdditions: Guard list
    Capabilities: ProfileCapabilities option
    // Display uses the normalized command while binding retains the submitted command.
    Canonical: TaskCommand
    // The host incorporates this prepared-context digest and normalized root into the preview fingerprint.
    Binding: string
}

// Matching task state and command prevents stale confirmation reuse.
let internal bindTrustedDecisionRequest
    (request: TrustedDecisionRequest)
    (task: TaskModel)
    (command: TaskCommand)
    (confirmationRef: string)
    : TrustedDecisionContext option =
    if
        task.Id = request.TaskId
        && task.StateRevision = request.StateRevision
        && command = request.Command
        && not (String.IsNullOrWhiteSpace confirmationRef)
    then
        Some {
            TaskId = request.TaskId
            StateRevision = request.StateRevision
            Command = request.Command
            Operation = request.Operation
            Kind = request.Kind
            Target = request.Target
            ConfirmationRef = confirmationRef
        }
    else
        None

type RuntimeError =
    | InvalidInput of string
    | NotFound of string
    | Conflict of expected: int * actual: int
    | InvalidTransition of string
    | PersistenceFailure of string
    | AuthorityDenied of metadata: AuthorityMetadata * message: string
    | InternalFailure of string

// Only affirmative trusted-host confirmation may create a reference.
type internal TrustedConfirmationCallback = TrustedDecisionRequest -> Async<Result<string option, RuntimeError>>

// Extracts the structured authority remediation from a runtime error.
let tryAuthorityMetadata (error: RuntimeError) : AuthorityMetadata option =
    match error with
    | AuthorityDenied(metadata, _) -> Some metadata
    | _ -> None

type EvidenceDto = {
    Id: string
    Kind: string
    Source: string
    Subject: string
    ProducerRole: string
    ProducerId: string
    Reference: string
    Summary: string
    Validity: string
    SupersededReason: string
}

type AcceptanceDto = { Id: string; Text: string; State: string; EvidenceRefs: string list }

// owner is an optional nested object; absent means inherit.
type OwnerDto = { Role: string; AgentId: string }

// terminal handoff wire shape.
type TerminalHandoffDto = { State: string; EvidenceSummary: string; Next: string }

type WorkItemDto = {
    Id: string
    Title: string
    State: string
    Result: string
    AcceptanceRefs: string list
    DependsOn: string list
    EvidenceRefs: string list
    ResumeCondition: string
    Blocker: string
    SkipDisposition: string
    Owner: OwnerDto option
    Children: WorkItemDto list
}

// Guards are serialized with flat, strictly-parsed policy strings so the wire
// contract stays DTO-shaped and never exposes the domain DUs directly.
type GuardDto = {
    Id: string
    Target: string
    Checkpoint: string
    Origin: string
    Requirement: string
    EvidenceKind: string
    MinimumCount: int
    ProducerRole: string
    RequireIndependentProducer: bool
    Applicability: string
    Waiver: string
    Disposition: string
}

// Decisions and Questions use the same flat-string wire style as Guards.
type DecisionDto = {
    Id: string
    Authority: string
    Kind: string
    Targets: string list
    Rationale: string
    CreatedAt: string
    ConfirmationRef: string
}

type QuestionDto = {
    Id: string
    Text: string
    Impact: string
    WorkItems: string list
    State: string
    Resolution: string
}

type FileIdentityDto = { Path: string; ContentId: string }

type ChecklistCriterionDto = { Id: string; Text: string; Files: string list }

type ChecklistResultDto = {
    Id: string
    Outcome: string
    EvidenceRefs: string list
    Reason: string
    Files: FileIdentityDto list
    BindingId: string
    ProducerRole: string
    ProducerId: string
    RecordedAt: string
}

type ChecklistRoundDto = {
    WorkItemId: string
    Mandate: string
    Criteria: ChecklistCriterionDto list
    Results: ChecklistResultDto list
}

type ReviewedChangeDto = { ReviewScope: string; Identity: FileIdentityDto; Snapshot: string }

type ChangeBaselineDto = { Base: string; BaseBranch: string }

type ChangeTrackingDto = {
    Name: string
    Url: string
    Branch: string
    Baseline: ChangeBaselineDto
    Reviewed: ReviewedChangeDto list
}

type SuspensionDto = { ReportId: string; Reason: string; SuspendedAt: string }

type TaskDto = {
    Id: string
    Title: string
    Created: string
    Kind: string
    Profile: string
    ProfileFingerprint: string
    Objective: string
    Scope: string
    NonGoals: string
    ContractFingerprint: string
    ContractRevision: int
    StateRevision: int
    Evidence: EvidenceDto list
    AcceptanceCriteria: AcceptanceDto list
    Guards: GuardDto list
    ProfileGuardKeys: (string * string) list
    Decisions: DecisionDto list
    Questions: QuestionDto list
    WorkItems: WorkItemDto list
    TerminalHandoff: TerminalHandoffDto option
    CompletionHistory: TerminalHandoffDto list
    Checklists: ChecklistRoundDto list
    ChangeTracking: ChangeTrackingDto list
    Suspension: SuspensionDto option
}

type CreateRequest = {
    Id: string
    Title: string
    Kind: Kind
    AcceptanceCriteria: (string * string) list
    WorkItems: WorkItemSpec list
}

// Requiring trusted attestation prevents ordinary inputs from establishing User authority.

let private idRegex = Regex("^[A-Za-z]+-[0-9]+$", RegexOptions.CultureInvariant)
let private acceptanceIdRegex = Regex("^AC[0-9]+$", RegexOptions.CultureInvariant)
let private workItemIdRegex = Regex("^W[0-9]+(\\.[0-9]+)*$", RegexOptions.CultureInvariant)
let private evidenceIdRegex = Regex("^E[0-9]+$", RegexOptions.CultureInvariant)
let private guardIdRegex = Regex("^G[0-9]+$", RegexOptions.CultureInvariant)
let private decisionIdRegex = Regex("^D[0-9]+$", RegexOptions.CultureInvariant)
let private questionIdRegex = Regex("^Q[0-9]+$", RegexOptions.CultureInvariant)
let private profileIdRegex = Regex("^[a-z][a-z0-9-]*$", RegexOptions.CultureInvariant)
let private capabilityIdRegex = Regex("^[A-Za-z][A-Za-z0-9_-]*$", RegexOptions.CultureInvariant)
let private criterionIdRegex = Regex("^C[0-9]+$", RegexOptions.CultureInvariant)

let private errorMessage error =
    match error with
    | InvalidInput message -> message
    | NotFound message -> message
    | Conflict(expected, actual) -> $"state revision conflict: expected {expected}, actual {actual}"
    | InvalidTransition message -> message
    | PersistenceFailure message -> message
    | AuthorityDenied(_, message) -> message
    | InternalFailure message -> message

let private nonEmpty name value =
    if String.IsNullOrWhiteSpace value || value.Contains '\r' || value.Contains '\n' then
        Error(InvalidInput $"{name} must be a non-empty single line")
    else
        Ok(value.Trim())

let private validateId (name: string) (regex: Regex) (value: string) =
    match nonEmpty name value with
    | Error error -> Error error
    | Ok valid when regex.IsMatch valid -> Ok valid
    | Ok _ -> Error(InvalidInput $"{name} has an invalid format")

let private kindToString (kind: Kind) =
    match kind with
    | Execution -> "execution"
    | Research -> "research"

let private parseKind (value: string) : Result<Kind, RuntimeError> =
    match value with
    | "execution" -> Ok Execution
    | "research" -> Ok Research
    | _ -> Error(InvalidInput $"kind must be 'execution' or 'research'")

let internal evidenceKindToString (kind: EvidenceKind) =
    let (EvidenceKind.EvidenceKind value) = kind
    value

let internal isReviewScope kind =
    let value = evidenceKindToString kind
    value = "review"
    || value = "guardian"
    || value = "validator"
    || value.EndsWith("-review", StringComparison.Ordinal)

let parseEvidenceKind (value: string) : Result<EvidenceKind, RuntimeError> =
    let validLength = not (isNull value) && value.Length >= 1 && value.Length <= 64

    if not validLength then
        Error(InvalidInput "evidence kind must contain 1 to 64 lowercase ASCII identifier characters")
    else
        let isLetter character = character >= 'a' && character <= 'z'
        let isDigit character = character >= '0' && character <= '9'
        let mutable valid = isLetter value.[0]
        let mutable previousHyphen = false

        for index in 1 .. value.Length - 1 do
            let character = value.[index]
            let hyphen = character = '-'

            if not (isLetter character || isDigit character || (hyphen && not previousHyphen)) then
                valid <- false

            previousHyphen <- hyphen

        if valid && not previousHyphen then
            Ok(EvidenceKind.EvidenceKind value)
        else
            Error(InvalidInput "evidence kind must follow lowercase-segment identifier syntax")

let private evidenceSourceToString (EvidenceSource value) = value

let private resumeConditionToString (ResumeCondition value) = value
let private blockerToString (Blocker value) = value

let private skipDispositionToString disposition =
    match disposition with
    | Optional -> "optional"
    | NotApplicable -> "notApplicable"
    | Waived -> "waived"

let private parseSkipDisposition value =
    match value with
    | "optional" -> Ok Optional
    | "notApplicable" -> Ok NotApplicable
    | "waived" -> Ok Waived
    | _ -> Error(InvalidInput "work item skip disposition is not recognized")

let private taskId value = validateId "task id" idRegex value
let private acceptanceId value = validateId "acceptance id" acceptanceIdRegex value
let private workItemId value = validateId "work item id" workItemIdRegex value
let private evidenceId value = validateId "evidence id" evidenceIdRegex value
let private guardId value = validateId "guard id" guardIdRegex value
let private decisionId value = validateId "decision id" decisionIdRegex value
let private questionId value = validateId "question id" questionIdRegex value
let private profileId value = validateId "profile id" profileIdRegex value
let private capabilityId value = validateId "capability id" capabilityIdRegex value

let minimumAuthorityToString authority =
    match authority with
    | MinimumAuthority.CoordinatorAuthority -> "coordinator"
    | MinimumAuthority.UserAuthority -> "user"

let decisionRefStatusToString status =
    match status with
    | DecisionRefStatus.Absent -> "absent"
    | DecisionRefStatus.Mismatched -> "mismatched"
    | DecisionRefStatus.Present -> "present"

let private parseMinimumAuthority (value: string) : Result<MinimumAuthority, RuntimeError> =
    match value with
    | "coordinator" -> Ok MinimumAuthority.CoordinatorAuthority
    | "user" -> Ok MinimumAuthority.UserAuthority
    | _ -> Error(InvalidInput "minimum authority is not recognized")

let private guardTargetToString target =
    match target with
    | TaskTarget -> "task"
    | WorkItemTarget id -> $"workItem:{id}"

let parseGuardTarget (value: string) : Result<GuardTarget, RuntimeError> =
    if value = "task" then
        Ok TaskTarget
    elif value.StartsWith("workItem:", StringComparison.Ordinal) then
        value.Substring("workItem:".Length) |> workItemId |> Result.map WorkItemTarget
    else
        Error(InvalidInput "guard target must be 'task' or 'workItem:<W-id>'")

let private guardCheckpointToString checkpoint =
    match checkpoint with
    | BeforeStart -> "beforeStart"
    | BeforeComplete -> "beforeComplete"

let parseGuardCheckpoint (value: string) : Result<GuardCheckpoint, RuntimeError> =
    match value with
    | "beforeStart" -> Ok BeforeStart
    | "beforeComplete" -> Ok BeforeComplete
    | _ -> Error(InvalidInput "guard checkpoint is not recognized")

let internal guardOriginToString origin =
    match origin with
    | ProfileMaterialized -> "profileMaterialized"
    | TaskDesign -> "taskDesign"

let private parseGuardOrigin (value: string) : Result<GuardOrigin, RuntimeError> =
    match value with
    | "profileMaterialized" -> Ok ProfileMaterialized
    | "taskDesign" -> Ok TaskDesign
    | _ -> Error(InvalidInput "guard origin is not recognized")

let internal applicabilityToString policy =
    match policy with
    | Always -> "always"
    | ExplicitDecision authority -> $"explicitDecision:{minimumAuthorityToString authority}"

let parseApplicability (value: string) : Result<ApplicabilityPolicy, RuntimeError> =
    if value = "always" then
        Ok Always
    elif value.StartsWith("explicitDecision:", StringComparison.Ordinal) then
        value.Substring("explicitDecision:".Length) |> parseMinimumAuthority |> Result.map ExplicitDecision
    else
        Error(InvalidInput "guard applicability must be 'always' or 'explicitDecision:<authority>'")

let internal waiverToString policy =
    match policy with
    | NotWaivable -> "notWaivable"
    | WaivableBy authority -> $"waivableBy:{minimumAuthorityToString authority}"

let parseWaiver (value: string) : Result<WaiverPolicy, RuntimeError> =
    if value = "notWaivable" then
        Ok NotWaivable
    elif value.StartsWith("waivableBy:", StringComparison.Ordinal) then
        value.Substring("waivableBy:".Length) |> parseMinimumAuthority |> Result.map WaivableBy
    else
        Error(InvalidInput "guard waiver must be 'notWaivable' or 'waivableBy:<authority>'")

let private guardDispositionToString disposition =
    match disposition with
    | GuardDisposition.Applicable -> "applicable"
    | GuardDisposition.NotApplicable reference -> $"notApplicable:{reference}"
    | GuardDisposition.Waived reference -> $"waived:{reference}"

let private parseGuardDisposition (value: string) : Result<GuardDisposition, RuntimeError> =
    if value = "applicable" then
        Ok GuardDisposition.Applicable
    elif value.StartsWith("notApplicable:", StringComparison.Ordinal) then
        value.Substring("notApplicable:".Length) |> decisionId |> Result.map GuardDisposition.NotApplicable
    elif value.StartsWith("waived:", StringComparison.Ordinal) then
        value.Substring("waived:".Length) |> decisionId |> Result.map GuardDisposition.Waived
    else
        Error(InvalidInput "guard disposition must be 'applicable', 'notApplicable:<ref>', or 'waived:<ref>'")

let private decisionAuthorityToString authority =
    match authority with
    | User -> "user"
    | Coordinator -> "coordinator"
    | ProfilePolicy -> "profilePolicy"

let private parseDecisionAuthority (value: string) : Result<DecisionAuthority, RuntimeError> =
    match value with
    | "user" -> Ok User
    | "coordinator" -> Ok Coordinator
    | "profilePolicy" -> Ok ProfilePolicy
    | _ -> Error(InvalidInput "decision authority is not recognized")

let decisionKindToString kind =
    match kind with
    | UserDecision -> "userDecision"
    | DesignDecision -> "designDecision"
    | Assumption -> "assumption"
    | PolicyApplication -> "policyApplication"
    | ContractRevision -> "contractRevision"
    | ApplicabilityDecision -> "applicabilityDecision"
    | WaiverDecision -> "waiverDecision"

let parseDecisionKind (value: string) : Result<DecisionKind, RuntimeError> =
    match value with
    | "userDecision" -> Ok UserDecision
    | "designDecision" -> Ok DesignDecision
    | "assumption" -> Ok Assumption
    | "policyApplication" -> Ok PolicyApplication
    | "contractRevision" -> Ok ContractRevision
    | "applicabilityDecision" -> Ok ApplicabilityDecision
    | "waiverDecision" -> Ok WaiverDecision
    | _ -> Error(InvalidInput "decision kind is not recognized")

let private reopenTargetToString target =
    match target with
    | ReopenTarget.AcceptanceCriterionTarget id -> $"acceptance:{id}"
    | ReopenTarget.WorkItemTarget id -> $"workItem:{id}"
    | ReopenTarget.GuardTarget id -> $"guard:{id}"
    | ReopenTarget.TaskTarget -> "task"

let decisionTargetToString target =
    match target with
    | PlanApprovalTarget id -> $"planApproval:{id}"
    | WaiveAcceptanceTarget id -> $"waiveAcceptance:{id}"
    | GuardDispositionTarget id -> $"guardDisposition:{id}"
    | SkipWorkItemTarget id -> $"skipWorkItem:{id}"
    | RequirementChangeTarget id -> $"requirementChange:{id}"
    | ContractPatchTarget id -> $"contractPatch:{id}"
    | WorkItemPatchTarget id -> $"workItemPatch:{id}"
    | ReopenTaskTarget(taskIdText, targets) ->
        let encoded = targets |> List.map reopenTargetToString |> String.concat ";"
        $"reopenTask:{taskIdText}|{encoded}"
    | QuestionResolutionTarget id -> $"questionResolution:{id}"
    | ReclassificationTarget text -> $"reclassify:{text}"
    | OtherDecisionTarget text -> $"other:{text}"

// structured authority remediation for User-required or
// DecisionRef-bound operations. The block is additive to the error envelope so
// text-only errors render without it; the four render helpers above are the
// single source of the wire vocabulary.
let renderAuthorityMetadata (metadata: AuthorityMetadata) : JsonNode =
    let authority = JsonObject()

    authority["required"] <- (JsonValue.Create(minimumAuthorityToString metadata.RequiredAuthority) :> JsonNode)

    authority["operation"] <- (JsonValue.Create metadata.Operation :> JsonNode)

    authority["decisionKind"] <-
        match metadata.DecisionKind with
        | Some kind -> (JsonValue.Create(decisionKindToString kind) :> JsonNode)
        | None -> (null: JsonNode)

    authority["target"] <-
        match metadata.Target with
        | Some target -> (JsonValue.Create(decisionTargetToString target) :> JsonNode)
        | None -> (null: JsonNode)

    authority["decisionRefStatus"] <- (JsonValue.Create(decisionRefStatusToString metadata.DecisionRefStatus) :> JsonNode)

    authority :> JsonNode

// Reopen targets are encoded as 'acceptance:<AC-id>', 'workItem:<W-id>', or
// 'guard:<G-id>'; the domain validates id format/existence.
let parseReopenTarget (value: string) : Result<ReopenTarget, RuntimeError> =
    if value = "task" then
        Ok ReopenTarget.TaskTarget
    elif value.StartsWith("acceptance:", StringComparison.Ordinal) then
        Ok(ReopenTarget.AcceptanceCriterionTarget(value.Substring("acceptance:".Length).Trim()))
    elif value.StartsWith("workItem:", StringComparison.Ordinal) then
        Ok(ReopenTarget.WorkItemTarget(value.Substring("workItem:".Length).Trim()))
    elif value.StartsWith("guard:", StringComparison.Ordinal) then
        Ok(ReopenTarget.GuardTarget(value.Substring("guard:".Length).Trim()))
    else
        Error(InvalidInput "reopen target must be 'task', 'acceptance:<AC-id>', 'workItem:<W-id>', or 'guard:<G-id>'")

let private parseReopenTargets (value: string) =
    let parts =
        value.Split(';')
        |> Array.toList
        |> List.map (fun item -> item.Trim())
        |> List.filter (fun item -> item <> "")

    if parts.IsEmpty then
        Error(InvalidInput "reopen decision target requires at least one invalidation target")
    else
        parts
        |> List.fold
            (fun state item -> result {
                let! values = state
                let! parsed = parseReopenTarget item
                return parsed :: values
            })
            (Ok [])
        |> Result.map List.rev

// Parses the flat target string; semantic validation (id format/existence) is
// performed by the domain so command and wire inputs share one validator.
let parseDecisionTarget (value: string) : Result<DecisionTarget, RuntimeError> =
    let suffix (prefix: string) = value.Substring(prefix.Length).Trim()

    if value.StartsWith("planApproval:", StringComparison.Ordinal) then
        Ok(PlanApprovalTarget(suffix "planApproval:"))
    elif value.StartsWith("waiveAcceptance:", StringComparison.Ordinal) then
        Ok(WaiveAcceptanceTarget(suffix "waiveAcceptance:"))
    elif value.StartsWith("guardDisposition:", StringComparison.Ordinal) then
        Ok(GuardDispositionTarget(suffix "guardDisposition:"))
    elif value.StartsWith("skipWorkItem:", StringComparison.Ordinal) then
        Ok(SkipWorkItemTarget(suffix "skipWorkItem:"))
    elif value.StartsWith("requirementChange:", StringComparison.Ordinal) then
        Ok(RequirementChangeTarget(suffix "requirementChange:"))
    elif value.StartsWith("contractPatch:", StringComparison.Ordinal) then
        Ok(ContractPatchTarget(suffix "contractPatch:"))
    elif value.StartsWith("workItemPatch:", StringComparison.Ordinal) then
        Ok(WorkItemPatchTarget(suffix "workItemPatch:"))
    elif value.StartsWith("reopenTask:", StringComparison.Ordinal) then
        let rest = value.Substring("reopenTask:".Length)

        match rest.Split([| '|' |], 2) with
        | [| taskIdText; targetsText |] ->
            parseReopenTargets targetsText
            |> Result.map (fun targets -> ReopenTaskTarget(taskIdText.Trim(), targets))
        | _ -> Error(InvalidInput "reopenTask decision target must be 'reopenTask:<taskId>|<targets>'")
    elif value.StartsWith("questionResolution:", StringComparison.Ordinal) then
        Ok(QuestionResolutionTarget(suffix "questionResolution:"))
    elif value.StartsWith("reclassify:", StringComparison.Ordinal) then
        Ok(ReclassificationTarget(suffix "reclassify:"))
    elif value.StartsWith("other:", StringComparison.Ordinal) then
        Ok(OtherDecisionTarget(suffix "other:"))
    else
        Error(InvalidInput "decision target is not recognized")

let private questionImpactToString impact =
    match impact with
    | TaskWide -> "taskWide"
    | WorkItems _ -> "workItems"

let private questionStateToString state =
    match state with
    | Open -> "open"
    | Resolved _ -> "resolved"

// CLI-friendly impact parser; the domain validates the referenced WorkItems.
let parseQuestionImpact (value: string) : Result<QuestionImpact, RuntimeError> =
    if value = "taskWide" then
        Ok TaskWide
    elif value.StartsWith("workItems:", StringComparison.Ordinal) then
        let ids =
            value.Substring("workItems:".Length).Split(',')
            |> Array.toList
            |> List.map (fun item -> item.Trim())
            |> List.filter (fun item -> item <> "")

        if ids.IsEmpty then
            Error(InvalidInput "question impact 'workItems' requires at least one WorkItem")
        else
            Ok(WorkItems ids)
    else
        Error(InvalidInput "question impact must be 'taskWide' or 'workItems:<W-id,...>'")

// the canonical contract fingerprint covers Objective/Scope/Non-Goals
// and Acceptance-Criterion IDs/text in a deterministic order. Length-prefixed
// segments keep the canonical form unambiguous without escaping rules.
let private segment (value: string) = $"{value.Length}:{value}"

let private contractDomainTag = "contract"

let private canonicalContract (content: ContractContent) =
    let parts =
        [
            contractDomainTag
            content.Objective
            content.Scope
            content.NonGoals
            string content.AcceptanceCriteria.Length
        ]
        @ (content.AcceptanceCriteria |> List.collect (fun (id, text) -> [ id; text ]))

    parts |> List.map segment |> String.concat "|"

let private sha256Hex (value: string) = value |> Encoding.UTF8.GetBytes |> SHA256.HashData |> Convert.ToHexStringLower

// the fingerprint is over the canonicalized contract content, so any
// out-of-band rewrite of prose or AC text changes it while AC state does not.
let contractFingerprintOf (content: ContractContent) = sha256Hex (canonicalContract content)

let isTaskOpen (task: TaskModel) = task.TerminalHandoff.IsNone

// The fingerprint is the only phase record.
let contractStateOf (task: TaskModel) = if task.ContractFingerprint = "" then Draft else Baselined

let lifecycleName (task: TaskModel) = if isTaskOpen task then "open" else "complete"

// Every reopen path archives the current handoff exactly once.
let archiveHandoff (task: TaskModel) : TaskModel =
    match task.TerminalHandoff with
    | Some handoff -> {
        task with
            TerminalHandoff = None
            CompletionHistory = task.CompletionHistory @ [ handoff ]
      }
    | None -> task

// Relative locations the task runtime owns, plus the one path bound a checklist include shares.
[<RequireQualifiedAccess>]
module internal RepositoryLayout =
    let maxIncludeLength = 512
    let runtimeRoot = ".tasks"
    let docsDirectory = "docs"
    let scriptsDirectory = "scripts"
    let clonesDirectory = ".src"
    let gitDirectory = ".git"

[<RequireQualifiedAccess>]
module internal ChecklistCodes =
    let required = "CHECKLIST_REQUIRED"
    let invalid = "CHECKLIST_INVALID"
    let incomplete = "CHECKLIST_INCOMPLETE"
    let stale = "CHECKLIST_STALE"
    let findingsOpen = "CHECKLIST_FINDINGS_OPEN"
    let invalidInclude = "CHECKLIST_INVALID_INCLUDE"
    let observerUnavailable = "CHECKLIST_OBSERVER_UNAVAILABLE"

[<RequireQualifiedAccess>]
module internal ChecklistRules =
    let maxCriteria = 100
    let maxFiles = 32
    let maxRefs = 16
    let maxText = 1000
    let maxRounds = 50
    let maxResults = 1000
    let maxBatch = 100

[<RequireQualifiedAccess>]
module internal ChangesCodes =
    let invalid = "CHANGES_INVALID"
    let invalidBaseRef = "CHANGES_INVALID_BASE_REF"
    let baselineRequired = "CHANGES_BASELINE_REQUIRED"
    let baselineExists = "CHANGES_BASELINE_EXISTS"
    let unknownPath = "CHANGES_UNKNOWN_PATH"
    let stale = "CHANGES_STALE"
    let unreviewed = "CHANGES_UNREVIEWED"
    let noop = "CHANGES_NOOP"
    let limit = "CHANGES_LIMIT"
    let inventoryTooLarge = "CHANGES_INVENTORY_TOO_LARGE"
    let observerUnavailable = "CHANGES_OBSERVER_UNAVAILABLE"
    let gitFailed = "CHANGES_GIT_FAILED"
    let gitTimeout = "CHANGES_GIT_TIMEOUT"
    let gitUnavailable = "CHANGES_GIT_UNAVAILABLE"
    let notRepository = "CHANGES_NOT_REPOSITORY"
    let outputTooLarge = "CHANGES_OUTPUT_TOO_LARGE"
    let ambiguous = "CHANGES_AMBIGUOUS"

[<RequireQualifiedAccess>]
module internal ChangesRules =
    let maxRepositories = 16
    let maxInventory = 1000
    let maxReviewed = 2000
    let maxReviewItems = 200
    let maxBaseRefLength = 256
    let maxPageLimit = 100

// Name-based path rules shared by baseline validation and the Git observer. The secret filter is
// a conservative name check, not a content scan: matching paths are never read, hashed or recorded.
[<RequireQualifiedAccess>]
module internal ChangePaths =
    let private reservedDevices =
        set [
            "con"
            "prn"
            "aux"
            "nul"
            "com1"
            "com2"
            "com3"
            "com4"
            "com5"
            "com6"
            "com7"
            "com8"
            "com9"
            "lpt1"
            "lpt2"
            "lpt3"
            "lpt4"
            "lpt5"
            "lpt6"
            "lpt7"
            "lpt8"
            "lpt9"
        ]

    let private aliasCharacters = [| '<'; '>'; ':'; '"'; '|'; '?'; '*'; '\\' |]

    let private aliasedSegment (segment: string) =
        let stem = (segment.Split('.')[0]).TrimEnd(' ').ToLowerInvariant()

        segment.IndexOfAny aliasCharacters >= 0
        || segment.EndsWith('.')
        || segment.EndsWith(' ')
        || reservedDevices.Contains stem
        // 8.3 short names (NAME~1) can alias another file on Windows.
        || Regex.IsMatch(segment, "~[0-9]", RegexOptions.CultureInvariant)

    // Applied on every platform so a persisted path means the same thing wherever it is read.
    let safe (path: string) =
        let segments = if isNull path then [||] else path.Split('/')

        not (String.IsNullOrEmpty path)
        && not (path.StartsWith '/')
        && not (path |> Seq.exists Char.IsControl)
        && segments
           |> Array.forall (fun segment ->
               segment <> ""
               && segment <> "."
               && segment <> ".."
               && not (String.Equals(segment, RepositoryLayout.gitDirectory, StringComparison.OrdinalIgnoreCase))
               && not (aliasedSegment segment))

    let private secretDirectories =
        set [ ".ssh"; ".gnupg"; ".aws"; ".kube"; ".azure"; "secret"; "secrets"; "credential"; "credentials" ]

    let private secretNames =
        set [
            ".envrc"
            ".netrc"
            ".npmrc"
            ".pypirc"
            ".pgpass"
            ".git-credentials"
            "token"
            "tokens"
            "cookies"
            "cookies.sqlite"
            "logins.json"
            "key3.db"
            "key4.db"
            "login data"
            "web data"
            "local state"
        ]

    let private secretPrefixes = [
        ".env."
        ".env_"
        "id_rsa"
        "id_dsa"
        "id_ecdsa"
        "id_ed25519"
        "credential"
        ".credential"
        "secret"
        ".secret"
        "token."
        "tokens."
        ".token"
    ]

    let private secretSuffixes = [
        ".env"
        ".pem"
        ".key"
        ".p12"
        ".pfx"
        ".ppk"
        ".jks"
        ".keystore"
        ".kdbx"
        ".session"
        ".token"
        ".tokens"
        ".secret"
        ".secrets"
        "_token"
        "-token"
        "_secret"
        "-secret"
    ]

    let private secretFragments = [
        "credential"
        "private-key"
        "private_key"
        "privatekey"
        "sessionstore"
        "session-store"
        "session_store"
    ]

    let secretLike (path: string) =
        let segments = path.ToLowerInvariant().Split('/')
        let name = Array.last segments

        segments |> Array.exists secretDirectories.Contains
        || name = ".env"
        || secretNames.Contains name
        || secretPrefixes |> List.exists (fun prefix -> name.StartsWith(prefix, StringComparison.Ordinal))
        || secretSuffixes |> List.exists (fun suffix -> name.EndsWith(suffix, StringComparison.Ordinal))
        || secretFragments |> List.exists (fun fragment -> name.Contains(fragment, StringComparison.Ordinal))

    let runtimeState (path: string) =
        String.Equals(path.Split('/')[0], RepositoryLayout.runtimeRoot, StringComparison.OrdinalIgnoreCase)

// JSON property names and discriminator values shared by checklist rounds, file
// identities and guard requirements.
[<RequireQualifiedAccess>]
module internal WireKeys =
    let Path = "path"
    let ContentId = "contentId"
    let Snapshot = "snapshot"
    let Reason = "reason"
    let Mandate = "mandate"
    let BindingId = "bindingId"
    let ProducerRole = "producerRole"
    let ProducerId = "producerId"
    let Checklists = "checklists"
    let WorkItemId = "workItemId"
    let Criteria = "criteria"
    let Results = "results"
    let CriterionText = "text"
    let Files = "files"
    let Outcome = "outcome"
    let EvidenceRefs = "evidenceRefs"
    let RecordedAt = "recordedAt"
    let CriterionId = "id"
    let Requirement = "requirement"
    let ChangeTracking = "changeTracking"
    let Baseline = "baseline"
    let Base = "base"
    let BaseBranch = "baseBranch"
    let ChangeName = "name"
    let ChangeUrl = "url"
    let ChangeBranch = "branch"
    let Reviewed = "reviewed"
    let Scope = "scope"
    let Suspension = "suspension"
    let ReportId = "reportId"
    let SuspendedAt = "suspendedAt"

    [<Literal>]
    let EvidenceRequired = "evidenceRequired"

    [<Literal>]
    let ChecklistRequired = "checklistRequired"

    [<Literal>]
    let NotApplicable = "notApplicable"

    [<Literal>]
    let Passed = "passed"

    [<Literal>]
    let Failed = "failed"

let internal codedInput (code: string) message = InvalidInput $"{code}: {message}"

let internal codedTransition (code: string) message = InvalidTransition $"{code}: {message}"

// Review snapshots are immutable Git trees named by their object id under one ref namespace.
[<RequireQualifiedAccess>]
module internal ReviewSnapshot =
    let refPrefix = "refs/workflow/review/"

    let private treeIdPattern = Regex(@"\A([0-9a-f]{40}|[0-9a-f]{64})\z", RegexOptions.CultureInvariant)

    let validTreeId (value: string) = treeIdPattern.IsMatch value

    let refOf (treeId: string) = refPrefix + treeId

    let treeIdOf (reference: string) : Result<string, RuntimeError> =
        if
            reference.StartsWith(refPrefix, StringComparison.Ordinal)
            && validTreeId (reference.Substring refPrefix.Length)
        then
            Ok(reference.Substring refPrefix.Length)
        else
            Error(codedInput ChangesCodes.invalid $"snapshot must be a '{refPrefix}<tree id>' ref from task_changes")

let private baselineDomain = "baseline"
let private snapshotDomain = "snapshot"

let private ordinalSortBy (key: 'a -> string) (values: 'a list) =
    values |> List.sortWith (fun left right -> String.CompareOrdinal(key left, key right))

let private ordinalSorted (values: string list) = ordinalSortBy id values

let private canonicalHash (parts: string list) = parts |> List.map segment |> String.concat "|" |> sha256Hex

// A length prefix keeps adjacent lists in one hash input unambiguous.
let private counted (values: string list) = string values.Length :: values

// A checklist guard always requires one registered round, so its count is fixed.
let private requirementParts (requirement: GuardRequirement) =
    match requirement with
    | EvidenceRequired value ->
        WireKeys.EvidenceRequired,
        evidenceKindToString value.Kind,
        value.MinimumCount,
        value.ProducerRole |> Option.defaultValue "",
        value.RequireIndependentProducer
    | ChecklistRequired mandate -> WireKeys.ChecklistRequired, evidenceKindToString mandate, 1, "", false

// Evidence guards keep their historical canonical form; a checklist guard appends the requirement name.
let private requirementTag (name: string) = if name = WireKeys.ChecklistRequired then [ name ] else []

let contractContentOf (task: TaskModel) : ContractContent = {
    Objective = task.Objective
    Scope = task.Scope
    NonGoals = task.NonGoals
    AcceptanceCriteria = task.AcceptanceCriteria |> List.map (fun criterion -> criterion.Id, criterion.Text)
}

// Results lapse when the contract, profile or mandate changes.
let checklistBindingId (task: TaskModel) (mandate: EvidenceKind) =
    canonicalHash [
        "checklist"
        contractFingerprintOf (contractContentOf task)
        task.ProfileFingerprint
        evidenceKindToString mandate
    ]

// drift is only meaningful once a baseline fingerprint is recorded.
let contractDrift (task: TaskModel) : bool =
    match (contractStateOf task) with
    | Draft -> false
    | Baselined -> contractFingerprintOf (contractContentOf task) <> task.ContractFingerprint

// a post-baseline patch is authorized against a deterministic ID
// derived from its exact canonical payload, not from the revision it will create.
let private guardDomainTag = "guard"

let private canonicalGuardSpec (spec: GuardSpec) =
    let name, kind, minimumCount, producerRole, independent = requirementParts spec.Requirement

    [
        guardDomainTag
        spec.Id
        guardTargetToString spec.Target
        guardCheckpointToString spec.Checkpoint
        kind
        string minimumCount
        producerRole
        string independent
        applicabilityToString spec.Applicability
        waiverToString spec.Waiver
    ]
    @ requirementTag name
    |> List.map segment
    |> String.concat "|"

let contractPatchIdOf (patch: ContractPatch) =
    let parts =
        match patch with
        | ContractPatch.AddAcceptanceCriterion draft -> [ "addAcceptanceCriterion"; draft.Id; draft.Text ]
        | ContractPatch.AddGuard spec -> [ "addGuard"; canonicalGuardSpec spec ]
        | ContractPatch.RemoveGuard id -> [ "removeGuard"; id ]
        | ContractPatch.UpdateAcceptanceCriterion(id, text) -> [ "updateAcceptanceCriterion"; id; text ]
        | ContractPatch.RemoveAcceptanceCriterion id -> [ "removeAcceptanceCriterion"; id ]
        | ContractPatch.SetObjective text -> [ "setObjective"; text ]
        | ContractPatch.SetScope text -> [ "setScope"; text ]
        | ContractPatch.SetNonGoals text -> [ "setNonGoals"; text ]
        | ContractPatch.AddWorkItem item ->
            [
                "addWorkItem"
                item.Id
                item.Title
                item.ParentId |> Option.defaultValue ""
                item.DependsOn.Length |> string
            ]
            @ item.DependsOn
        | ContractPatch.UpdateWorkItem(id, title) -> [ "updateWorkItem"; id; title ]
        | ContractPatch.RemoveWorkItem id -> [ "removeWorkItem"; id ]
        | ContractPatch.SetDependencies(id, dependencies) -> [ "setDependencies"; id; dependencies.Length |> string ] @ dependencies

    parts |> List.map segment |> String.concat "|" |> sha256Hex

// reconciliation is authorized against a deterministic plan ID so the
// exact restore/accept payload is the security target, not the resulting revision.
let private contractReconciliationId (plan: ReconciliationPlan) =
    match plan with
    | ReconciliationPlan.RestoreCanonicalContract content -> "restore-" + contractFingerprintOf content
    | ReconciliationPlan.AcceptExternalContract -> "accept-external"

let internal collectResults values =
    values
    |> List.fold
        (fun state item -> result {
            let! collected = state
            let! value = item
            return value :: collected
        })
        (Ok [])
    |> Result.map List.rev

let private optionalNonEmpty name value =
    match value with
    | None -> Ok None
    | Some text when String.IsNullOrWhiteSpace text -> Ok None
    | Some text -> nonEmpty name text |> Result.map Some

// every effective profile uses the same content-derived
// fingerprint, including the built-in general profile.
let private profileGuardDomainTag = "pguard"

let private canonicalProfileGuard (spec: ProfileGuardSpec) = [
    profileGuardDomainTag
    spec.Key
    guardTargetToString spec.Target
    guardCheckpointToString spec.Checkpoint
    evidenceKindToString spec.Requirement.Kind
    string spec.Requirement.MinimumCount
    spec.Requirement.ProducerRole |> Option.defaultValue ""
    string spec.Requirement.RequireIndependentProducer
    applicabilityToString spec.Applicability
    waiverToString spec.Waiver
    spec.TaskKind |> Option.map kindToString |> Option.defaultValue ""
]

let private profileDomainTag = "profile"

let private canonicalProfile (profile: ProfileDefinition) =
    let routing = profile.Routing
    let envelope = profile.CapabilityEnvelope
    let policy = profile.Policy
    let guidance = profile.SemanticGuidance

    [
        profileDomainTag
        profile.Id
        profile.Description
        profile.IdPrefix |> Option.defaultValue ""
        string routing.Positive.Length
    ]
    @ routing.Positive
    @ [ string routing.Negative.Length ]
    @ routing.Negative
    @ [ string envelope.Required.Length ]
    @ envelope.Required
    @ [ string envelope.Default.Length ]
    @ envelope.Default
    @ [ string envelope.Allowed.Length ]
    @ envelope.Allowed
    @ [ string policy.Guards.Length ]
    @ (policy.Guards |> List.collect canonicalProfileGuard)
    @ [ string policy.RequiredSections.Length ]
    @ policy.RequiredSections
    @ [ string policy.RoleDefaults.Length ]
    @ (policy.RoleDefaults |> List.collect (fun role -> [ role.Purpose; role.Role ]))
    @ [ guidance.Common; guidance.Research; guidance.Execution ]
    |> List.map segment
    |> String.concat "|"
    |> sha256Hex

let private effectiveFingerprint (definition: ProfileDefinition) (origin: ProfileOrigin) = canonicalProfile definition

let private makeEffectiveProfile (definition: ProfileDefinition) (origin: ProfileOrigin) = {
    Definition = definition
    Fingerprint = effectiveFingerprint definition origin
    Origin = origin
}

let private builtinGeneralDefinition: ProfileDefinition = {
    Id = GeneralProfileId
    Description = "Fallback profile with minimal specialization."
    IdPrefix = None
    Routing = { Positive = []; Negative = [] }
    CapabilityEnvelope = { Required = []; Default = []; Allowed = [] }
    Policy = { Guards = []; RequiredSections = []; RoleDefaults = [] }
    SemanticGuidance = { Common = ""; Research = ""; Execution = "" }
}

let private builtinProfiles =
    [ makeEffectiveProfile builtinGeneralDefinition BuiltIn ]
    |> List.map (fun profile -> profile.Definition.Id, profile)
    |> Map.ofList

let private profileOriginToString origin =
    match origin with
    | BuiltIn -> "builtIn"
    | Global -> "global"
    | Project -> "project"
    | Overlay -> "overlay"

let private validateCapabilityList name values = result {
    let! valid = values |> List.map (validateId name capabilityIdRegex) |> collectResults

    if (Set.ofList valid).Count <> valid.Length then
        return! Error(InvalidInput $"{name} capabilities must be unique")

    return valid
}

// Independence is proven against a WorkItem owner; a task target has none, so the guard could never pass.
let private independentTaskGuardMessage =
    "cannot require an independent producer for the task target; target the WorkItem whose owner it must differ from"

let private validateProfileGuardSpec (spec: ProfileGuardSpec) = result {
    let! key = nonEmpty "profile guard key" spec.Key

    match spec.Target with
    | WorkItemTarget _ -> return! Error(InvalidInput $"profile guard '{key}' cannot target a specific WorkItem")
    | TaskTarget -> ()

    let value = spec.Requirement

    if value.MinimumCount < 1 then
        return! Error(InvalidInput "profile guard minimumCount must be at least 1")

    if value.RequireIndependentProducer then
        return! Error(InvalidInput $"profile guard '{key}' {independentTaskGuardMessage}")

    let! producerRole = optionalNonEmpty "profile guard producerRole" value.ProducerRole

    let requirement = { value with ProducerRole = producerRole }

    return { spec with Key = key; Requirement = requirement }
}

let private validateProfileDefinition (profile: ProfileDefinition) = result {
    let! id = profileId profile.Id
    let! description = nonEmpty "profile description" profile.Description
    let! idPrefix = optionalNonEmpty "profile idPrefix" profile.IdPrefix
    let! required = validateCapabilityList "required" profile.CapabilityEnvelope.Required
    let! defaults = validateCapabilityList "default" profile.CapabilityEnvelope.Default
    let! allowed = validateCapabilityList "allowed" profile.CapabilityEnvelope.Allowed
    let! guards = profile.Policy.Guards |> List.map validateProfileGuardSpec |> collectResults

    if (guards |> List.map _.Key |> Set.ofList).Count <> guards.Length then
        return! Error(InvalidInput "profile guard keys must be unique")

    let! requiredSections =
        profile.Policy.RequiredSections |> List.map (nonEmpty "profile required section") |> collectResults

    if (Set.ofList requiredSections).Count <> requiredSections.Length then
        return! Error(InvalidInput "profile required sections must be unique")

    let! roleDefaults =
        profile.Policy.RoleDefaults
        |> List.map (fun role -> result {
            let! purpose = nonEmpty "role default purpose" role.Purpose
            let! roleName = nonEmpty "role default role" role.Role
            return { Purpose = purpose; Role = roleName }
        })
        |> collectResults

    if (roleDefaults |> List.map _.Purpose |> Set.ofList).Count <> roleDefaults.Length then
        return! Error(InvalidInput "profile role default purposes must be unique")

    let! routingPositive =
        profile.Routing.Positive |> List.map (nonEmpty "profile routing trigger") |> collectResults

    let! routingNegative =
        profile.Routing.Negative |> List.map (nonEmpty "profile routing trigger") |> collectResults

    return {
        profile with
            Id = id
            Description = description
            IdPrefix = idPrefix
            Routing = { Positive = routingPositive; Negative = routingNegative }
            CapabilityEnvelope = { Required = required; Default = defaults; Allowed = allowed }
            Policy = {
                Guards = guards
                RequiredSections = requiredSections
                RoleDefaults = roleDefaults
            }
    }
}

let private unionList (baseList: string list) (additions: string list) =
    baseList @ (additions |> List.filter (fun value -> not (List.contains value baseList)))

let private applicabilityRank policy =
    match policy with
    | Always -> 2
    | ExplicitDecision MinimumAuthority.UserAuthority -> 1
    | ExplicitDecision MinimumAuthority.CoordinatorAuthority -> 0

let private waiverRank policy =
    match policy with
    | NotWaivable -> 2
    | WaivableBy MinimumAuthority.UserAuthority -> 1
    | WaivableBy MinimumAuthority.CoordinatorAuthority -> 0

let private strongerApplicability left right = if applicabilityRank left >= applicabilityRank right then left else right

let private strongerWaiver left right = if waiverRank left >= waiverRank right then left else right

// an overlay may add or strengthen structured policy but may not
// mechanically weaken it; a weakening overlay fails resolution.
let private mergeProfileGuard (shared: ProfileGuardSpec) (overlay: ProfileGuardSpec) = result {
    if shared.Target <> overlay.Target then
        return! Error(InvalidInput $"profile guard '{shared.Key}' overlay changes its target")

    if shared.Checkpoint <> overlay.Checkpoint then
        return! Error(InvalidInput $"profile guard '{shared.Key}' overlay changes its checkpoint")

    if shared.Requirement.Kind <> overlay.Requirement.Kind then
        return! Error(InvalidInput $"profile guard '{shared.Key}' overlay changes its evidence kind")

    let! producerRole =
        match shared.Requirement.ProducerRole, overlay.Requirement.ProducerRole with
        | Some sharedRole, Some overlayRole when sharedRole <> overlayRole ->
            Error(InvalidInput $"profile guard '{shared.Key}' overlay changes its producer role")
        | Some sharedRole, _ -> Ok(Some sharedRole)
        | None, overlayRole -> Ok overlayRole

    if applicabilityRank overlay.Applicability < applicabilityRank shared.Applicability then
        return! Error(InvalidInput $"profile guard '{shared.Key}' overlay weakens its applicability")

    if waiverRank overlay.Waiver < waiverRank shared.Waiver then
        return! Error(InvalidInput $"profile guard '{shared.Key}' overlay weakens its waiver policy")

    return {
        shared with
            Requirement = {
                shared.Requirement with
                    MinimumCount = max shared.Requirement.MinimumCount overlay.Requirement.MinimumCount
                    ProducerRole = producerRole
                    RequireIndependentProducer = shared.Requirement.RequireIndependentProducer || overlay.Requirement.RequireIndependentProducer
            }
            Applicability = strongerApplicability shared.Applicability overlay.Applicability
            Waiver = strongerWaiver shared.Waiver overlay.Waiver
    }
}

let private mergeGuardLists (shared: ProfileGuardSpec list) (overlays: ProfileGuardSpec list) =
    overlays
    |> List.fold
        (fun state overlay -> result {
            let! current = state

            match current |> List.tryFind (fun guard -> guard.Key = overlay.Key) with
            | None -> return current @ [ overlay ]
            | Some existing ->
                let! merged = mergeProfileGuard existing overlay

                return current |> List.map (fun guard -> if guard.Key = overlay.Key then merged else guard)
        })
        (Ok shared)

let private mergeProfileDefinition (shared: ProfileDefinition) (overlay: ProfileOverlay) = result {
    let! description =
        match overlay.Description with
        | Some value -> nonEmpty "profile description" value
        | None -> Ok shared.Description

    let! idPrefix =
        match overlay.IdPrefix with
        | Some value -> optionalNonEmpty "profile idPrefix" (Some value)
        | None -> Ok shared.IdPrefix

    let routing =
        match overlay.Routing with
        | None -> shared.Routing
        | Some value -> {
            Positive = unionList shared.Routing.Positive value.Positive
            Negative = unionList shared.Routing.Negative value.Negative
          }

    let envelope =
        match overlay.CapabilityEnvelope with
        | None -> shared.CapabilityEnvelope
        | Some value -> {
            Required = unionList shared.CapabilityEnvelope.Required (value.Required |> Option.defaultValue [])
            Default = value.Default |> Option.defaultValue shared.CapabilityEnvelope.Default
            Allowed = unionList shared.CapabilityEnvelope.Allowed (value.Allowed |> Option.defaultValue [])
          }

    let! policy =
        match overlay.Policy with
        | None -> Ok shared.Policy
        | Some value -> result {
            let! guards =
                match value.Guards with
                | None -> Ok shared.Policy.Guards
                | Some overlayGuards -> mergeGuardLists shared.Policy.Guards overlayGuards

            let requiredSections =
                unionList shared.Policy.RequiredSections (value.RequiredSections |> Option.defaultValue [])

            let! roleDefaults =
                match value.RoleDefaults with
                | None -> Ok shared.Policy.RoleDefaults
                | Some overlayRoles ->
                    // Same-ID overlays may add role defaults but may not
                    // rebind a purpose the shared profile already resolved.
                    overlayRoles
                    |> List.fold
                        (fun state role -> result {
                            let! current = state

                            match current |> List.tryFind (fun existing -> existing.Purpose = role.Purpose) with
                            | Some existing when existing.Role <> role.Role ->
                                return! Error(InvalidInput $"profile role default '{role.Purpose}' overlay changes its role")
                            | Some _ -> return current
                            | None -> return current @ [ role ]
                        })
                        (Ok shared.Policy.RoleDefaults)

            return {
                Guards = guards
                RequiredSections = requiredSections
                RoleDefaults = roleDefaults
            }
          }

    let guidance =
        match overlay.SemanticGuidance with
        | None -> shared.SemanticGuidance
        | Some value ->
            let replace overlayText sharedText =
                match overlayText with
                | Some text when not (String.IsNullOrWhiteSpace text) -> text
                | _ -> sharedText

            {
                Common = replace value.Common shared.SemanticGuidance.Common
                Research = replace value.Research shared.SemanticGuidance.Research
                Execution = replace value.Execution shared.SemanticGuidance.Execution
            }

    let merged = {
        shared with
            Description = description
            IdPrefix = idPrefix
            Routing = routing
            CapabilityEnvelope = envelope
            Policy = policy
            SemanticGuidance = guidance
    }

    return! validateProfileDefinition merged
}

let private definitionFromOverlay (overlay: ProfileOverlay) =
    let definition: ProfileDefinition = {
        Id = overlay.Id
        Description = overlay.Description |> Option.defaultValue ""
        IdPrefix = overlay.IdPrefix
        Routing = overlay.Routing |> Option.defaultValue { Positive = []; Negative = [] }
        CapabilityEnvelope =
            overlay.CapabilityEnvelope
            |> Option.map (fun value ->
                {
                    Required = value.Required |> Option.defaultValue []
                    Default = value.Default |> Option.defaultValue []
                    Allowed = value.Allowed |> Option.defaultValue []
                }
                : CapabilityEnvelope)
            |> Option.defaultValue { Required = []; Default = []; Allowed = [] }
        Policy =
            overlay.Policy
            |> Option.map (fun value ->
                {
                    Guards = value.Guards |> Option.defaultValue []
                    RequiredSections = value.RequiredSections |> Option.defaultValue []
                    RoleDefaults = value.RoleDefaults |> Option.defaultValue []
                }
                : ProfilePolicy)
            |> Option.defaultValue { Guards = []; RequiredSections = []; RoleDefaults = [] }
        SemanticGuidance =
            overlay.SemanticGuidance
            |> Option.map (fun value ->
                {
                    Common = value.Common |> Option.defaultValue ""
                    Research = value.Research |> Option.defaultValue ""
                    Execution = value.Execution |> Option.defaultValue ""
                }
                : SemanticGuidance)
            |> Option.defaultValue { Common = ""; Research = ""; Execution = "" }
    }

    validateProfileDefinition definition

// Both external layers use the same strict profile JSON.
module private ProfileSource =
    open System.Text.Json

    let private properties (element: JsonElement) =
        let values = element.EnumerateObject() |> Seq.toList

        let duplicate =
            values
            |> List.groupBy (fun property -> property.Name)
            |> List.tryFind (fun (_, matches) -> matches.Length > 1)

        match duplicate with
        | Some(name, _) -> Error(InvalidInput $"duplicate JSON property '{name}'")
        | None -> Ok values

    let private objectValue name (element: JsonElement) =
        if element.ValueKind <> JsonValueKind.Object then
            Error(InvalidInput $"{name} must be an object")
        else
            properties element

    let private tryProperty name (props: JsonProperty list) =
        props |> List.tryFind (fun item -> item.Name = name) |> Option.map (fun item -> item.Value)

    let private knownProperties name (allowed: string list) (props: JsonProperty list) =
        let actual = props |> List.map _.Name |> Set.ofList
        let unknown = Set.difference actual (Set.ofList allowed) |> Set.toList

        if unknown.IsEmpty then
            Ok()
        else
            Error(InvalidInput $"{name} contains unknown property '{unknown.Head}'")

    let private stringValue name (element: JsonElement) =
        if element.ValueKind <> JsonValueKind.String then
            Error(InvalidInput $"property '{name}' must be a string")
        else
            Ok(element.GetString())

    let private requiredString name (props: JsonProperty list) =
        match tryProperty name props with
        | None -> Error(InvalidInput $"property '{name}' is required")
        | Some value -> stringValue name value

    let private optionalString name (props: JsonProperty list) =
        match tryProperty name props with
        | None -> Ok None
        | Some value -> stringValue name value |> Result.map Some

    let private requiredInt name (props: JsonProperty list) =
        match tryProperty name props with
        | None -> Error(InvalidInput $"property '{name}' is required")
        | Some value ->
            match value.ValueKind with
            | JsonValueKind.Number ->
                match value.TryGetInt32() with
                | true, number -> Ok number
                | false, _ -> Error(InvalidInput $"property '{name}' must be a 32-bit integer")
            | _ -> Error(InvalidInput $"property '{name}' must be an integer")

    let private optionalBool name (props: JsonProperty list) =
        match tryProperty name props with
        | None -> Ok None
        | Some value ->
            match value.ValueKind with
            | JsonValueKind.True -> Ok(Some true)
            | JsonValueKind.False -> Ok(Some false)
            | _ -> Error(InvalidInput $"property '{name}' must be a boolean")

    let private stringList name (element: JsonElement) =
        if element.ValueKind <> JsonValueKind.Array then
            Error(InvalidInput $"property '{name}' must be an array")
        else
            element.EnumerateArray()
            |> Seq.toList
            |> List.map (fun item ->
                if item.ValueKind <> JsonValueKind.String then
                    Error(InvalidInput $"array '{name}' must contain only strings")
                else
                    Ok(item.GetString()))
            |> collectResults

    let private optionalStringList name (props: JsonProperty list) =
        match tryProperty name props with
        | None -> Ok None
        | Some value -> stringList name value |> Result.map Some

    let private parseGuard (element: JsonElement) = result {
        let! props = objectValue "profile guard" element

        do!
            knownProperties
                "profile guard"
                [
                    "key"
                    "target"
                    "checkpoint"
                    "evidenceKind"
                    "minimumCount"
                    "producerRole"
                    "requireIndependentProducer"
                    "applicability"
                    "waiver"
                    "kind"
                ]
                props

        let! key = requiredString "key" props
        let! targetText = requiredString "target" props
        let! checkpointText = requiredString "checkpoint" props
        let! kindText = requiredString "evidenceKind" props
        let! minimumCount = requiredInt "minimumCount" props
        let! producerRole = optionalString "producerRole" props
        let! independent = optionalBool "requireIndependentProducer" props
        let! applicabilityText = optionalString "applicability" props
        let! waiverText = optionalString "waiver" props
        let! taskKindText = optionalString "kind" props
        let! target = parseGuardTarget targetText
        let! checkpoint = parseGuardCheckpoint checkpointText
        let! kind = parseEvidenceKind kindText

        let! taskKind =
            match taskKindText with
            | None -> Ok None
            | Some text -> parseKind text |> Result.map Some

        let! applicability =
            match applicabilityText with
            | None -> Ok Always
            | Some text -> parseApplicability text

        let! waiver =
            match waiverText with
            | None -> Ok NotWaivable
            | Some text -> parseWaiver text

        return {
            Key = key
            Target = target
            Checkpoint = checkpoint
            Requirement = {
                Kind = kind
                MinimumCount = minimumCount
                ProducerRole = producerRole
                RequireIndependentProducer = independent |> Option.defaultValue false
            }
            Applicability = applicability
            Waiver = waiver
            TaskKind = taskKind
        }
    }

    let private parseRouting (element: JsonElement) = result {
        let! props = objectValue "routing" element
        do! knownProperties "routing" [ "positive"; "negative" ] props
        let! positive = optionalStringList "positive" props
        let! negative = optionalStringList "negative" props

        return {
            Positive = positive |> Option.defaultValue []
            Negative = negative |> Option.defaultValue []
        }
    }

    let private parseEnvelope (element: JsonElement) = result {
        let! props = objectValue "capabilityEnvelope" element
        do! knownProperties "capabilityEnvelope" [ "required"; "default"; "allowed" ] props
        let! required = optionalStringList "required" props
        let! defaults = optionalStringList "default" props
        let! allowed = optionalStringList "allowed" props
        return { Required = required; Default = defaults; Allowed = allowed }
    }

    let private parseRoleDefault (element: JsonElement) = result {
        let! props = objectValue "roleDefault" element
        do! knownProperties "roleDefault" [ "purpose"; "role" ] props
        let! purpose = requiredString "purpose" props
        let! role = requiredString "role" props
        return { Purpose = purpose; Role = role }
    }

    let private parseArrayOf name parse (props: JsonProperty list) =
        match tryProperty name props with
        | None -> Ok None
        | Some value ->
            if value.ValueKind <> JsonValueKind.Array then
                Error(InvalidInput $"property '{name}' must be an array")
            else
                value.EnumerateArray() |> Seq.toList |> List.map parse |> collectResults |> Result.map Some

    let private parsePolicy (element: JsonElement) = result {
        let! props = objectValue "policy" element
        do! knownProperties "policy" [ "guards"; "requiredSections"; "roleDefaults" ] props
        let! guards = parseArrayOf "guards" parseGuard props
        let! requiredSections = optionalStringList "requiredSections" props
        let! roleDefaults = parseArrayOf "roleDefaults" parseRoleDefault props
        return {
            Guards = guards
            RequiredSections = requiredSections
            RoleDefaults = roleDefaults
        }
    }

    let private parseGuidance (element: JsonElement) = result {
        let! props = objectValue "semanticGuidance" element
        do! knownProperties "semanticGuidance" [ "common"; "research"; "execution" ] props
        let! common = optionalString "common" props
        let! research = optionalString "research" props
        let! execution = optionalString "execution" props
        return { Common = common; Research = research; Execution = execution }
    }

    let parseOverlay (element: JsonElement) = result {
        let! props = objectValue "profile" element

        do! knownProperties "profile" [ "id"; "description"; "idPrefix"; "routing"; "capabilityEnvelope"; "policy"; "semanticGuidance" ] props

        let! id = requiredString "id" props
        let! description = optionalString "description" props
        let! idPrefix = optionalString "idPrefix" props

        let! routing =
            match tryProperty "routing" props with
            | None -> Ok None
            | Some value -> parseRouting value |> Result.map Some

        let! envelope =
            match tryProperty "capabilityEnvelope" props with
            | None -> Ok None
            | Some value -> parseEnvelope value |> Result.map Some

        let! policy =
            match tryProperty "policy" props with
            | None -> Ok None
            | Some value -> parsePolicy value |> Result.map Some

        let! guidance =
            match tryProperty "semanticGuidance" props with
            | None -> Ok None
            | Some value -> parseGuidance value |> Result.map Some

        return {
            Id = id
            Description = description
            IdPrefix = idPrefix
            Routing = routing
            CapabilityEnvelope = envelope
            Policy = policy
            SemanticGuidance = guidance
        }
    }

let private profileFileSizeLimit = 262144

// Focused acquisition boundary for one project profile: async read, then pure
// JSON parse/validation. Expected absence/parse rejection stays typed.
let private readProjectProfile layer (path: string) : Async<Result<string * ProfileOverlay, RuntimeError>> = async {
    let! textResult = async {
        try
            use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
            let buffer = Array.zeroCreate<byte>(profileFileSizeLimit + 1)
            let mutable count = 0
            let mutable finished = false

            while count < buffer.Length && not finished do
                let! read = awaitOperational (stream.ReadAsync(buffer, count, buffer.Length - count))
                if read = 0 then finished <- true else count <- count + read

            if count > profileFileSizeLimit then
                return Error(InvalidInput $"{layer} profile '{path}' exceeds the {profileFileSizeLimit} byte limit")
            else
                use contents = new MemoryStream(buffer, 0, count)
                use reader = new StreamReader(contents, Encoding.UTF8, true)
                let! text = awaitOperational (reader.ReadToEndAsync())
                return Ok text
        with
        | :? OperationCanceledException as error -> return raise error
        | :? IOException as error -> return Error(PersistenceFailure $"could not read {layer} profile '{path}': {error.Message}")
        | :? UnauthorizedAccessException as error -> return Error(PersistenceFailure $"could not read {layer} profile '{path}': {error.Message}")
    }

    match textResult with
    | Error error -> return Error error
    | Ok text ->
        try
            use document = JsonDocument.Parse text

            match ProfileSource.parseOverlay document.RootElement with
            | Error error -> return Error error
            | Ok overlay -> return Ok(path, overlay)
        with
        | :? JsonException as error -> return Error(InvalidInput $"{layer} profile '{path}' is not valid JSON: {error.Message}")
        | :? FormatException as error -> return Error(PersistenceFailure $"could not parse {layer} profile '{path}': {error.Message}")
        | :? InvalidOperationException as error -> return Error(PersistenceFailure $"could not parse {layer} profile '{path}': {error.Message}")
}

// Apply one layer in ordinal file order. Only the local directory is optional.
let private loadProfilesFrom directory origin isRequired profiles : Async<Result<Map<string, EffectiveProfile>, RuntimeError>> = async {
    if not (Directory.Exists directory) then
        if isRequired || File.Exists directory then
            return Error(InvalidInput $"profile directory '{directory}' does not exist or is not a directory")
        else
            return Ok profiles
    else
        let filesResult =
            try
                Ok(
                    Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly)
                    |> Seq.sortWith (fun left right -> String.CompareOrdinal(left, right))
                    |> Seq.toList
                )
            with
            | :? IOException as error -> Error(PersistenceFailure $"could not enumerate profiles in '{directory}': {error.Message}")
            | :? UnauthorizedAccessException as error -> Error(PersistenceFailure $"could not enumerate profiles in '{directory}': {error.Message}")

        match filesResult with
        | Error error -> return Error error
        | Ok files ->
            let layer = if origin = Global then "runtime" else "project"
            let! parsedResults = files |> List.map (readProjectProfile layer) |> Async.Sequential

            match collectResults (List.ofArray parsedResults) with
            | Error error -> return Error error
            | Ok parsed ->
                let duplicate =
                    parsed
                    |> List.map (fun (_, overlay) -> overlay.Id)
                    |> List.groupBy (fun value -> value)
                    |> List.tryFind (fun (_, matches) -> matches.Length > 1)

                match duplicate with
                | Some(id, _) -> return Error(InvalidInput $"duplicate profile id '{id}' in '{directory}'")
                | None ->
                    // Pure deterministic overlay resolution over the acquired snapshots.
                    return
                        parsed
                        |> List.fold
                            (fun state (_, overlay) -> result {
                                let! current = state

                                match Map.tryFind overlay.Id current with
                                | Some shared ->
                                    let! merged = mergeProfileDefinition shared.Definition overlay
                                    return Map.add overlay.Id (makeEffectiveProfile merged Overlay) current
                                | None ->
                                    let! definition = definitionFromOverlay overlay
                                    return Map.add overlay.Id (makeEffectiveProfile definition origin) current
                            })
                            (Ok profiles)
}

let resolveProfiles profilesDirectory root : Async<Result<Map<string, EffectiveProfile>, RuntimeError>> = async {
    let! shared =
        match profilesDirectory with
        | Some directory -> loadProfilesFrom directory Global true builtinProfiles
        | None -> async { return Ok builtinProfiles }

    match shared with
    | Error error -> return Error error
    | Ok profiles ->
        let directory = Path.Combine(Path.GetFullPath root, ".workflow", "profiles")
        return! loadProfilesFrom directory Project false profiles
}

let private nextGuardNumber (guards: Guard list) =
    guards
    |> List.choose (fun guard ->
        if guard.Id.StartsWith("G", StringComparison.Ordinal) then
            match Int32.TryParse(guard.Id.Substring 1) with
            | true, value -> Some value
            | _ -> None
        else
            None)
    |> List.fold max 0

let private guardSignature (guard: Guard) =
    let name, kind, minimumCount, producerRole, independent = requirementParts guard.Requirement

    [
        guardTargetToString guard.Target
        guardCheckpointToString guard.Checkpoint
        kind
        string minimumCount
        producerRole
        string independent
        applicabilityToString guard.Applicability
        waiverToString guard.Waiver
    ]
    @ requirementTag name
    |> String.concat "|"

// the profile guard Key is its stable policy identity. Two specs
// that share structured content but carry different keys are distinct
// obligations, so Key/TaskKind participate in the identity signature.
let private profileGuardSignature (spec: ProfileGuardSpec) =
    [
        spec.Key
        guardTargetToString spec.Target
        guardCheckpointToString spec.Checkpoint
        evidenceKindToString spec.Requirement.Kind
        string spec.Requirement.MinimumCount
        spec.Requirement.ProducerRole |> Option.defaultValue ""
        string spec.Requirement.RequireIndependentProducer
        applicabilityToString spec.Applicability
        waiverToString spec.Waiver
        spec.TaskKind |> Option.map kindToString |> Option.defaultValue ""
    ]
    |> String.concat "|"

let private profileGuardMatches (guard: Guard) (spec: ProfileGuardSpec) =
    guardSignature guard =
        ([
            guardTargetToString spec.Target
            guardCheckpointToString spec.Checkpoint
            evidenceKindToString spec.Requirement.Kind
            string spec.Requirement.MinimumCount
            spec.Requirement.ProducerRole |> Option.defaultValue ""
            string spec.Requirement.RequireIndependentProducer
            applicabilityToString spec.Applicability
            waiverToString spec.Waiver
         ]
         |> String.concat "|")

// profile guards are regenerated from the Effective Profile before
// baseline. After baseline they are synced monotonically: existing profile guards
// are never deleted and only new/stronger signatures are added. TaskKind scopes
// each spec to one Kind, so a Kind change filters which obligations materialize.
// Every persisted profile guard has explicit key provenance; keyless guards are
// rejected at the persistence boundary rather than inferred by content.
let private syncProfileGuards
    (existingGuards: Guard list)
    (existingKeys: Map<string, string>)
    (profile: EffectiveProfile)
    (kind: Kind)
    (monotonic: bool)
    : MaterializedGuard list =
    let existingProfileGuards =
        existingGuards |> List.filter (fun guard -> guard.Origin = ProfileMaterialized)

    let specs =
        profile.Definition.Policy.Guards
        |> List.filter (fun spec -> spec.TaskKind = None || spec.TaskKind = Some kind)

    let usedIds = System.Collections.Generic.HashSet<string>(existingGuards |> List.map _.Id)
    let mutable nextId = nextGuardNumber existingGuards + 1

    let allocateId () =
        let mutable candidate = $"G{nextId}"

        while usedIds.Contains candidate do
            nextId <- nextId + 1
            candidate <- $"G{nextId}"

        usedIds.Add candidate |> ignore
        nextId <- nextId + 1
        candidate

    // Each existing guard is paired with the key provenance persisted for it and
    // consumed at most once. A key match is reused only when the structured
    // content is unchanged, so a strengthened/re-scoped same-key spec still
    // materializes a new obligation instead of silently keeping the weaker guard.
    let available =
        System.Collections.Generic.List<Guard * string option>(existingProfileGuards |> List.map (fun guard -> guard, Map.tryFind guard.Id existingKeys))

    let tryReuse (spec: ProfileGuardSpec) =
        let index =
            available
            |> Seq.tryFindIndex (fun (guard, key) -> key = Some spec.Key && profileGuardMatches guard spec)

        match index with
        | None -> None
        | Some index ->
            let guard, _ = available.[index]
            available.RemoveAt index
            Some guard

    let reused, created =
        specs
        |> List.fold
            (fun (reused, created) spec ->
                match tryReuse spec with
                | Some guard -> reused @ [ { Guard = guard; Key = Some spec.Key } ], created
                | None ->
                    let guard = {
                        Id = allocateId ()
                        Target = spec.Target
                        Checkpoint = spec.Checkpoint
                        Origin = ProfileMaterialized
                        Requirement = EvidenceRequired spec.Requirement
                        Applicability = spec.Applicability
                        Waiver = spec.Waiver
                        Disposition = GuardDisposition.Applicable
                    }

                    reused, created @ [ { Guard = guard; Key = Some spec.Key } ])
            ([], [])

    if monotonic then
        // Retain every existing profile guard in place, refreshing the key assigned
        // to guards matched to a current spec and keeping persisted keys otherwise.
        let assigned =
            reused |> List.map (fun materialized -> materialized.Guard.Id, materialized.Key) |> Map.ofList

        let retained =
            existingProfileGuards
            |> List.map (fun guard ->
                let key =
                    match Map.tryFind guard.Id assigned with
                    | Some assignedKey -> assignedKey
                    | None -> Map.tryFind guard.Id existingKeys

                { Guard = guard; Key = key })

        retained @ created
    else
        reused @ created

// a baselined Profile change may proceed under Coordinator
// authority only when it does not weaken the capability envelope.
let private profileWeakening (current: EffectiveProfile) (target: EffectiveProfile) =
    let targetRequired = target.Definition.CapabilityEnvelope.Required

    current.Definition.CapabilityEnvelope.Required
    |> List.exists (fun capability -> not (List.contains capability targetRequired))

// effective capabilities are required + applicable defaults +
// the explicitly activated subset of allowed.
let effectiveCapabilities (profile: EffectiveProfile) (activated: string list) =
    let envelope = profile.Definition.CapabilityEnvelope

    let selected = activated |> List.filter (fun capability -> List.contains capability envelope.Allowed)

    (envelope.Required @ envelope.Default @ selected) |> List.distinct

let profileSummary (profile: EffectiveProfile) =
    let definition = profile.Definition
    {|
        id = definition.Id
        description = definition.Description
        fingerprint = profile.Fingerprint
        origin = profileOriginToString profile.Origin
        routing = {|
            positive = definition.Routing.Positive
            negative = definition.Routing.Negative
        |}
    |}

let profileDetails (profile: EffectiveProfile) =
    let definition = profile.Definition
    let envelope = definition.CapabilityEnvelope
    let policy = definition.Policy
    let guidance = definition.SemanticGuidance
    {|
        summary = profileSummary profile
        idPrefix = definition.IdPrefix |> Option.defaultValue null
        capabilityEnvelope = {|
            required = envelope.Required
            ``default`` = envelope.Default
            allowed = envelope.Allowed
        |}
        policy = {|
            guards =
                policy.Guards
                |> List.map (fun guard -> {|
                    key = guard.Key
                    target = guardTargetToString guard.Target
                    checkpoint = guardCheckpointToString guard.Checkpoint
                    evidenceKind = evidenceKindToString guard.Requirement.Kind
                    minimumCount = guard.Requirement.MinimumCount
                    producerRole = guard.Requirement.ProducerRole |> Option.defaultValue null
                    requireIndependentProducer = guard.Requirement.RequireIndependentProducer
                    applicability = applicabilityToString guard.Applicability
                    waiver = waiverToString guard.Waiver
                    kind = guard.TaskKind |> Option.map kindToString |> Option.defaultValue null
                |})
            requiredSections = policy.RequiredSections
            roleDefaults = policy.RoleDefaults |> List.map (fun role -> {| purpose = role.Purpose; role = role.Role |})
        |}
        semanticGuidance = {|
            common = guidance.Common
            research = guidance.Research
            execution = guidance.Execution
        |}
    |}

module private Dto =
    let private acceptanceDto (acceptance: Acceptance) =
        let state, evidenceRefs =
            match acceptance.State with
            | Pending -> "pending", []
            | Verified refs -> "verified", refs

        {
            Id = acceptance.Id
            Text = acceptance.Text
            State = state
            EvidenceRefs = evidenceRefs
        }

    let private evidenceDto (record: EvidenceRecord) =
        let validity, supersededReason =
            match record.Validity with
            | Valid -> "valid", ""
            | Superseded reason -> "superseded", reason

        {
            Id = record.Evidence.Id
            Kind = evidenceKindToString record.Evidence.Kind
            Source = evidenceSourceToString record.Evidence.Source
            Subject = record.Evidence.Subject |> Option.defaultValue ""
            ProducerRole = record.Evidence.ProducerRole |> Option.defaultValue ""
            ProducerId = record.Evidence.ProducerId |> Option.defaultValue ""
            Reference = record.Evidence.Reference |> Option.defaultValue ""
            Summary = record.Evidence.Summary
            Validity = validity
            SupersededReason = supersededReason
        }

    let private ownerDto (owner: Owner) = { Role = owner.Role; AgentId = owner.AgentId |> Option.defaultValue "" }

    let private handoffDto (handoff: TerminalHandoff) = {
        State = handoff.State
        EvidenceSummary = handoff.EvidenceSummary
        Next = handoff.Next
    }

    let rec private workItemDto (workItem: WorkItem) =
        let state, resumeCondition, blocker, skipDisposition =
            match workItem.State with
            | PendingWork -> "pending", "", "", ""
            | ActiveWork -> "active", "", "", ""
            | WaitingWork condition -> "waiting", resumeConditionToString condition, "", ""
            | BlockedWork value -> "blocked", "", blockerToString value, ""
            | DoneWork -> "done", "", "", ""
            | SkippedWork disposition -> "skipped", "", "", skipDispositionToString disposition

        {
            Id = workItem.Id
            Title = workItem.Title
            State = state
            // Non-Task Result field: this is the WorkItemDto record payload.
            Result = workItem.Result |> Option.defaultValue ""
            AcceptanceRefs = workItem.AcceptanceRefs
            DependsOn = workItem.DependsOn
            EvidenceRefs = workItem.EvidenceRefs
            ResumeCondition = resumeCondition
            Blocker = blocker
            SkipDisposition = skipDisposition
            Owner = workItem.Owner |> Option.map ownerDto
            Children = workItem.Children |> List.map workItemDto
        }

    let private guardDto (guard: Guard) =
        let requirementName, evidenceKind, minimumCount, producerRole, requireIndependentProducer =
            requirementParts guard.Requirement

        {
            Id = guard.Id
            Target = guardTargetToString guard.Target
            Checkpoint = guardCheckpointToString guard.Checkpoint
            Origin = guardOriginToString guard.Origin
            Requirement = requirementName
            EvidenceKind = evidenceKind
            MinimumCount = minimumCount
            ProducerRole = producerRole
            RequireIndependentProducer = requireIndependentProducer
            Applicability = applicabilityToString guard.Applicability
            Waiver = waiverToString guard.Waiver
            Disposition = guardDispositionToString guard.Disposition
        }

    let private decisionDto (decision: Decision) = {
        Id = decision.Id
        Authority = decisionAuthorityToString decision.Authority
        Kind = decisionKindToString decision.Kind
        Targets = decision.Targets |> List.map decisionTargetToString
        Rationale = decision.Rationale
        CreatedAt = decision.CreatedAt.ToString("O")
        ConfirmationRef = decision.ConfirmationRef |> Option.defaultValue ""
    }

    let private questionDto (question: Question) =
        let impact, workItems =
            match question.Impact with
            | TaskWide -> "taskWide", []
            | WorkItems ids -> "workItems", ids

        let state, resolution =
            match question.State with
            | Open -> "open", ""
            | Resolved(DecisionRef id) -> "resolved", id

        {
            Id = question.Id
            Text = question.Text
            Impact = impact
            WorkItems = workItems
            State = state
            Resolution = resolution
        }

    let private checklistDto (round: ChecklistRound) : ChecklistRoundDto =
        let criteria =
            round.Criteria
            |> List.map (fun criterion -> ({ Id = criterion.Id; Text = criterion.Text; Files = criterion.Files }: ChecklistCriterionDto))

        let results =
            round.Results
            |> List.map (fun result ->
                let outcome, evidenceRefs, reason =
                    match result.Outcome with
                    | Passed refs -> "passed", refs, ""
                    | Failed refs -> "failed", refs, ""
                    | NotApplicableCriterion text -> "notApplicable", [], text

                ({
                    Id = result.CriterionId
                    Outcome = outcome
                    EvidenceRefs = evidenceRefs
                    Reason = reason
                    Files =
                        result.Files
                        |> List.map (fun (identity: FileIdentity) -> ({ Path = identity.Path; ContentId = identity.ContentId }: FileIdentityDto))
                    BindingId = result.BindingId
                    ProducerRole = result.ProducerRole |> Option.defaultValue ""
                    ProducerId = result.ProducerId |> Option.defaultValue ""
                    RecordedAt = result.RecordedAt.ToString("O")
                }
                : ChecklistResultDto))

        ({
            WorkItemId = round.WorkItemId
            Mandate = evidenceKindToString round.Mandate
            Criteria = criteria
            Results = results
        }
        : ChecklistRoundDto)

    let private fileIdentityDto (identity: FileIdentity) : FileIdentityDto = { Path = identity.Path; ContentId = identity.ContentId }

    let private changeTrackingDto (tracking: ChangeTracking) : ChangeTrackingDto =
        let baseline = tracking.Baseline

        {
            Name = tracking.Name
            Url = tracking.Url
            Branch = tracking.Branch
            Baseline =
                ({
                    Base = baseline.Base
                    BaseBranch = baseline.BaseBranch |> Option.defaultValue ""
                }
                : ChangeBaselineDto)
            Reviewed =
                tracking.Reviewed
                |> List.map (fun (entry: ReviewedChange) ->
                    ({
                        ReviewScope = evidenceKindToString entry.ReviewScope
                        Identity = fileIdentityDto entry.Identity
                        Snapshot = entry.Snapshot
                    }
                    : ReviewedChangeDto))
        }

    let fromDomain (task: TaskModel) = {
        Id = task.Id
        Title = task.Title
        Created = task.Created.ToString("O")
        Kind = kindToString task.Kind
        Profile = task.Profile
        ProfileFingerprint = task.ProfileFingerprint
        Objective = task.Objective
        Scope = task.Scope
        NonGoals = task.NonGoals
        ContractFingerprint = task.ContractFingerprint
        ContractRevision = task.ContractRevision
        StateRevision = task.StateRevision
        Evidence = task.Evidence |> List.map evidenceDto
        AcceptanceCriteria = task.AcceptanceCriteria |> List.map acceptanceDto
        Guards = task.Guards |> List.map guardDto
        ProfileGuardKeys = task.ProfileGuardKeys |> Map.toList
        Decisions = task.Decisions |> List.map decisionDto
        Questions = task.Questions |> List.map questionDto
        WorkItems = task.WorkItems |> List.map workItemDto
        TerminalHandoff = task.TerminalHandoff |> Option.map handoffDto
        CompletionHistory = task.CompletionHistory |> List.map handoffDto
        Checklists = task.Checklists |> List.map checklistDto
        ChangeTracking = task.ChangeTracking |> List.map changeTrackingDto
        Suspension =
            task.Suspension
            |> Option.map (fun suspension -> {
                ReportId = suspension.ReportId
                Reason = suspension.Reason
                SuspendedAt = suspension.SuspendedAt.ToString("O")
            })
    }

    let private writeString (writer: Utf8JsonWriter) (name: string) (value: string) = writer.WriteString(name, value)

    let rec private writeWorkItem (writer: Utf8JsonWriter) (item: WorkItemDto) =
        writer.WriteStartObject()
        writeString writer "id" item.Id
        writeString writer "title" item.Title
        writeString writer "state" item.State
        // Non-Task Result field: this is the WorkItemDto record payload.
        writeString writer "result" item.Result
        writer.WriteStartArray "acceptanceRefs"
        item.AcceptanceRefs |> List.iter (fun value -> writer.WriteStringValue(value))
        writer.WriteEndArray()
        writer.WriteStartArray "dependsOn"
        item.DependsOn |> List.iter (fun value -> writer.WriteStringValue(value))
        writer.WriteEndArray()

        writer.WriteStartArray "evidenceRefs"
        item.EvidenceRefs |> List.iter (fun value -> writer.WriteStringValue(value))
        writer.WriteEndArray()

        if item.ResumeCondition <> "" then
            writeString writer "resumeCondition" item.ResumeCondition
        if item.Blocker <> "" then
            writeString writer "blocker" item.Blocker
        if item.SkipDisposition <> "" then
            writeString writer "skipDisposition" item.SkipDisposition

        match item.Owner with
        | Some owner ->
            writer.WriteStartObject "owner"
            writeString writer "role" owner.Role
            writeString writer "agentId" owner.AgentId
            writer.WriteEndObject()
        | None -> ()

        writer.WriteStartArray "children"
        item.Children |> List.iter (writeWorkItem writer)
        writer.WriteEndArray()
        writer.WriteEndObject()

    let private writeJson (options: JsonWriterOptions) (dto: TaskDto) =
        use stream = new MemoryStream()
        use writer = new Utf8JsonWriter(stream, options)
        writer.WriteStartObject()
        writeString writer "id" dto.Id
        writeString writer "title" dto.Title
        writeString writer "created" dto.Created
        writeString writer "kind" dto.Kind
        writeString writer "profile" dto.Profile
        writeString writer "profileFingerprint" dto.ProfileFingerprint
        writeString writer "objective" dto.Objective
        writeString writer "scope" dto.Scope
        writeString writer "nonGoals" dto.NonGoals
        writeString writer "contractFingerprint" dto.ContractFingerprint
        writer.WriteNumber("contractRevision", dto.ContractRevision)
        writer.WriteNumber("stateRevision", dto.StateRevision)
        writer.WriteStartArray "evidence"
        for record in dto.Evidence do
            writer.WriteStartObject()
            writeString writer "id" record.Id
            writeString writer "kind" record.Kind
            writeString writer "source" record.Source
            writeString writer "subject" record.Subject
            writeString writer "producerRole" record.ProducerRole
            writeString writer "producerId" record.ProducerId
            writeString writer "reference" record.Reference
            writeString writer "summary" record.Summary
            writeString writer "validity" record.Validity
            writeString writer "supersededReason" record.SupersededReason
            writer.WriteEndObject()
        writer.WriteEndArray()
        writer.WriteStartArray "acceptanceCriteria"
        for criterion in dto.AcceptanceCriteria do
            writer.WriteStartObject()
            writeString writer "id" criterion.Id
            writeString writer "text" criterion.Text
            writeString writer "state" criterion.State
            writer.WriteStartArray "evidenceRefs"
            criterion.EvidenceRefs |> List.iter (fun value -> writer.WriteStringValue(value))
            writer.WriteEndArray()
            writer.WriteEndObject()
        writer.WriteEndArray()
        writer.WriteStartArray "guards"
        for guard in dto.Guards do
            writer.WriteStartObject()
            writeString writer "id" guard.Id
            writeString writer "target" guard.Target
            writeString writer "checkpoint" guard.Checkpoint
            writeString writer "origin" guard.Origin
            writeString writer "requirement" guard.Requirement
            writeString writer "evidenceKind" guard.EvidenceKind
            writer.WriteNumber("minimumCount", guard.MinimumCount)
            writeString writer "producerRole" guard.ProducerRole
            writer.WriteBoolean("requireIndependentProducer", guard.RequireIndependentProducer)
            writeString writer "applicability" guard.Applicability
            writeString writer "waiver" guard.Waiver
            writeString writer "disposition" guard.Disposition
            writer.WriteEndObject()
        writer.WriteEndArray()
        writer.WriteStartObject "profileGuardKeys"
        for (guardIdText, key) in dto.ProfileGuardKeys do
            writeString writer guardIdText key
        writer.WriteEndObject()
        writer.WriteStartArray "decisions"
        for decision in dto.Decisions do
            writer.WriteStartObject()
            writeString writer "id" decision.Id
            writeString writer "authority" decision.Authority
            writeString writer "kind" decision.Kind
            writer.WriteStartArray "targets"
            decision.Targets |> List.iter (fun value -> writer.WriteStringValue(value))
            writer.WriteEndArray()
            writeString writer "rationale" decision.Rationale
            writeString writer "createdAt" decision.CreatedAt
            writeString writer "confirmationRef" decision.ConfirmationRef
            writer.WriteEndObject()
        writer.WriteEndArray()
        writer.WriteStartArray "questions"
        for question in dto.Questions do
            writer.WriteStartObject()
            writeString writer "id" question.Id
            writeString writer "text" question.Text
            writeString writer "impact" question.Impact
            if question.Impact = "workItems" then
                writer.WriteStartArray "workItems"
                question.WorkItems |> List.iter (fun value -> writer.WriteStringValue(value))
                writer.WriteEndArray()
            writer.WriteString("state", question.State)
            if question.State = "resolved" then
                writeString writer "resolution" question.Resolution
            writer.WriteEndObject()
        writer.WriteEndArray()
        writer.WriteStartArray "workItems"
        dto.WorkItems |> List.iter (writeWorkItem writer)
        writer.WriteEndArray()

        match dto.TerminalHandoff with
        | Some handoff ->
            writer.WriteStartObject "terminalHandoff"
            writeString writer "state" handoff.State
            writeString writer "evidenceSummary" handoff.EvidenceSummary
            writeString writer "next" handoff.Next
            writer.WriteEndObject()
        | None -> ()

        writer.WriteStartArray "completionHistory"

        for handoff in dto.CompletionHistory do
            writer.WriteStartObject()
            writeString writer "state" handoff.State
            writeString writer "evidenceSummary" handoff.EvidenceSummary
            writeString writer "next" handoff.Next
            writer.WriteEndObject()

        writer.WriteEndArray()

        let writeStrings (name: string) (values: string list) =
            writer.WriteStartArray name
            values |> List.iter (fun value -> writer.WriteStringValue(value))
            writer.WriteEndArray()

        let writeIfPresent name (value: string) =
            if value <> "" then
                writeString writer name value

        if not dto.Checklists.IsEmpty then
            writer.WriteStartArray WireKeys.Checklists

            for round in dto.Checklists do
                writer.WriteStartObject()
                writeString writer WireKeys.WorkItemId round.WorkItemId
                writeString writer WireKeys.Mandate round.Mandate
                writer.WriteStartArray WireKeys.Criteria

                for criterion in round.Criteria do
                    writer.WriteStartObject()
                    writeString writer WireKeys.CriterionId criterion.Id
                    writeString writer WireKeys.CriterionText criterion.Text
                    writeStrings WireKeys.Files criterion.Files
                    writer.WriteEndObject()

                writer.WriteEndArray()
                writer.WriteStartArray WireKeys.Results

                for result in round.Results do
                    writer.WriteStartObject()
                    writeString writer WireKeys.CriterionId result.Id
                    writeString writer WireKeys.Outcome result.Outcome
                    writeStrings WireKeys.EvidenceRefs result.EvidenceRefs
                    writeIfPresent WireKeys.Reason result.Reason
                    writer.WriteStartArray WireKeys.Files

                    for identity in result.Files do
                        writer.WriteStartObject()
                        writeString writer WireKeys.Path identity.Path
                        writeString writer WireKeys.ContentId identity.ContentId
                        writer.WriteEndObject()

                    writer.WriteEndArray()
                    writeString writer WireKeys.BindingId result.BindingId
                    writeIfPresent WireKeys.ProducerRole result.ProducerRole
                    writeIfPresent WireKeys.ProducerId result.ProducerId
                    writeString writer WireKeys.RecordedAt result.RecordedAt
                    writer.WriteEndObject()

                writer.WriteEndArray()
                writer.WriteEndObject()

            writer.WriteEndArray()

        if not dto.ChangeTracking.IsEmpty then
            writer.WriteStartArray WireKeys.ChangeTracking
            for tracking in dto.ChangeTracking do
                writer.WriteStartObject()
                writeString writer WireKeys.ChangeName tracking.Name
                writeString writer WireKeys.ChangeUrl tracking.Url
                writeString writer WireKeys.ChangeBranch tracking.Branch
                writer.WriteStartObject WireKeys.Baseline
                writeString writer WireKeys.Base tracking.Baseline.Base
                writeIfPresent WireKeys.BaseBranch tracking.Baseline.BaseBranch
                writer.WriteEndObject()
                writer.WriteStartArray WireKeys.Reviewed

                for entry in tracking.Reviewed do
                    writer.WriteStartObject()
                    writeString writer WireKeys.Scope entry.ReviewScope
                    writeString writer WireKeys.Path entry.Identity.Path
                    writeString writer WireKeys.ContentId entry.Identity.ContentId
                    writeString writer WireKeys.Snapshot entry.Snapshot
                    writer.WriteEndObject()

                writer.WriteEndArray()
                writer.WriteEndObject()
            writer.WriteEndArray()

        match dto.Suspension with
        | Some suspension ->
            writer.WriteStartObject WireKeys.Suspension
            writeString writer WireKeys.ReportId suspension.ReportId
            writeString writer WireKeys.Reason suspension.Reason
            writeString writer WireKeys.SuspendedAt suspension.SuspendedAt
            writer.WriteEndObject()
        | None -> ()

        writer.WriteEndObject()
        writer.Flush()
        Encoding.UTF8.GetString(stream.ToArray())

    let toCanonicalJson dto = writeJson (JsonWriterOptions(Indented = true)) dto

    let toJson dto =
        writeJson (JsonWriterOptions(Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping)) dto

    let private properties (element: JsonElement) =
        let values = element.EnumerateObject() |> Seq.toList
        let duplicate =
            values
            |> List.groupBy (fun property -> property.Name)
            |> List.tryFind (fun (_, matches) -> matches.Length > 1)

        match duplicate with
        | Some(name, _) -> Error(InvalidInput $"duplicate JSON property '{name}'")
        | None -> Ok values

    let private objectValue (name: string) (element: JsonElement) =
        if element.ValueKind <> JsonValueKind.Object then
            Error(InvalidInput $"{name} must be an object")
        else
            properties element

    let private exactProperties (name: string) (expected: string list) (actual: JsonProperty list) =
        let actualNames = actual |> List.map (fun property -> property.Name) |> Set.ofList
        let expectedNames = Set.ofList expected
        let unknown = Set.difference actualNames expectedNames |> Set.toList
        let missing = Set.difference expectedNames actualNames |> Set.toList

        if not unknown.IsEmpty then
            Error(InvalidInput $"{name} contains unknown property '{unknown.Head}'")
        elif not missing.IsEmpty then
            Error(InvalidInput $"{name} is missing property '{missing.Head}'")
        else
            Ok()

    // Same strictness as exactProperties, but the optional set may be absent.
    let private propertiesWithin (name: string) (required: string list) (optional: string list) (actual: JsonProperty list) =
        let actualNames = actual |> List.map (fun property -> property.Name) |> Set.ofList
        let allowed = Set.ofList (required @ optional)
        let requiredNames = Set.ofList required
        let unknown = Set.difference actualNames allowed |> Set.toList
        let missing = Set.difference requiredNames actualNames |> Set.toList

        if not unknown.IsEmpty then
            Error(InvalidInput $"{name} contains unknown property '{unknown.Head}'")
        elif not missing.IsEmpty then
            Error(InvalidInput $"{name} is missing property '{missing.Head}'")
        else
            Ok()

    let private property (name: string) (properties: JsonProperty list) =
        properties |> List.find (fun item -> item.Name = name) |> fun item -> item.Value

    let private tryProperty (name: string) (properties: JsonProperty list) =
        properties |> List.tryFind (fun item -> item.Name = name) |> Option.map (fun item -> item.Value)

    let private stringProperty (name: string) (properties: JsonProperty list) =
        let value = property name properties
        if value.ValueKind <> JsonValueKind.String then
            Error(InvalidInput $"property '{name}' must be a string")
        else
            Ok(value.GetString())

    let private optionalStringProperty (name: string) (properties: JsonProperty list) =
        match tryProperty name properties with
        | None -> Ok ""
        | Some value ->
            if value.ValueKind <> JsonValueKind.String then
                Error(InvalidInput $"property '{name}' must be a string")
            else
                Ok(value.GetString())

    let private intProperty (name: string) (properties: JsonProperty list) =
        let value = property name properties
        match value.ValueKind with
        | JsonValueKind.Number ->
            match value.TryGetInt32() with
            | true, number -> Ok number
            | false, _ -> Error(InvalidInput $"property '{name}' must be a 32-bit integer")
        | _ -> Error(InvalidInput $"property '{name}' must be an integer")

    let private arrayProperty (name: string) (properties: JsonProperty list) =
        let value = property name properties
        if value.ValueKind <> JsonValueKind.Array then
            Error(InvalidInput $"property '{name}' must be an array")
        else
            Ok(value.EnumerateArray() |> Seq.toList)

    let private boolProperty (name: string) (properties: JsonProperty list) =
        let value = property name properties
        match value.ValueKind with
        | JsonValueKind.True -> Ok true
        | JsonValueKind.False -> Ok false
        | _ -> Error(InvalidInput $"property '{name}' must be a boolean")

    let private stringsProperty (name: string) (properties: JsonProperty list) =
        arrayProperty name properties
        |> Result.bind (fun values ->
            values
            |> List.map (fun value ->
                if value.ValueKind <> JsonValueKind.String then
                    Error(InvalidInput $"array '{name}' must contain only strings")
                else
                    Ok(value.GetString()))
            |> collectResults)

    let private optionalStringsProperty (name: string) (properties: JsonProperty list) =
        match tryProperty name properties with
        | None -> Ok []
        | Some _ -> stringsProperty name properties

    // Profile guard key provenance travels as a JSON object of Guard-id -> key.
    let private stringMapProperty (name: string) (props: JsonProperty list) =
        match tryProperty name props with
        | None -> Ok []
        | Some value when value.ValueKind <> JsonValueKind.Object -> Error(InvalidInput $"property '{name}' must be an object")
        | Some value ->
            match properties value with
            | Error error -> Error error
            | Ok entries ->
                entries
                |> List.map (fun property ->
                    if property.Value.ValueKind <> JsonValueKind.String then
                        Error(InvalidInput $"property '{name}' values must be strings")
                    else
                        Ok(property.Name, property.Value.GetString()))
                |> collectResults

    let private parseOwner element : Result<OwnerDto, RuntimeError> = result {
        let! props = objectValue "owner" element
        do! propertiesWithin "owner" [ "role" ] [ "agentId" ] props
        let! role = stringProperty "role" props
        let! agentId = optionalStringProperty "agentId" props
        return { Role = role; AgentId = agentId }
    }

    let private parseHandoff element : Result<TerminalHandoffDto, RuntimeError> = result {
        let! props = objectValue "terminal handoff" element
        do! exactProperties "terminal handoff" [ "state"; "evidenceSummary"; "next" ] props
        let! state = stringProperty "state" props
        let! evidenceSummary = stringProperty "evidenceSummary" props
        let! next = stringProperty "next" props
        return { State = state; EvidenceSummary = evidenceSummary; Next = next }
    }

    let private parseEvidence element = result {
        let! props = objectValue "evidence record" element
        do!
            propertiesWithin
                "evidence record"
                [
                    "id"
                    "kind"
                    "source"
                    "subject"
                    "producerRole"
                    "producerId"
                    "reference"
                    "summary"
                    "validity"
                    "supersededReason"
                ]
                []
                props
        let! id = stringProperty "id" props
        let! kind = stringProperty "kind" props
        let! source = stringProperty "source" props
        let! subject = stringProperty "subject" props
        let! producerRole = stringProperty "producerRole" props
        let! producerId = stringProperty "producerId" props
        let! reference = stringProperty "reference" props
        let! summary = stringProperty "summary" props
        let! validity = stringProperty "validity" props
        let! supersededReason = stringProperty "supersededReason" props
        return {
            Id = id
            Kind = kind
            Source = source
            Subject = subject
            ProducerRole = producerRole
            ProducerId = producerId
            Reference = reference
            Summary = summary
            Validity = validity
            SupersededReason = supersededReason
        }
    }

    let private parseAcceptance element = result {
        let! props = objectValue "acceptance criterion" element
        do! exactProperties "acceptance criterion" [ "id"; "text"; "state"; "evidenceRefs" ] props
        let! id = stringProperty "id" props
        let! text = stringProperty "text" props
        let! state = stringProperty "state" props
        let! evidenceRefs = stringsProperty "evidenceRefs" props
        return { Id = id; Text = text; State = state; EvidenceRefs = evidenceRefs }
    }

    let private parseGuard element = result {
        let! props = objectValue "guard" element

        do!
            exactProperties
                "guard"
                [
                    "id"
                    "target"
                    "checkpoint"
                    "origin"
                    "requirement"
                    "evidenceKind"
                    "minimumCount"
                    "producerRole"
                    "requireIndependentProducer"
                    "applicability"
                    "waiver"
                    "disposition"
                ]
                props

        let! id = stringProperty "id" props
        let! target = stringProperty "target" props
        let! checkpoint = stringProperty "checkpoint" props
        let! origin = stringProperty "origin" props
        let! requirement = stringProperty "requirement" props

        // The persisted requirement set is closed; a retired requirement is a schema error.
        do!
            if requirement = WireKeys.EvidenceRequired || requirement = WireKeys.ChecklistRequired then
                Ok()
            else
                Error(InvalidInput $"guard '{id}' has an unknown requirement '{requirement}'")

        let! evidenceKind = stringProperty "evidenceKind" props
        let! minimumCount = intProperty "minimumCount" props
        let! producerRole = stringProperty "producerRole" props
        let! requireIndependentProducer = boolProperty "requireIndependentProducer" props
        let! applicability = stringProperty "applicability" props
        let! waiver = stringProperty "waiver" props
        let! disposition = stringProperty "disposition" props
        return {
            Id = id
            Target = target
            Checkpoint = checkpoint
            Origin = origin
            Requirement = requirement
            EvidenceKind = evidenceKind
            MinimumCount = minimumCount
            ProducerRole = producerRole
            RequireIndependentProducer = requireIndependentProducer
            Applicability = applicability
            Waiver = waiver
            Disposition = disposition
        }
    }

    let private parseDecision element = result {
        let! props = objectValue "decision" element

        do! exactProperties "decision" [ "id"; "authority"; "kind"; "targets"; "rationale"; "createdAt"; "confirmationRef" ] props

        let! id = stringProperty "id" props
        let! authority = stringProperty "authority" props
        let! kind = stringProperty "kind" props
        let! targets = stringsProperty "targets" props
        let! rationale = stringProperty "rationale" props
        let! createdAt = stringProperty "createdAt" props
        let! confirmationRef = stringProperty "confirmationRef" props
        return {
            Id = id
            Authority = authority
            Kind = kind
            Targets = targets
            Rationale = rationale
            CreatedAt = createdAt
            ConfirmationRef = confirmationRef
        }
    }

    let private parseQuestion element = result {
        let! props = objectValue "question" element
        do! propertiesWithin "question" [ "id"; "text"; "impact"; "state" ] [ "workItems"; "resolution" ] props
        let! id = stringProperty "id" props
        let! text = stringProperty "text" props
        let! impact = stringProperty "impact" props
        let! workItems = optionalStringsProperty "workItems" props
        let! state = stringProperty "state" props
        let! resolution = optionalStringProperty "resolution" props
        return {
            Id = id
            Text = text
            Impact = impact
            WorkItems = workItems
            State = state
            Resolution = resolution
        }
    }

    let rec private parseWorkItem element = result {
        let! props = objectValue "work item" element

        do!
            propertiesWithin
                "work item"
                [ "id"; "title"; "state"; "result"; "acceptanceRefs"; "dependsOn"; "evidenceRefs"; "children" ]
                [ "resumeCondition"; "blocker"; "skipDisposition"; "owner" ]
                props

        let! id = stringProperty "id" props
        let! title = stringProperty "title" props
        let! state = stringProperty "state" props
        let! result = stringProperty "result" props
        let! acceptanceRefs = stringsProperty "acceptanceRefs" props
        let! dependsOn = optionalStringsProperty "dependsOn" props
        let! evidenceRefs = optionalStringsProperty "evidenceRefs" props
        let! resumeCondition = optionalStringProperty "resumeCondition" props
        let! blocker = optionalStringProperty "blocker" props
        let! skipDisposition = optionalStringProperty "skipDisposition" props
        let! owner =
            match tryProperty "owner" props with
            | None -> Ok None
            | Some element -> parseOwner element |> Result.map Some
        let! childrenJson = arrayProperty "children" props
        let! children = childrenJson |> List.map parseWorkItem |> collectResults
        return {
            Id = id
            Title = title
            State = state
            Result = result
            AcceptanceRefs = acceptanceRefs
            DependsOn = dependsOn
            EvidenceRefs = evidenceRefs
            ResumeCondition = resumeCondition
            Blocker = blocker
            SkipDisposition = skipDisposition
            Owner = owner
            Children = children
        }
    }

    let private parseFileIdentity element : Result<FileIdentityDto, RuntimeError> = result {
        let! props = objectValue "file identity" element
        do! exactProperties "file identity" [ WireKeys.Path; WireKeys.ContentId ] props
        let! path = stringProperty WireKeys.Path props
        let! contentId = stringProperty WireKeys.ContentId props
        return { Path = path; ContentId = contentId }
    }

    let private parseChecklistCriterion element : Result<ChecklistCriterionDto, RuntimeError> = result {
        let! props = objectValue "checklist criterion" element
        do! propertiesWithin "checklist criterion" [ WireKeys.CriterionId; WireKeys.CriterionText; WireKeys.Files ] [] props
        let! id = stringProperty WireKeys.CriterionId props
        let! text = stringProperty WireKeys.CriterionText props
        let! files = stringsProperty WireKeys.Files props
        return ({ Id = id; Text = text; Files = files }: ChecklistCriterionDto)
    }

    let private parseChecklistResult element : Result<ChecklistResultDto, RuntimeError> = result {
        let! props = objectValue "checklist result" element

        do!
            propertiesWithin
                "checklist result"
                [
                    WireKeys.CriterionId
                    WireKeys.Outcome
                    WireKeys.EvidenceRefs
                    WireKeys.Files
                    WireKeys.BindingId
                    WireKeys.RecordedAt
                ]
                [ WireKeys.Reason; WireKeys.ProducerRole; WireKeys.ProducerId ]
                props

        let! id = stringProperty WireKeys.CriterionId props
        let! outcome = stringProperty WireKeys.Outcome props
        let! evidenceRefs = stringsProperty WireKeys.EvidenceRefs props
        let! reason = optionalStringProperty WireKeys.Reason props
        let! filesJson = arrayProperty WireKeys.Files props
        let! files = filesJson |> List.map parseFileIdentity |> collectResults
        let! bindingId = stringProperty WireKeys.BindingId props
        let! producerRole = optionalStringProperty WireKeys.ProducerRole props
        let! producerId = optionalStringProperty WireKeys.ProducerId props
        let! recordedAt = stringProperty WireKeys.RecordedAt props

        return
            ({
                Id = id
                Outcome = outcome
                EvidenceRefs = evidenceRefs
                Reason = reason
                Files = files
                BindingId = bindingId
                ProducerRole = producerRole
                ProducerId = producerId
                RecordedAt = recordedAt
            }
            : ChecklistResultDto)
    }

    let private parseChecklistRound element : Result<ChecklistRoundDto, RuntimeError> = result {
        let! props = objectValue "checklist round" element
        do! propertiesWithin "checklist round" [ WireKeys.WorkItemId; WireKeys.Mandate; WireKeys.Criteria; WireKeys.Results ] [] props
        let! workItemId = stringProperty WireKeys.WorkItemId props
        let! mandate = stringProperty WireKeys.Mandate props
        let! criteriaJson = arrayProperty WireKeys.Criteria props
        let! criteria = criteriaJson |> List.map parseChecklistCriterion |> collectResults
        let! resultsJson = arrayProperty WireKeys.Results props
        let! results = resultsJson |> List.map parseChecklistResult |> collectResults
        return
            ({
                WorkItemId = workItemId
                Mandate = mandate
                Criteria = criteria
                Results = results
            }
            : ChecklistRoundDto)
    }

    let private parseChangeBaseline element : Result<ChangeBaselineDto, RuntimeError> = result {
        let! props = objectValue "change baseline" element
        do! propertiesWithin "change baseline" [ WireKeys.Base ] [ WireKeys.BaseBranch ] props
        let! baseOid = stringProperty WireKeys.Base props
        let! baseBranch = optionalStringProperty WireKeys.BaseBranch props
        return ({ Base = baseOid; BaseBranch = baseBranch }: ChangeBaselineDto)
    }

    let private parseReviewedChange element : Result<ReviewedChangeDto, RuntimeError> = result {
        let! props = objectValue "reviewed change" element
        do! exactProperties "reviewed change" [ WireKeys.Scope; WireKeys.Path; WireKeys.ContentId; WireKeys.Snapshot ] props
        let! scope = stringProperty WireKeys.Scope props
        let! path = stringProperty WireKeys.Path props
        let! contentId = stringProperty WireKeys.ContentId props
        let! snapshot = stringProperty WireKeys.Snapshot props

        return
            ({
                ReviewScope = scope
                Identity = { Path = path; ContentId = contentId }
                Snapshot = snapshot
            }
            : ReviewedChangeDto)
    }

    let private parseChangeTracking element : Result<ChangeTrackingDto, RuntimeError> = result {
        let! props = objectValue "change tracking" element
        do!
            exactProperties
                "change tracking"
                [
                    WireKeys.ChangeName
                    WireKeys.ChangeUrl
                    WireKeys.ChangeBranch
                    WireKeys.Baseline
                    WireKeys.Reviewed
                ]
                props
        let! name = stringProperty WireKeys.ChangeName props
        let! url = stringProperty WireKeys.ChangeUrl props
        let! branch = stringProperty WireKeys.ChangeBranch props
        let! baseline = parseChangeBaseline (property WireKeys.Baseline props)
        let! reviewedJson = arrayProperty WireKeys.Reviewed props
        let! reviewed = reviewedJson |> List.map parseReviewedChange |> collectResults
        return
            ({
                Name = name
                Url = url
                Branch = branch
                Baseline = baseline
                Reviewed = reviewed
            }
            : ChangeTrackingDto)
    }

    let private parseSuspension element : Result<SuspensionDto, RuntimeError> = result {
        let! props = objectValue "suspension" element
        do! exactProperties "suspension" [ WireKeys.ReportId; WireKeys.Reason; WireKeys.SuspendedAt ] props
        let! reportId = stringProperty WireKeys.ReportId props
        let! reason = stringProperty WireKeys.Reason props
        let! suspendedAt = stringProperty WireKeys.SuspendedAt props
        return { ReportId = reportId; Reason = reason; SuspendedAt = suspendedAt }
    }

    let private parseTask (json: string) =
        try
            use document =
                JsonDocument.Parse(json, JsonDocumentOptions(CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false))
            result {
                let! props = objectValue "task" document.RootElement
                do!
                    propertiesWithin
                        "task"
                        [
                            "id"
                            "title"
                            "created"
                            "kind"
                            "profile"
                            "profileFingerprint"
                            "objective"
                            "scope"
                            "nonGoals"
                            "contractFingerprint"
                            "contractRevision"
                            "stateRevision"
                            "evidence"
                            "acceptanceCriteria"
                            "guards"
                            "profileGuardKeys"
                            "decisions"
                            "questions"
                            "workItems"
                            "completionHistory"
                        ]
                        [ "terminalHandoff"; WireKeys.Checklists; WireKeys.ChangeTracking; WireKeys.Suspension ]
                        props
                let! id = stringProperty "id" props
                let! title = stringProperty "title" props
                let! created = stringProperty "created" props
                let! kind = stringProperty "kind" props
                let! profile = stringProperty "profile" props
                let! profileFingerprint = stringProperty "profileFingerprint" props
                let! objective = stringProperty "objective" props
                let! scope = stringProperty "scope" props
                let! nonGoals = stringProperty "nonGoals" props
                let! contractFingerprint = stringProperty "contractFingerprint" props
                let! contractRevision = intProperty "contractRevision" props
                let! stateRevision = intProperty "stateRevision" props
                let! evidenceJson = arrayProperty "evidence" props
                let! acceptanceJson = arrayProperty "acceptanceCriteria" props
                let! workItemsJson = arrayProperty "workItems" props
                let! guardsJson = arrayProperty "guards" props
                let! decisionsJson = arrayProperty "decisions" props
                let! questionsJson = arrayProperty "questions" props
                let! profileGuardKeys = stringMapProperty "profileGuardKeys" props
                let! terminalHandoff =
                    match tryProperty "terminalHandoff" props with
                    | None -> Ok None
                    | Some element -> parseHandoff element |> Result.map Some
                let! completionHistory =
                    arrayProperty "completionHistory" props |> Result.bind (List.map parseHandoff >> collectResults)
                let! checklists =
                    match tryProperty WireKeys.Checklists props with
                    | None -> Ok []
                    | Some value when value.ValueKind <> JsonValueKind.Array -> Error(InvalidInput $"property '{WireKeys.Checklists}' must be an array")
                    | Some value -> value.EnumerateArray() |> Seq.toList |> List.map parseChecklistRound |> collectResults
                let! changeTracking =
                    match tryProperty WireKeys.ChangeTracking props with
                    | None -> Ok []
                    | Some value when value.ValueKind <> JsonValueKind.Array -> Error(InvalidInput $"property '{WireKeys.ChangeTracking}' must be an array")
                    | Some value -> value.EnumerateArray() |> Seq.toList |> List.map parseChangeTracking |> collectResults
                let! suspension =
                    match tryProperty WireKeys.Suspension props with
                    | None -> Ok None
                    | Some value -> parseSuspension value |> Result.map Some
                let! evidence = evidenceJson |> List.map parseEvidence |> collectResults
                let! acceptanceCriteria = acceptanceJson |> List.map parseAcceptance |> collectResults
                let! guards = guardsJson |> List.map parseGuard |> collectResults
                let! decisions = decisionsJson |> List.map parseDecision |> collectResults
                let! questions = questionsJson |> List.map parseQuestion |> collectResults
                let! workItems = workItemsJson |> List.map parseWorkItem |> collectResults
                return {
                    Id = id
                    Title = title
                    Created = created
                    Kind = kind
                    Profile = profile
                    ProfileFingerprint = profileFingerprint
                    Objective = objective
                    Scope = scope
                    NonGoals = nonGoals
                    ContractFingerprint = contractFingerprint
                    ContractRevision = contractRevision
                    StateRevision = stateRevision
                    Evidence = evidence
                    AcceptanceCriteria = acceptanceCriteria
                    Guards = guards
                    ProfileGuardKeys = profileGuardKeys
                    Decisions = decisions
                    Questions = questions
                    WorkItems = workItems
                    TerminalHandoff = terminalHandoff
                    CompletionHistory = completionHistory
                    Checklists = checklists
                    ChangeTracking = changeTracking
                    Suspension = suspension
                }
            }
        with
        | :? JsonException as error -> Error(InvalidInput $"invalid JSON: {error.Message}")
        | :? FormatException as error -> Error(InvalidInput $"invalid JSON value: {error.Message}")

    let fromJson (json: string) =
        parseTask json
        |> Result.mapError (function
            | InvalidInput reason -> InvalidInput $"{InvalidTaskSchemaPrefix}: {reason}; {InvalidTaskSchemaHint}"
            | other -> other)

    let private parseProfileGuard element = result {
        let! props = objectValue "profile guard" element

        do!
            propertiesWithin
                "profile guard"
                [ "key"; "target"; "checkpoint"; "evidenceKind"; "minimumCount"; "applicability"; "waiver" ]
                [ "producerRole"; "requireIndependentProducer"; "kind" ]
                props

        let! key = stringProperty "key" props
        let! target = stringProperty "target" props
        let! checkpoint = stringProperty "checkpoint" props
        let! evidenceKind = stringProperty "evidenceKind" props
        let! minimumCount = intProperty "minimumCount" props
        let! producerRole = optionalStringProperty "producerRole" props

        let! requireIndependentProducer =
            match tryProperty "requireIndependentProducer" props with
            | None -> Ok false
            | Some _ -> boolProperty "requireIndependentProducer" props

        let! applicability = stringProperty "applicability" props
        let! waiver = stringProperty "waiver" props
        let! kindText = optionalStringProperty "kind" props
        let! parsedTarget = parseGuardTarget target
        let! parsedCheckpoint = parseGuardCheckpoint checkpoint
        let! parsedKind = parseEvidenceKind evidenceKind
        let! parsedApplicability = parseApplicability applicability
        let! parsedWaiver = parseWaiver waiver

        let! parsedTaskKind =
            if String.IsNullOrWhiteSpace kindText then
                Ok None
            else
                parseKind kindText |> Result.map Some

        return {
            Key = key
            Target = parsedTarget
            Checkpoint = parsedCheckpoint
            Requirement = {
                Kind = parsedKind
                MinimumCount = minimumCount
                ProducerRole = if String.IsNullOrWhiteSpace producerRole then None else Some producerRole
                RequireIndependentProducer = requireIndependentProducer
            }
            Applicability = parsedApplicability
            Waiver = parsedWaiver
            TaskKind = parsedTaskKind
        }
    }

    let private parseProfileGuardList (element: JsonElement) =
        if element.ValueKind <> JsonValueKind.Array then
            Error(InvalidInput "profile policy guards must be an array")
        else
            element.EnumerateArray() |> Seq.toList |> List.map parseProfileGuard |> collectResults

    let private parseRouting element = result {
        let! props = objectValue "profile routing" element
        do! propertiesWithin "profile routing" [] [ "positive"; "negative" ] props
        let! positive = optionalStringsProperty "positive" props
        let! negative = optionalStringsProperty "negative" props
        return { Positive = positive; Negative = negative }
    }

    let private parseCapabilityEnvelopeOverlay element = result {
        let! props = objectValue "profile capabilityEnvelope" element
        do! propertiesWithin "profile capabilityEnvelope" [] [ "required"; "default"; "allowed" ] props

        let! required =
            match tryProperty "required" props with
            | None -> Ok None
            | Some _ -> stringsProperty "required" props |> Result.map Some

        let! defaults =
            match tryProperty "default" props with
            | None -> Ok None
            | Some _ -> stringsProperty "default" props |> Result.map Some

        let! allowed =
            match tryProperty "allowed" props with
            | None -> Ok None
            | Some _ -> stringsProperty "allowed" props |> Result.map Some

        return { Required = required; Default = defaults; Allowed = allowed }
    }

    let private parseRoleDefault element = result {
        let! props = objectValue "profile role default" element
        do! exactProperties "profile role default" [ "purpose"; "role" ] props
        let! purpose = stringProperty "purpose" props
        let! role = stringProperty "role" props
        return { Purpose = purpose; Role = role }
    }

    let private parsePolicyOverlay element = result {
        let! props = objectValue "profile policy" element
        do! propertiesWithin "profile policy" [] [ "guards"; "requiredSections"; "roleDefaults" ] props

        let! guards =
            match tryProperty "guards" props with
            | None -> Ok None
            | Some value -> parseProfileGuardList value |> Result.map Some

        let! requiredSections =
            match tryProperty "requiredSections" props with
            | None -> Ok None
            | Some _ -> stringsProperty "requiredSections" props |> Result.map Some

        let! roleDefaults =
            match tryProperty "roleDefaults" props with
            | None -> Ok None
            | Some value ->
                if value.ValueKind <> JsonValueKind.Array then
                    Error(InvalidInput "profile roleDefaults must be an array")
                else
                    value.EnumerateArray()
                    |> Seq.toList
                    |> List.map parseRoleDefault
                    |> collectResults
                    |> Result.map Some

        return {
            Guards = guards
            RequiredSections = requiredSections
            RoleDefaults = roleDefaults
        }
    }

    let private parseSemanticGuidanceOverlay element = result {
        let! props = objectValue "profile semanticGuidance" element
        do! propertiesWithin "profile semanticGuidance" [] [ "common"; "research"; "execution" ] props
        let! common = optionalStringProperty "common" props
        let! research = optionalStringProperty "research" props
        let! execution = optionalStringProperty "execution" props

        let nonBlank value = if String.IsNullOrWhiteSpace value then None else Some value

        return {
            Common = nonBlank common
            Research = nonBlank research
            Execution = nonBlank execution
        }
    }

    // Project profile/overlay files are read-only inputs; they are never
    // serialized back, so only a strict reader is required.
    let profileOverlayFromJson (json: string) =
        try
            use document =
                JsonDocument.Parse(json, JsonDocumentOptions(CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false))

            result {
                let! props = objectValue "profile" document.RootElement

                do! propertiesWithin "profile" [ "id" ] [ "description"; "idPrefix"; "routing"; "capabilityEnvelope"; "policy"; "semanticGuidance" ] props

                let! id = stringProperty "id" props
                let! description = optionalStringProperty "description" props
                let! idPrefix = optionalStringProperty "idPrefix" props

                let! routing =
                    match tryProperty "routing" props with
                    | None -> Ok None
                    | Some value -> parseRouting value |> Result.map Some

                let! capabilityEnvelope =
                    match tryProperty "capabilityEnvelope" props with
                    | None -> Ok None
                    | Some value -> parseCapabilityEnvelopeOverlay value |> Result.map Some

                let! policy =
                    match tryProperty "policy" props with
                    | None -> Ok None
                    | Some value -> parsePolicyOverlay value |> Result.map Some

                let! semanticGuidance =
                    match tryProperty "semanticGuidance" props with
                    | None -> Ok None
                    | Some value -> parseSemanticGuidanceOverlay value |> Result.map Some

                return {
                    Id = id
                    Description = if String.IsNullOrWhiteSpace description then None else Some description
                    IdPrefix = if String.IsNullOrWhiteSpace idPrefix then None else Some idPrefix
                    Routing = routing
                    CapabilityEnvelope = capabilityEnvelope
                    Policy = policy
                    SemanticGuidance = semanticGuidance
                }
            }
        with
        | :? JsonException as error -> Error(InvalidInput $"invalid JSON: {error.Message}")
        | :? FormatException as error -> Error(InvalidInput $"invalid JSON value: {error.Message}")

module private Domain =
    let private optionalNonEmpty name value =
        match value with
        | None -> Ok None
        | Some text when String.IsNullOrWhiteSpace text -> Ok None
        | Some text -> nonEmpty name text |> Result.map Some

    let private validateEvidenceRefs (refs: string list) =
        if refs.IsEmpty || refs |> List.exists (fun value -> String.IsNullOrWhiteSpace value) then
            Error(InvalidInput "evidenceRefs must contain at least one non-empty value")
        else
            Ok(refs |> List.map (fun value -> value.Trim()))

    // Shared by the wire boundary and the command boundary so that command
    // payloads cannot persist evidence that the sidecar reader would reject.
    let private validateEvidence (evidence: Evidence) = result {
        let! id = evidenceId evidence.Id
        let! source =
            match evidence.Source with
            | EvidenceSource value -> nonEmpty "evidence source" value |> Result.map EvidenceSource
        let! subject = optionalNonEmpty "evidence subject" evidence.Subject
        let! producerRole = optionalNonEmpty "evidence producerRole" evidence.ProducerRole
        let! producerId = optionalNonEmpty "evidence producerId" evidence.ProducerId
        let! reference = optionalNonEmpty "evidence reference" evidence.Reference
        let! summary = nonEmpty "evidence summary" evidence.Summary
        return {
            evidence with
                Id = id
                Source = source
                Subject = subject
                ProducerRole = producerRole
                ProducerId = producerId
                Reference = reference
                Summary = summary
        }
    }

    let private bindingIdRegex = Regex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)

    let private evidenceFromDto (dto: EvidenceDto) = result {
        let! kind = parseEvidenceKind dto.Kind
        let! validity =
            match dto.Validity, dto.SupersededReason with
            | "valid", "" -> Ok Valid
            | "superseded", reason -> nonEmpty "superseded reason" reason |> Result.map Superseded
            | "valid", _ -> Error(InvalidInput $"valid evidence '{dto.Id}' cannot contain a superseded reason")
            | _ -> Error(InvalidInput $"evidence '{dto.Id}' has an invalid validity")
        let! evidence =
            validateEvidence {
                Id = dto.Id
                Kind = kind
                Source = EvidenceSource dto.Source
                Subject = if String.IsNullOrWhiteSpace dto.Subject then None else Some dto.Subject
                ProducerRole =
                    if String.IsNullOrWhiteSpace dto.ProducerRole then
                        None
                    else
                        Some dto.ProducerRole
                ProducerId = if String.IsNullOrWhiteSpace dto.ProducerId then None else Some dto.ProducerId
                Reference = if String.IsNullOrWhiteSpace dto.Reference then None else Some dto.Reference
                Summary = dto.Summary
            }
        return { Evidence = evidence; Validity = validity }
    }

    let private acceptanceFromDto (dto: AcceptanceDto) = result {
        let! id = acceptanceId dto.Id
        let! text = nonEmpty "acceptance text" dto.Text
        let! state =
            match dto.State, dto.EvidenceRefs with
            | "pending", [] -> Ok Pending
            | "verified", refs -> validateEvidenceRefs refs |> Result.map Verified
            | "pending", _ -> Error(InvalidInput $"pending acceptance '{dto.Id}' cannot contain evidence")
            | _ -> Error(InvalidInput $"acceptance '{dto.Id}' has an invalid state")
        return { Id = id; Text = text; State = state }
    }

    // ownership is a durable logical role plus an optional concrete
    // identity. Shape only; platform route existence belongs to integration.
    let private validateOwner (owner: Owner) : Result<Owner, RuntimeError> = result {
        let! role = nonEmpty "owner role" owner.Role
        let! agentId = optionalNonEmpty "owner agentId" owner.AgentId
        return { Role = role; AgentId = agentId }
    }

    let private ownerFromDto (dto: OwnerDto) : Result<Owner, RuntimeError> =
        validateOwner {
            Role = dto.Role
            AgentId = if String.IsNullOrWhiteSpace dto.AgentId then None else Some dto.AgentId
        }

    // handoff prose is structurally validated, never semantically.
    let private validateTerminalHandoff (handoff: TerminalHandoff) : Result<TerminalHandoff, RuntimeError> = result {
        let! state = nonEmpty "terminal handoff state" handoff.State
        let! evidenceSummary = nonEmpty "terminal handoff evidenceSummary" handoff.EvidenceSummary
        let! next = nonEmpty "terminal handoff next" handoff.Next
        return { State = state; EvidenceSummary = evidenceSummary; Next = next }
    }

    let private handoffFromDto (dto: TerminalHandoffDto) : Result<TerminalHandoff, RuntimeError> =
        validateTerminalHandoff { State = dto.State; EvidenceSummary = dto.EvidenceSummary; Next = dto.Next }

    let rec flattenItems (items: WorkItem list) = items |> List.collect (fun item -> item :: flattenItems item.Children)

    let rec findWorkItem id (items: WorkItem list) =
        items
        |> List.tryPick (fun item -> if item.Id = id then Some item else findWorkItem id item.Children)

    let private findAcceptance id (criteria: Acceptance list) = criteria |> List.tryFind (fun item -> item.Id = id)

    let private findDecision id (decisions: Decision list) = decisions |> List.tryFind (fun decision -> decision.Id = id)

    // every reopen target must name an existing entity so the
    // invalidation is explicit rather than a bare lifecycle flip.
    let private validateReopenTarget (task: TaskModel) target =
        match target with
        | ReopenTarget.AcceptanceCriterionTarget id -> result {
            let! valid = acceptanceId id

            if findAcceptance valid task.AcceptanceCriteria |> Option.isNone then
                return! Error(InvalidInput $"reopen targets unknown Acceptance Criterion '{valid}'")

            return ReopenTarget.AcceptanceCriterionTarget valid
          }
        | ReopenTarget.WorkItemTarget id -> result {
            let! valid = workItemId id

            if findWorkItem valid task.WorkItems |> Option.isNone then
                return! Error(InvalidInput $"reopen targets unknown WorkItem '{valid}'")

            return ReopenTarget.WorkItemTarget valid
          }
        | ReopenTarget.GuardTarget id -> result {
            let! valid = guardId id

            if task.Guards |> List.exists (fun guard -> guard.Id = valid) |> not then
                return! Error(InvalidInput $"reopen targets unknown Guard '{valid}'")

            return ReopenTarget.GuardTarget valid
          }
        | ReopenTarget.TaskTarget -> Ok ReopenTarget.TaskTarget

    let private validateReopenRequest (task: TaskModel) (request: ReopenRequest) = result {
        let! reason = nonEmpty "reopen reason" request.Reason

        if request.Targets.IsEmpty then
            return! Error(InvalidInput "reopening requires at least one invalidation target")

        let! targets = request.Targets |> List.map (validateReopenTarget task) |> collectResults

        if (Set.ofList targets).Count <> targets.Length then
            return! Error(InvalidInput "reopen targets must be unique")

        if List.contains ReopenTarget.TaskTarget targets && targets <> [ ReopenTarget.TaskTarget ] then
            return! Error(InvalidInput "task reopen target must be the only target")

        return { request with Reason = reason; Targets = targets }
    }

    // Restricting ordinary decisions prevents callers from asserting trusted provenance.
    let private decisionAuthorizes (decision: Decision) (minimumAuthority: MinimumAuthority) (target: DecisionTarget) =
        let authoritySatisfied =
            match decision.Authority with
            | User -> false
            | ProfilePolicy -> false
            | Coordinator -> minimumAuthority = MinimumAuthority.CoordinatorAuthority

        authoritySatisfied && decision.Targets |> List.contains target

    // the Guard's own policy decides which authority a
    // non-Applicable disposition requires.
    let private dispositionAuthority (guard: Guard) =
        match guard.Disposition with
        | GuardDisposition.NotApplicable _ ->
            match guard.Applicability with
            | ExplicitDecision authority -> Some authority
            | Always -> None
        | GuardDisposition.Waived _ ->
            match guard.Waiver with
            | WaivableBy authority -> Some authority
            | NotWaivable -> None
        | GuardDisposition.Applicable -> None

    // each disposition is authorized only by its own Decision
    // kind. A same-target Decision of the wrong kind (for example an
    // ApplicabilityDecision reused for a waiver) never authorizes the disposition.
    let private dispositionDecisionKind (guard: Guard) =
        match guard.Disposition with
        | GuardDisposition.NotApplicable _ -> Some ApplicabilityDecision
        | GuardDisposition.Waived _ -> Some WaiverDecision
        | GuardDisposition.Applicable -> None

    // A persisted disposition reference is never trusted on its own: it must
    // resolve to an existing Decision of the disposition's kind that authorizes
    // this exact Guard target.
    let private dispositionSatisfied (task: TaskModel) (guard: Guard) (reference: string) =
        match dispositionAuthority guard, dispositionDecisionKind guard with
        | Some authority, Some requiredKind ->
            match decisionId reference with
            | Error _ -> false
            | Ok referenceId ->
                match findDecision referenceId task.Decisions with
                | Some decision ->
                    decision.Kind = requiredKind
                    // A trusted User Decision meets any policy authority; plan approval records exceptions this way.
                    && (decisionAuthorizes decision authority (GuardDispositionTarget guard.Id)
                        || (decision.Authority = User && decision.Targets |> List.contains (GuardDispositionTarget guard.Id)))
                | None -> false
        | _ -> false

    // The recorded disposition identifies which command must be re-authorized.
    let private dispositionOperation (guard: Guard) =
        match guard.Disposition with
        | GuardDisposition.NotApplicable _ -> "task_apply.mark-not-applicable"
        | GuardDisposition.Waived _
        | GuardDisposition.Applicable -> "task_apply.waive-guard"

    let private dispositionError (task: TaskModel) (guard: Guard) (reference: string) =
        match dispositionAuthority guard with
        | None -> InvalidInput $"guard '{guard.Id}' policy does not permit a {guardDispositionToString guard.Disposition} disposition"
        | Some authority ->
            match decisionId reference with
            | Error error -> error
            | Ok referenceId ->
                match findDecision referenceId task.Decisions with
                | None ->
                    AuthorityDenied(
                        {
                            RequiredAuthority = authority
                            Operation = dispositionOperation guard
                            DecisionKind = dispositionDecisionKind guard
                            Target = Some(GuardDispositionTarget guard.Id)
                            DecisionRefStatus = DecisionRefStatus.Absent
                        },
                        $"guard '{guard.Id}' disposition references unknown Decision '{referenceId}'"
                    )
                | Some decision ->
                    let requiredKind = dispositionDecisionKind guard |> Option.defaultValue ApplicabilityDecision

                    AuthorityDenied(
                        {
                            RequiredAuthority = authority
                            Operation = dispositionOperation guard
                            DecisionKind = Some requiredKind
                            Target = Some(GuardDispositionTarget guard.Id)
                            DecisionRefStatus = DecisionRefStatus.Mismatched
                        },
                        $"guard '{guard.Id}' disposition Decision '{referenceId}' has kind {decisionKindToString decision.Kind} and does not authorize the exact Guard target at {minimumAuthorityToString authority} authority as kind {decisionKindToString requiredKind}"
                    )

    let private validateGuardDisposition (task: TaskModel) (guard: Guard) =
        match guard.Disposition with
        | GuardDisposition.Applicable -> Ok()
        | GuardDisposition.NotApplicable reference
        | GuardDisposition.Waived reference ->
            if dispositionSatisfied task guard reference then
                Ok()
            else
                Error(dispositionError task guard reference)

    // targets are typed and must reference existing entities. A
    // Decision is provenance-only here, so this validates structure, not authority.
    let private validateDecisionTarget (task: TaskModel) target =
        match target with
        | PlanApprovalTarget id -> result {
            let! valid = taskId id
            if valid <> task.Id then
                return! Error(InvalidInput $"decision targets plan approval of task '{valid}' instead of '{task.Id}'")
            return PlanApprovalTarget valid
          }
        | WaiveAcceptanceTarget id -> result {
            let! valid = acceptanceId id

            if findAcceptance valid task.AcceptanceCriteria |> Option.isNone then
                return! Error(InvalidInput $"decision targets unknown Acceptance Criterion '{valid}'")

            return WaiveAcceptanceTarget valid
          }
        | GuardDispositionTarget id -> result {
            let! valid = guardId id

            if task.Guards |> List.exists (fun guard -> guard.Id = valid) |> not then
                return! Error(InvalidInput $"decision targets unknown Guard '{valid}'")

            return GuardDispositionTarget valid
          }
        | SkipWorkItemTarget id -> result {
            let! valid = workItemId id

            if findWorkItem valid task.WorkItems |> Option.isNone then
                return! Error(InvalidInput $"decision targets unknown WorkItem '{valid}'")

            return SkipWorkItemTarget valid
          }
        | RequirementChangeTarget id -> result {
            let! valid = workItemId id

            if findWorkItem valid task.WorkItems |> Option.isNone then
                return! Error(InvalidInput $"decision targets unknown WorkItem '{valid}'")

            return RequirementChangeTarget valid
          }
        | ReopenTaskTarget(taskIdText, targets) -> result {
            let! validTaskId = taskId taskIdText

            if validTaskId <> task.Id then
                return! Error(InvalidInput $"decision targets reopen of task '{validTaskId}' instead of '{task.Id}'")

            if targets.IsEmpty then
                return! Error(InvalidInput "a reopen decision target requires at least one invalidation target")

            let! validTargets = targets |> List.map (validateReopenTarget task) |> collectResults
            return ReopenTaskTarget(validTaskId, validTargets)
          }
        | QuestionResolutionTarget id -> result {
            let! valid = questionId id

            if task.Questions |> List.exists (fun question -> question.Id = valid) |> not then
                return! Error(InvalidInput $"decision targets unknown Question '{valid}'")

            return QuestionResolutionTarget valid
          }
        | ContractPatchTarget id ->
            // The exact canonical patch payload is the security target, so the
            // patch id is a deterministic fingerprint rather than an entity ref.
            nonEmpty "contract patch id" id |> Result.map ContractPatchTarget
        | WorkItemPatchTarget id -> workItemId id |> Result.map WorkItemPatchTarget
        | ReclassificationTarget text -> nonEmpty "reclassification target" text |> Result.map ReclassificationTarget
        | OtherDecisionTarget text -> nonEmpty "decision target" text |> Result.map OtherDecisionTarget

    // WorkItem-scoped impact references existing, unique WorkItems.
    let private validateQuestionImpact (task: TaskModel) (questionIdText: string) (impact: QuestionImpact) =
        match impact with
        | TaskWide -> Ok TaskWide
        | WorkItems ids when ids.IsEmpty -> Error(InvalidInput $"question '{questionIdText}' WorkItems impact requires at least one WorkItem")
        | WorkItems ids -> result {
            let! valid = ids |> List.map workItemId |> collectResults

            if (Set.ofList valid).Count <> valid.Length then
                return! Error(InvalidInput $"question '{questionIdText}' WorkItems impact must be unique")

            let unknown = valid |> List.filter (fun id -> findWorkItem id task.WorkItems |> Option.isNone)

            if not unknown.IsEmpty then
                return! Error(InvalidInput $"question '{questionIdText}' references unknown WorkItem '{unknown.Head}'")

            return WorkItems valid
          }

    let private validateDecisionGraph (task: TaskModel) =
        let duplicateDecisions =
            if (Set.ofList (task.Decisions |> List.map _.Id)).Count <> task.Decisions.Length then
                Some(InvalidInput "Decision IDs must be unique")
            else
                None

        let duplicateQuestions =
            if (Set.ofList (task.Questions |> List.map _.Id)).Count <> task.Questions.Length then
                Some(InvalidInput "Question IDs must be unique")
            else
                None

        let targetError =
            task.Decisions
            |> List.collect (fun decision -> decision.Targets)
            |> List.tryPick (fun target ->
                match validateDecisionTarget task target with
                | Error error -> Some error
                | Ok _ -> None)

        let impactError =
            task.Questions
            |> List.tryPick (fun question ->
                match validateQuestionImpact task question.Id question.Impact with
                | Error error -> Some error
                | Ok _ -> None)

        let resolutionError =
            task.Questions
            |> List.tryPick (fun question ->
                match question.State with
                | Open -> None
                | Resolved(DecisionRef reference) ->
                    match findDecision reference task.Decisions with
                    | None -> Some(InvalidInput $"question '{question.Id}' references unknown Decision '{reference}'")
                    | Some decision when decision.Targets |> List.contains (QuestionResolutionTarget question.Id) -> None
                    | Some _ -> Some(InvalidInput $"question '{question.Id}' resolution Decision '{reference}' does not target it"))

        // A persisted Guard disposition must be backed by an exact target-bound
        // Decision; a raw sidecar claim is never accepted on its own.
        let guardDispositionError =
            task.Guards
            |> List.tryPick (fun guard ->
                match validateGuardDisposition task guard with
                | Error error -> Some error
                | Ok() -> None)

        match
            duplicateDecisions
            |> Option.orElse duplicateQuestions
            |> Option.orElse targetError
            |> Option.orElse impactError
            |> Option.orElse resolutionError
            |> Option.orElse guardDispositionError
        with
        | Some error -> Error error
        | None -> Ok()

    let openQuestionsForWorkItem (task: TaskModel) (workItemIdText: string) =
        task.Questions
        |> List.filter (fun question ->
            match question.State, question.Impact with
            | Open, TaskWide -> true
            | Open, WorkItems ids -> List.contains workItemIdText ids
            | _ -> false)

    let questionBlocksWorkItem (task: TaskModel) (workItemIdText: string) = openQuestionsForWorkItem task workItemIdText |> List.isEmpty |> not

    let private hasOpenTaskWideQuestion (task: TaskModel) =
        task.Questions
        |> List.exists (fun question ->
            match question.State, question.Impact with
            | Open, TaskWide -> true
            | _ -> false)

    let private nextDecisionId (task: TaskModel) =
        let highest =
            task.Decisions
            |> List.choose (fun decision ->
                if decision.Id.StartsWith("D", StringComparison.Ordinal) then
                    match Int32.TryParse(decision.Id.Substring 1) with
                    | true, value -> Some value
                    | _ -> None
                else
                    None)
            |> List.fold max 0

        $"D{highest + 1}"

    // Ordinary input is Coordinator-only; Id/Authority/CreatedAt are runtime-assigned.
    let private validateDecisionDraft (now: DateTimeOffset) (task: TaskModel) (draft: DecisionDraft) : Result<Decision, RuntimeError> = result {
        let! rationale = nonEmpty "decision rationale" draft.Rationale

        if draft.Targets.IsEmpty then
            return! Error(InvalidInput "a decision requires at least one target")

        if
            draft.Targets
            |> List.exists (function
                | WorkItemPatchTarget _ -> true
                | _ -> false)
        then
            return! Error(InvalidInput "workItemPatch targets are runtime-generated audit provenance and cannot be supplied to add-decision")

        let! targets = draft.Targets |> List.map (validateDecisionTarget task) |> collectResults

        return {
            Id = nextDecisionId task
            Authority = Coordinator
            Kind = draft.Kind
            Targets = targets
            Rationale = rationale
            CreatedAt = now
            ConfirmationRef = None
        }
    }

    let private validateQuestionDraft (task: TaskModel) (draft: QuestionDraft) : Result<Question, RuntimeError> = result {
        let! id = questionId draft.Id

        if task.Questions |> List.exists (fun question -> question.Id = id) then
            return! Error(InvalidInput $"question '{id}' already exists")

        let! text = nonEmpty "question text" draft.Text
        let! impact = validateQuestionImpact task id draft.Impact
        return { Id = id; Text = text; Impact = impact; State = Open }
    }

    let rec private mapWorkItem id update (items: WorkItem list) =
        items
        |> List.map (fun item ->
            if item.Id = id then
                update item
            else
                { item with Children = mapWorkItem id update item.Children })

    // Path is root-first and ends at the matched item; empty when not found.
    let rec private itemPath id (items: WorkItem list) =
        items
        |> List.tryPick (fun item ->
            if item.Id = id then
                Some [ item ]
            else
                match itemPath id item.Children with
                | Some rest -> Some(item :: rest)
                | None -> None)

    let ancestorItems id items =
        match itemPath id items with
        | Some path -> path |> List.take (path.Length - 1)
        | None -> []

    let private descendantItems (item: WorkItem) = flattenItems item.Children

    // a WorkItem without an explicit owner inherits the nearest
    // ancestor owner; a root with no owner has no effective owner.
    let effectiveOwner (task: TaskModel) (workItemIdText: string) =
        match itemPath workItemIdText task.WorkItems with
        | Some path -> path |> List.rev |> List.tryPick (fun item -> item.Owner)
        | None -> None

    let private isTerminalState state =
        match state with
        | DoneWork
        | SkippedWork _ -> true
        | _ -> false

    let stateName state =
        match state with
        | PendingWork -> "pending"
        | ActiveWork -> "active"
        | WaitingWork _ -> "waiting"
        | BlockedWork _ -> "blocked"
        | DoneWork -> "done"
        | SkippedWork _ -> "skipped"

    let private findDependencyCycle (items: WorkItem list) =
        let deps = items |> List.map (fun item -> item.Id, item.DependsOn) |> Map.ofList
        let mutable visited = Set.empty

        let rec visit (path: string list) id =
            if List.contains id path then
                Some(List.rev (id :: path))
            elif visited.Contains id then
                None
            else
                visited <- Set.add id visited
                let targets = Map.tryFind id deps |> Option.defaultValue []

                let rec walk remaining =
                    match remaining with
                    | [] -> None
                    | target :: rest ->
                        match visit (id :: path) target with
                        | Some cycle -> Some cycle
                        | None -> walk rest

                walk targets

        deps |> Map.toList |> List.map fst |> List.tryPick (visit [])

    // Same-task dependency scope plus deterministic cycle rejection.
    let private validateWorkTreeDependencies (items: WorkItem list) =
        let all = flattenItems items
        let idSet = all |> List.map _.Id |> Set.ofList

        let scoped =
            all
            |> List.collect (fun item ->
                let ancestors = ancestorItems item.Id items |> List.map _.Id |> Set.ofList
                let descendants = descendantItems item |> List.map _.Id |> Set.ofList

                item.DependsOn
                |> List.choose (fun dependency ->
                    if dependency = item.Id then
                        Some(InvalidInput $"WorkItem '{item.Id}' cannot depend on itself")
                    elif not (idSet.Contains dependency) then
                        Some(InvalidInput $"WorkItem '{item.Id}' depends on unknown WorkItem '{dependency}'")
                    elif ancestors.Contains dependency then
                        Some(InvalidInput $"WorkItem '{item.Id}' cannot depend on ancestor '{dependency}'")
                    elif descendants.Contains dependency then
                        Some(InvalidInput $"WorkItem '{item.Id}' cannot depend on descendant '{dependency}'")
                    else
                        None))

        match scoped with
        | error :: _ -> Error error
        | [] ->
            match findDependencyCycle all with
            | Some cycle ->
                let path = String.concat " -> " cycle
                Error(InvalidInput $"WorkItem dependency cycle detected: {path}")
            | None -> Ok()

    let private lifecycleEdges (items: WorkItem list) =
        let rec edges (item: WorkItem) = [
            yield ((item.Id, false), (item.Id, true))
            for dependency in item.DependsOn do
                yield ((dependency, true), (item.Id, false))
            for child in item.Children do
                yield ((item.Id, false), (child.Id, false))
                yield ((child.Id, true), (item.Id, true))
                yield! edges child
        ]
        items |> List.collect edges |> Set.ofList

    let private validateNewLifecycleCycles before after =
        let oldEdges = lifecycleEdges before
        let newEdges = lifecycleEdges after
        let added = Set.difference newEdges oldEdges
        if Set.isEmpty added then
            Ok()
        else
            let outgoing =
                newEdges
                |> Set.fold
                    (fun adjacency (source, destination) ->
                        let destinations = Map.tryFind source adjacency |> Option.defaultValue []
                        Map.add source (destination :: destinations) adjacency)
                    Map.empty
            let reaches target start =
                let rec visit visited pending =
                    match pending with
                    | [] -> false
                    | node :: rest when node = target -> true
                    | node :: rest when Set.contains node visited -> visit visited rest
                    | node :: rest ->
                        let destinations = Map.tryFind node outgoing |> Option.defaultValue []
                        visit (Set.add node visited) (List.fold (fun work next -> next :: work) rest destinations)
                visit Set.empty [ start ]
            if added |> Set.exists (fun (source, destination) -> reaches source destination) then
                Error(InvalidInput "WorkItem lifecycle cycle detected")
            else
                Ok()

    let private validatedResumeCondition (ResumeCondition value) = nonEmpty "resume condition" value |> Result.map ResumeCondition

    let private validatedBlocker (Blocker value) = nonEmpty "blocker" value |> Result.map Blocker

    let private validatedObservation (ObservationRef value) = nonEmpty "observation reference" value |> Result.map ObservationRef

    let rec private workItemFromDto (dto: WorkItemDto) = result {
        let! id = workItemId dto.Id
        let! title = nonEmpty "work item title" dto.Title
        let! state =
            // Non-Task Result field: this is the WorkItemDto record payload.
            match dto.State, dto.Result, dto.ResumeCondition, dto.Blocker, dto.SkipDisposition with
            | "pending", "", "", "", "" -> Ok PendingWork
            | "active", "", "", "", "" -> Ok ActiveWork
            | "waiting", "", condition, "", "" when not (String.IsNullOrWhiteSpace condition) -> Ok(WaitingWork(ResumeCondition(condition.Trim())))
            | "blocked", "", "", blocker, "" when not (String.IsNullOrWhiteSpace blocker) -> Ok(BlockedWork(Blocker(blocker.Trim())))
            | "done", result, "", "", "" when not (String.IsNullOrWhiteSpace result) -> Ok DoneWork
            | "skipped", "", "", "", disposition -> parseSkipDisposition disposition |> Result.map SkippedWork
            | _ -> Error(InvalidInput $"work item '{dto.Id}' has an invalid state/payload combination")
        let! refs = dto.AcceptanceRefs |> List.map acceptanceId |> collectResults
        let! dependsOn = dto.DependsOn |> List.map workItemId |> collectResults
        let! evidenceRefs = dto.EvidenceRefs |> List.map evidenceId |> collectResults
        let! owner =
            match dto.Owner with
            | None -> Ok None
            | Some value -> ownerFromDto value |> Result.map Some
        let! children = dto.Children |> List.map workItemFromDto |> collectResults
        // Non-Task Result field: WorkItemDto.Result is a plain string payload.
        let resultText = dto.Result
        let item: WorkItem = {
            Id = id
            Title = title
            State = state
            Result = if resultText = "" then None else Some resultText
            AcceptanceRefs = refs
            DependsOn = dependsOn
            EvidenceRefs = evidenceRefs
            Owner = owner
            Children = children
        }
        return item
    }

    let private guardFromDto (dto: GuardDto) = result {
        let! id = guardId dto.Id
        let! target = parseGuardTarget dto.Target
        let! checkpoint = parseGuardCheckpoint dto.Checkpoint
        let! origin = parseGuardOrigin dto.Origin
        let! requirement =
            if dto.Requirement = WireKeys.ChecklistRequired then
                result {
                    let! mandate = parseEvidenceKind dto.EvidenceKind

                    match target with
                    | WorkItemTarget _ when
                        checkpoint = BeforeStart
                        && dto.MinimumCount = 1
                        && String.IsNullOrEmpty dto.ProducerRole
                        && not dto.RequireIndependentProducer
                        ->
                        return ChecklistRequired mandate
                    | _ ->
                        return!
                            Error(
                                InvalidInput $"checklist guard '{dto.Id}' must target a WorkItem before start with minimumCount 1 and no producer constraints"
                            )
                }
            elif dto.Requirement <> WireKeys.EvidenceRequired then
                Error(InvalidInput $"guard '{dto.Id}' has an unsupported requirement")
            else
                result {
                    let! kind = parseEvidenceKind dto.EvidenceKind

                    if dto.MinimumCount < 1 then
                        return! Error(InvalidInput $"guard '{dto.Id}' minimumCount must be at least 1")

                    let! producerRole =
                        optionalNonEmpty
                            "guard producerRole"
                            (if String.IsNullOrWhiteSpace dto.ProducerRole then
                                 None
                             else
                                 Some dto.ProducerRole)

                    return
                        EvidenceRequired {
                            Kind = kind
                            MinimumCount = dto.MinimumCount
                            ProducerRole = producerRole
                            RequireIndependentProducer = dto.RequireIndependentProducer
                        }
                }
        let! applicability = parseApplicability dto.Applicability
        let! waiver = parseWaiver dto.Waiver
        let! disposition = parseGuardDisposition dto.Disposition
        return {
            Id = id
            Target = target
            Checkpoint = checkpoint
            Origin = origin
            Requirement = requirement
            Applicability = applicability
            Waiver = waiver
            Disposition = disposition
        }
    }

    let private decisionFromDto (allowStoredUser: bool) (dto: DecisionDto) : Result<Decision, RuntimeError> = result {
        let! id = decisionId dto.Id
        let! authority = parseDecisionAuthority dto.Authority

        // Only task files loaded from the runtime sidecar may carry persisted User claims; pure deserialize rejects them.
        do!
            match authority with
            | User when allowStoredUser -> Ok()
            | User ->
                Error(
                    AuthorityDenied(
                        {
                            RequiredAuthority = MinimumAuthority.UserAuthority
                            Operation = "task_apply.add-decision"
                            DecisionKind = None
                            Target = None
                            DecisionRefStatus = DecisionRefStatus.Absent
                        },
                        $"decision '{dto.Id}' claims User authority without verified persisted provenance"
                    )
                )
            | ProfilePolicy -> Error(InvalidInput $"decision '{dto.Id}' claims ProfilePolicy provenance, which serialized state cannot establish")
            | Coordinator -> Ok()

        let! kind = parseDecisionKind dto.Kind

        if dto.Targets.IsEmpty then
            return! Error(InvalidInput $"decision '{dto.Id}' requires at least one target")

        let! targets = dto.Targets |> List.map parseDecisionTarget |> collectResults
        let! rationale = nonEmpty "decision rationale" dto.Rationale

        let! createdAt =
            match DateTimeOffset.TryParse(dto.CreatedAt, Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.RoundtripKind) with
            | true, value -> Ok value
            | false, _ -> Error(InvalidInput $"decision '{dto.Id}' createdAt must be an ISO-8601 timestamp")

        let! confirmationRef =
            optionalNonEmpty
                "decision confirmationRef"
                (if String.IsNullOrWhiteSpace dto.ConfirmationRef then
                     None
                 else
                     Some dto.ConfirmationRef)

        do!
            match confirmationRef with
            | Some _ when allowStoredUser && authority = User -> Ok()
            | Some _ ->
                Error(
                    AuthorityDenied(
                        {
                            RequiredAuthority = MinimumAuthority.UserAuthority
                            Operation = "task_apply.add-decision"
                            DecisionKind = None
                            Target = None
                            DecisionRefStatus = DecisionRefStatus.Absent
                        },
                        $"decision '{dto.Id}' carries an unverifiable confirmationRef without verified persisted provenance"
                    )
                )
            | None -> Ok()

        return {
            Id = id
            Authority = authority
            Kind = kind
            Targets = targets
            Rationale = rationale
            CreatedAt = createdAt
            ConfirmationRef = confirmationRef
        }
    }

    let private questionFromDto (dto: QuestionDto) : Result<Question, RuntimeError> = result {
        let! id = questionId dto.Id
        let! text = nonEmpty "question text" dto.Text

        let! impact =
            match dto.Impact, dto.WorkItems with
            | "taskWide", [] -> Ok TaskWide
            | "workItems", ids when not ids.IsEmpty -> result {
                let! valid = ids |> List.map workItemId |> collectResults

                if (Set.ofList valid).Count <> valid.Length then
                    return! Error(InvalidInput $"question '{dto.Id}' WorkItems impact must be unique")

                return WorkItems valid
              }
            | "taskWide", _ -> Error(InvalidInput $"TaskWide question '{dto.Id}' cannot declare WorkItems")
            | "workItems", [] -> Error(InvalidInput $"question '{dto.Id}' WorkItems impact requires at least one WorkItem")
            | _ -> Error(InvalidInput $"question '{dto.Id}' has an invalid impact")

        let! state =
            match dto.State, dto.Resolution with
            | "open", "" -> Ok Open
            | "resolved", reference when not (String.IsNullOrWhiteSpace reference) -> decisionId reference |> Result.map (DecisionRef >> Resolved)
            | "open", _ -> Error(InvalidInput $"open question '{dto.Id}' cannot declare a resolution")
            | "resolved", _ -> Error(InvalidInput $"resolved question '{dto.Id}' requires a decision reference")
            | _ -> Error(InvalidInput $"question '{dto.Id}' has an invalid state")

        return { Id = id; Text = text; Impact = impact; State = state }
    }

    let private commitIdRegex = Regex("^([0-9a-f]{40}|[0-9a-f]{64})$", RegexOptions.CultureInvariant)

    let private contentIdRegex =
        Regex("^([0-7]{6}:([0-9a-f]{40}|[0-9a-f]{64})|absent)$", RegexOptions.CultureInvariant)

    let validContentId (value: string) = contentIdRegex.IsMatch value

    // Persisted optional strings use "" for absence.
    let private presentOrNone (value: string) = if value = "" then None else Some value

    let private allDistinct (values: 'a list) = (Set.ofList values).Count = values.Length

    let private normalizeIncludePath (taskIdText: string) (value: string) : Result<string, RuntimeError> =
        let fail reason = Error(codedInput ChecklistCodes.invalidInclude $"'{value}' {reason}")

        let rec stripCurrent (text: string) =
            if text.StartsWith("./", StringComparison.Ordinal) then
                stripCurrent (text.Substring 2)
            else
                text

        let normalized = (stripCurrent (value.Replace('\\', '/'))).TrimEnd('/')
        let segments = normalized.Split('/')

        if String.IsNullOrWhiteSpace normalized || normalized.Length > RepositoryLayout.maxIncludeLength then
            fail $"must be a non-empty path of at most {RepositoryLayout.maxIncludeLength} characters"
        elif normalized.StartsWith("/", StringComparison.Ordinal) || normalized.Contains ':' then
            fail "must be repository-relative without ':' or a leading '/'"
        elif normalized |> Seq.exists Char.IsControl then
            fail "must not contain control characters"
        elif segments |> Array.exists (fun segment -> segment = "" || segment = "." || segment = "..") then
            fail "must not contain empty, '.' or '..' segments"
        elif
            segments
            |> Array.exists (fun segment -> String.Equals(segment, RepositoryLayout.gitDirectory, StringComparison.OrdinalIgnoreCase))
        then
            fail "must not address the .git directory"
        elif String.Equals(segments.[0], RepositoryLayout.runtimeRoot, StringComparison.OrdinalIgnoreCase) then
            // Only durable deliverables of this task may be reviewed; runtime and temporary state never are.
            let durable = [ RepositoryLayout.docsDirectory; RepositoryLayout.scriptsDirectory ]

            if segments.Length >= 3 && segments.[1] = taskIdText && List.contains segments.[2] durable then
                Ok normalized
            else
                fail
                    $"must be under '{RepositoryLayout.runtimeRoot}/{taskIdText}/{RepositoryLayout.docsDirectory}' or '{RepositoryLayout.runtimeRoot}/{taskIdText}/{RepositoryLayout.scriptsDirectory}'"
        else
            Ok normalized

    let private fileIdentityFromDto (dto: FileIdentityDto) : Result<FileIdentity, RuntimeError> = result {
        let! path = nonEmpty "file path" dto.Path

        if not (validContentId dto.ContentId) then
            return! Error(InvalidInput $"file identity for '{dto.Path}' has an invalid contentId")

        return ({ Path = path; ContentId = dto.ContentId }: FileIdentity)
    }

    let private validRepositoryUrl (value: string) =
        if
            String.IsNullOrWhiteSpace value
            || (value |> Seq.exists (fun c -> Char.IsWhiteSpace c || Char.IsControl c))
        then
            false
        else
            let schemeEnd = value.IndexOf("://", StringComparison.Ordinal)
            if schemeEnd >= 0 then
                match Uri.TryCreate(value, UriKind.Absolute) with
                | true, uri ->
                    let scheme = value.Substring(0, schemeEnd)
                    let authority = value.Substring(schemeEnd + 3).Split('/')[0]
                    not (String.IsNullOrWhiteSpace uri.Host)
                    && uri.AbsolutePath.Length > 1
                    && not (value.Contains('\\'))
                    && not (uri.UserInfo.Contains(':'))
                    && (scheme.Equals("ssh", StringComparison.OrdinalIgnoreCase)
                        || (scheme.Equals("https", StringComparison.OrdinalIgnoreCase) && not (authority.Contains('@'))))
                | _ -> false
            else
                let colon = value.IndexOf(':')
                let slash = value.IndexOfAny([| '/'; '\\' |])
                if colon <= 0 then
                    false
                else
                    let authority = value.Substring(0, colon)
                    let at = authority.IndexOf('@')
                    let host = if at < 0 then authority else authority.Substring(at + 1)
                    host.Length > 1
                    && (host |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '.' || c = '-'))
                    && colon < value.Length - 1
                    && (slash < 0 || colon < slash)
                    && (at < 0 || (at > 0 && at = authority.LastIndexOf('@')))
                    && not (value.Contains("::", StringComparison.Ordinal))
                    && not (value.Substring(colon + 1).Contains('@'))

    let private validBaseRef (value: string) =
        not (String.IsNullOrWhiteSpace value)
        && value.Length <= ChangesRules.maxBaseRefLength
        && not (value.StartsWith '-')
        && not (value |> Seq.exists (fun character -> Char.IsWhiteSpace character || Char.IsControl character))

    let private changeIdentityFromDto (dto: FileIdentityDto) : Result<FileIdentity, RuntimeError> = result {
        if not (ChangePaths.safe dto.Path) || ChangePaths.secretLike dto.Path then
            return! Error(InvalidInput $"change tracking path '{dto.Path}' is not an allowed repository-relative path")

        return! fileIdentityFromDto dto
    }

    let private changeTrackingFromDto (taskIdText: string) (dto: ChangeTrackingDto) : Result<ChangeTracking, RuntimeError> = result {
        let baseline = dto.Baseline

        if
            String.IsNullOrWhiteSpace dto.Name
            || dto.Name = "."
            || dto.Name = ".."
            || dto.Name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0
            || dto.Name.Contains('/')
            || dto.Name.Contains('\\')
        then
            return! Error(InvalidInput "change tracking name must be a safe directory name")
        if not (validRepositoryUrl dto.Url) then
            return! Error(InvalidInput "change tracking url must be a valid remote URL without credentials")
        if dto.Branch <> "task/" + taskIdText.ToLowerInvariant() then
            return! Error(InvalidInput "change tracking branch does not match task id")

        if not (commitIdRegex.IsMatch baseline.Base) then
            return! Error(InvalidInput "change baseline base must be a full lowercase object id")

        let! baseBranch =
            if baseline.BaseBranch = "" then Ok None
            elif validBaseRef baseline.BaseBranch then Ok(Some baseline.BaseBranch)
            else Error(InvalidInput "change baseline baseBranch is invalid")

        let! reviewed =
            dto.Reviewed
            |> List.map (fun entry -> result {
                let! scope = parseEvidenceKind entry.ReviewScope
                let! identity = changeIdentityFromDto entry.Identity

                if not (commitIdRegex.IsMatch entry.Snapshot) then
                    return! Error(InvalidInput $"reviewed change '{entry.Identity.Path}' snapshot must be a full lowercase tree id")

                return ({ ReviewScope = scope; Identity = identity; Snapshot = entry.Snapshot }: ReviewedChange)
            })
            |> collectResults

        let reviewedKeys =
            reviewed |> List.map (fun entry -> evidenceKindToString entry.ReviewScope, entry.Identity.Path)

        if reviewed.Length > ChangesRules.maxReviewed || not (allDistinct reviewedKeys) then
            return! Error(InvalidInput $"reviewed changes must be unique per scope and path and at most {ChangesRules.maxReviewed}")

        return
            ({
                Name = dto.Name
                Url = dto.Url
                Branch = dto.Branch
                Baseline = ({ Base = baseline.Base; BaseBranch = baseBranch }: ChangeBaseline)
                Reviewed = reviewed
            }
            : ChangeTracking)
    }

    let private checklistFromDto (taskIdText: string) (dto: ChecklistRoundDto) : Result<ChecklistRound, RuntimeError> = result {
        let! mandate = parseEvidenceKind dto.Mandate
        let! workItemId = nonEmpty "checklist WorkItem" dto.WorkItemId
        if dto.Criteria.IsEmpty || dto.Criteria.Length > ChecklistRules.maxCriteria then
            return! Error(InvalidInput $"checklist WorkItem '{workItemId}' must have 1..{ChecklistRules.maxCriteria} criteria")

        let! criteria =
            dto.Criteria
            |> List.map (fun criterion -> result {
                if not (criterionIdRegex.IsMatch criterion.Id) then
                    return! Error(InvalidInput $"checklist WorkItem '{workItemId}' has invalid criterion '{criterion.Id}'")

                let! text = nonEmpty $"checklist criterion '{criterion.Id}' text" criterion.Text
                if text.Length > ChecklistRules.maxText then
                    return! Error(InvalidInput $"checklist criterion '{criterion.Id}' text exceeds {ChecklistRules.maxText} characters")

                let! files = criterion.Files |> List.map (normalizeIncludePath taskIdText) |> collectResults
                if files <> criterion.Files || not (allDistinct files) then
                    return! Error(InvalidInput $"checklist criterion '{criterion.Id}' files must be normalized and unique")

                return ({ Id = criterion.Id; Text = text; Files = files }: ChecklistCriterion)
            })
            |> collectResults

        if not (allDistinct (criteria |> List.map _.Id)) then
            return! Error(InvalidInput $"checklist WorkItem '{workItemId}' has duplicate criterion IDs")

        if (criteria |> List.collect _.Files |> Set.ofList |> Set.count) > ChecklistRules.maxFiles then
            return! Error(InvalidInput $"checklist WorkItem '{workItemId}' exceeds {ChecklistRules.maxFiles} distinct files")

        if dto.Results.Length > ChecklistRules.maxResults then
            return! Error(InvalidInput $"checklist WorkItem '{workItemId}' exceeds {ChecklistRules.maxResults} results")

        let! results =
            dto.Results
            |> List.map (fun item -> result {
                if not (criteria |> List.exists (fun criterion -> criterion.Id = item.Id)) then
                    return! Error(InvalidInput $"checklist WorkItem '{workItemId}' result names unknown criterion '{item.Id}'")

                let! outcome =
                    match item.Outcome with
                    | WireKeys.Passed
                    | WireKeys.Failed -> result {
                        if item.EvidenceRefs.IsEmpty || item.EvidenceRefs.Length > ChecklistRules.maxRefs then
                            return! Error(InvalidInput $"checklist criterion '{item.Id}' requires 1..{ChecklistRules.maxRefs} evidence refs")
                        let! refs = item.EvidenceRefs |> List.map evidenceId |> collectResults
                        return if item.Outcome = WireKeys.Passed then Passed refs else Failed refs
                      }
                    | WireKeys.NotApplicable when
                        not (String.IsNullOrWhiteSpace item.Reason)
                        && item.Reason.Length <= ChecklistRules.maxText
                        && item.EvidenceRefs.IsEmpty
                        ->
                        Ok(NotApplicableCriterion item.Reason)
                    | _ -> Error(InvalidInput $"checklist criterion '{item.Id}' has an invalid outcome")

                let! files = item.Files |> List.map fileIdentityFromDto |> collectResults
                let! producerRole = optionalNonEmpty "checklist producerRole" (presentOrNone item.ProducerRole)
                let! producerId = optionalNonEmpty "checklist producerId" (presentOrNone item.ProducerId)

                if not (bindingIdRegex.IsMatch item.BindingId) then
                    return! Error(InvalidInput $"checklist criterion '{item.Id}' has malformed bindingId")

                let! recordedAt =
                    match DateTimeOffset.TryParse(item.RecordedAt, Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.RoundtripKind) with
                    | true, value -> Ok value
                    | false, _ -> Error(InvalidInput $"checklist criterion '{item.Id}' recordedAt must be an ISO-8601 timestamp")

                return
                    ({
                        CriterionId = item.Id
                        Outcome = outcome
                        Files = files
                        BindingId = item.BindingId
                        ProducerRole = producerRole
                        ProducerId = producerId
                        RecordedAt = recordedAt
                    }
                    : ChecklistResult)
            })
            |> collectResults

        return
            ({
                WorkItemId = workItemId
                Mandate = mandate
                Criteria = criteria
                Results = results
            }
            : ChecklistRound)
    }

    let private fromDtoCore (allowStoredUser: bool) (profiles: Map<string, EffectiveProfile>) (strictProfile: bool) (dto: TaskDto) = result {
        let! id = taskId dto.Id
        let! title = nonEmpty "task title" dto.Title
        let! created =
            match DateTimeOffset.TryParse(dto.Created, Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.RoundtripKind) with
            | true, value -> Ok value
            | false, _ -> Error(InvalidInput "created must be an ISO-8601 timestamp")
        let! kind = parseKind dto.Kind

        // production reads tolerate a fingerprint mismatch so
        // drift can be surfaced and reconciled; the strict built-in reader
        // still rejects unknown profiles and mismatched fingerprints.
        do!
            if String.IsNullOrWhiteSpace dto.Profile then
                Error(InvalidInput "profile is required")
            elif strictProfile then
                match Map.tryFind dto.Profile profiles with
                | None -> Error(InvalidInput $"unknown profile '{dto.Profile}'")
                | Some profile when profile.Fingerprint <> dto.ProfileFingerprint -> Error(InvalidInput $"{dto.Profile} profile fingerprint does not match")
                | Some _ -> Ok()
            elif String.IsNullOrWhiteSpace dto.ProfileFingerprint then
                Error(InvalidInput "profileFingerprint is required")
            else
                Ok()

        let! contractFingerprint =
            if dto.ContractFingerprint = "" then
                Ok ""
            elif String.IsNullOrWhiteSpace dto.ContractFingerprint then
                Error(InvalidInput "a recorded contract fingerprint cannot be blank")
            else
                Ok dto.ContractFingerprint
        if dto.ContractRevision < 1 || dto.StateRevision < 0 then
            return! Error(InvalidInput "revision values are out of range")
        let! evidence = dto.Evidence |> List.map evidenceFromDto |> collectResults
        let! acceptanceCriteria = dto.AcceptanceCriteria |> List.map acceptanceFromDto |> collectResults
        let! guards = dto.Guards |> List.map guardFromDto |> collectResults
        let! decisions = dto.Decisions |> List.map (decisionFromDto allowStoredUser) |> collectResults
        let! questions = dto.Questions |> List.map questionFromDto |> collectResults
        let! workItems = dto.WorkItems |> List.map workItemFromDto |> collectResults
        let! terminalHandoff =
            match dto.TerminalHandoff with
            | None -> Ok None
            | Some handoff -> handoffFromDto handoff |> Result.map Some
        let! completionHistory = dto.CompletionHistory |> List.map handoffFromDto |> collectResults
        let! checklists = dto.Checklists |> List.map (checklistFromDto id) |> collectResults
        let! changeTracking = dto.ChangeTracking |> List.map (changeTrackingFromDto id) |> collectResults
        if
            changeTracking.Length > ChangesRules.maxRepositories
            || not (allDistinct (changeTracking |> List.map _.Name.ToUpperInvariant()))
        then
            return! Error(InvalidInput $"change tracking names must be unique and at most {ChangesRules.maxRepositories}")
        let! suspension =
            match dto.Suspension with
            | None -> Ok None
            | Some item ->
                match DateTimeOffset.TryParse(item.SuspendedAt, Globalization.CultureInfo.InvariantCulture, Globalization.DateTimeStyles.RoundtripKind) with
                | true, parsed when not (String.IsNullOrWhiteSpace item.ReportId) && not (String.IsNullOrWhiteSpace item.Reason) ->
                    Ok(Some({ ReportId = item.ReportId; Reason = item.Reason; SuspendedAt = parsed }: Suspension))
                | _ -> Error(InvalidInput "suspension requires a report id, a reason and a valid suspendedAt timestamp")
        if suspension.IsSome && terminalHandoff.IsSome then
            return! Error(InvalidInput "a complete task cannot be suspended")
        if acceptanceCriteria.IsEmpty then
            return! Error(InvalidInput "a task requires at least one Acceptance Criterion")
        if workItems.IsEmpty then
            return! Error(InvalidInput "a task requires at least one WorkItem")
        let allItems = flattenItems workItems
        let allAcceptanceIds = acceptanceCriteria |> List.map _.Id
        let allWorkItemIds = allItems |> List.map _.Id
        if checklists.Length > ChecklistRules.maxRounds then
            return! Error(InvalidInput $"checklists must not exceed {ChecklistRules.maxRounds} rounds")
        if checklists |> List.exists (fun round -> not (List.contains round.WorkItemId allWorkItemIds)) then
            return! Error(InvalidInput "checklist references an unknown WorkItem")
        let allEvidenceIds = evidence |> List.map _.Evidence.Id
        let allGuardIds = guards |> List.map _.Id
        if (Set.ofList allAcceptanceIds).Count <> allAcceptanceIds.Length then
            return! Error(InvalidInput "Acceptance Criterion IDs must be unique")
        if (Set.ofList allWorkItemIds).Count <> allWorkItemIds.Length then
            return! Error(InvalidInput "WorkItem IDs must be unique")
        if (Set.ofList allEvidenceIds).Count <> allEvidenceIds.Length then
            return! Error(InvalidInput "Evidence IDs must be unique")
        if (Set.ofList allGuardIds).Count <> allGuardIds.Length then
            return! Error(InvalidInput "Guard IDs must be unique")
        let! profileGuardKeys =
            if (dto.ProfileGuardKeys |> List.map fst |> Set.ofList |> Set.count) <> dto.ProfileGuardKeys.Length then
                Error(InvalidInput "profile guard key provenance must be unique per Guard")
            else
                let keyMap = dto.ProfileGuardKeys |> Map.ofList
                let profileGuardIds =
                    guards
                    |> List.filter (fun guard -> guard.Origin = ProfileMaterialized)
                    |> List.map _.Id
                    |> Set.ofList
                let persistedIds = keyMap |> Map.keys |> Set.ofSeq
                let missing = Set.difference profileGuardIds persistedIds |> Set.toList
                let stale = Set.difference persistedIds profileGuardIds |> Set.toList

                if not missing.IsEmpty then
                    Error(InvalidInput $"profile guard key provenance is missing Guard '{missing.Head}'")
                elif not stale.IsEmpty then
                    Error(InvalidInput $"profile guard key provenance contains stale Guard '{stale.Head}'")
                elif keyMap |> Map.exists (fun _ key -> String.IsNullOrWhiteSpace key) then
                    Error(InvalidInput "profile guard key provenance values must be non-empty")
                else
                    Ok keyMap
        let validEvidenceIds =
            evidence
            |> List.filter (fun record -> record.Validity = Valid)
            |> List.map (fun record -> record.Evidence.Id)
        let unknownRefs =
            allItems
            |> List.collect _.AcceptanceRefs
            |> List.filter (fun reference -> not (List.contains reference allAcceptanceIds))
        if not unknownRefs.IsEmpty then
            return! Error(InvalidInput $"WorkItem references unknown Acceptance Criterion '{unknownRefs.Head}'")
        let unknownItemEvidence =
            allItems
            |> List.collect _.EvidenceRefs
            |> List.filter (fun reference -> not (List.contains reference validEvidenceIds))
        if not unknownItemEvidence.IsEmpty then
            return! Error(InvalidInput $"WorkItem references unknown or superseded Evidence '{unknownItemEvidence.Head}'")
        let unknownGuardTargets =
            guards
            |> List.choose (fun guard ->
                match guard.Target with
                | WorkItemTarget targetId when not (List.contains targetId allWorkItemIds) -> Some targetId
                | _ -> None)
        if not unknownGuardTargets.IsEmpty then
            return! Error(InvalidInput $"Guard references unknown WorkItem '{unknownGuardTargets.Head}'")
        let invalidEvidenceRefs =
            acceptanceCriteria
            |> List.collect (fun criterion ->
                match criterion.State with
                | Verified refs -> refs
                | Pending -> [])
            |> List.filter (fun reference -> not (List.contains reference validEvidenceIds))
        if not invalidEvidenceRefs.IsEmpty then
            return! Error(InvalidInput $"Acceptance Criterion references unknown or superseded evidence '{invalidEvidenceRefs.Head}'")
        do! validateWorkTreeDependencies workItems
        let task: TaskModel = {
            Id = id
            Title = title
            Created = created
            Kind = kind
            Profile = dto.Profile
            ProfileFingerprint = dto.ProfileFingerprint
            Objective = dto.Objective
            Scope = dto.Scope
            NonGoals = dto.NonGoals
            ContractFingerprint = contractFingerprint
            ContractRevision = dto.ContractRevision
            StateRevision = dto.StateRevision
            Evidence = evidence
            AcceptanceCriteria = acceptanceCriteria
            Guards = guards
            ProfileGuardKeys = profileGuardKeys
            Decisions = decisions
            Questions = questions
            WorkItems = workItems
            TerminalHandoff = terminalHandoff
            CompletionHistory = completionHistory
            Checklists = checklists
            ChangeTracking = changeTracking
            Suspension = suspension
        }

        do! validateDecisionGraph task
        return task
    }

    let fromDto profiles strictProfile dto = fromDtoCore false profiles strictProfile dto

    // Only task files loaded from the runtime sidecar may carry persisted User claims; pure deserialize rejects them.
    let internal fromStoredDto profiles strictProfile dto = fromDtoCore true profiles strictProfile dto

    let rec private workItemFromSpec (acceptanceIds: string list) (spec: WorkItemSpec) = result {
        let! validId = workItemId spec.Id
        let! validTitle = nonEmpty "work item title" spec.Title
        let! dependsOn = spec.DependsOn |> List.map workItemId |> collectResults
        let! children = spec.Children |> List.map (workItemFromSpec acceptanceIds) |> collectResults
        let workItem: WorkItem = {
            Id = validId
            Title = validTitle
            State = PendingWork
            Result = None
            AcceptanceRefs = acceptanceIds
            DependsOn = dependsOn
            EvidenceRefs = []
            Owner = None
            Children = children
        }
        return workItem
    }

    let create (profile: EffectiveProfile) request = result {
        let! id = taskId request.Id
        let! title = nonEmpty "task title" request.Title
        if request.AcceptanceCriteria.IsEmpty then
            return! Error(InvalidInput "create requires at least one Acceptance Criterion")
        if request.WorkItems.IsEmpty then
            return! Error(InvalidInput "create requires at least one WorkItem")
        let! acceptanceCriteria =
            request.AcceptanceCriteria
            |> List.map (fun (criterionId, text) -> result {
                let! validId = acceptanceId criterionId
                let! validText = nonEmpty "acceptance text" text
                return { Id = validId; Text = validText; State = Pending }
            })
            |> List.fold
                (fun state item -> result {
                    let! values = state
                    let! value = item
                    return value :: values
                })
                (Ok [])
            |> Result.map List.rev
        let acceptanceIds = acceptanceCriteria |> List.map _.Id
        let! workItems = request.WorkItems |> List.map (workItemFromSpec acceptanceIds) |> collectResults
        let allItems = flattenItems workItems
        let workIds = allItems |> List.map _.Id
        if Set.ofList acceptanceIds |> Set.count <> acceptanceIds.Length then
            return! Error(InvalidInput "Acceptance Criterion IDs must be unique")
        if Set.ofList workIds |> Set.count <> workIds.Length then
            return! Error(InvalidInput "WorkItem IDs must be unique")
        do! validateWorkTreeDependencies workItems
        do! validateNewLifecycleCycles [] workItems
        let materialized = syncProfileGuards [] Map.empty profile request.Kind false
        let task: TaskModel = {
            Id = id
            Title = title
            Created = DateTimeOffset.UtcNow
            Kind = request.Kind
            Profile = profile.Definition.Id
            ProfileFingerprint = profile.Fingerprint
            Objective = ""
            Scope = ""
            NonGoals = ""
            ContractFingerprint = ""
            ContractRevision = 1
            StateRevision = 0
            Evidence = []
            AcceptanceCriteria = acceptanceCriteria
            Guards = materialized |> List.map _.Guard
            ProfileGuardKeys =
                materialized
                |> List.choose (fun item -> item.Key |> Option.map (fun key -> item.Guard.Id, key))
                |> Map.ofList
            Decisions = []
            Questions = []
            WorkItems = workItems
            TerminalHandoff = None
            CompletionHistory = []
            Checklists = []
            ChangeTracking = []
            Suspension = None
        }

        do! validateDecisionGraph task
        return task
    }

    let private allWorkTerminal (task: TaskModel) =
        flattenItems task.WorkItems |> List.forall (fun item -> isTerminalState item.State)

    // Guard scope: a WorkItemTarget Guard sees the Evidence the WorkItem references; at beforeStart that
    // WorkItem has no completion refs yet, so it also sees refs of its completed direct dependencies.
    // A TaskTarget Guard sees task-level Evidence.
    let private guardEvidence (task: TaskModel) (guard: Guard) =
        match guard.Target with
        | TaskTarget -> task.Evidence
        | WorkItemTarget id ->
            match findWorkItem id task.WorkItems with
            | None -> []
            | Some item ->
                let dependencyRefs =
                    if guard.Checkpoint = BeforeStart then
                        item.DependsOn
                        |> List.choose (fun dependencyId -> findWorkItem dependencyId task.WorkItems)
                        |> List.filter (fun dependency -> dependency.State = DoneWork)
                        |> List.collect (fun dependency -> dependency.EvidenceRefs)
                    else
                        []

                item.EvidenceRefs @ dependencyRefs
                |> List.choose (fun reference -> task.Evidence |> List.tryFind (fun record -> record.Evidence.Id = reference))

    let private validEvidenceIds (task: TaskModel) =
        task.Evidence
        |> List.filter (fun record -> record.Validity = Valid)
        |> List.map (fun record -> record.Evidence.Id)

    let private retainedChecklistResults (task: TaskModel) (existing: ChecklistResult list) (added: ChecklistResult list) =
        let combined = existing @ added
        if combined.Length <= ChecklistRules.maxResults then
            combined
        else
            let valid = validEvidenceIds task |> Set.ofList
            combined
            |> List.rev
            |> List.fold
                (fun (seen, retained) item ->
                    let latest = not (Set.contains item.CriterionId seen)
                    let openFinding =
                        match item.Outcome with
                        | Failed refs -> refs |> List.exists valid.Contains
                        | _ -> false
                    Set.add item.CriterionId seen, if latest || openFinding then item :: retained else retained)
                (Set.empty, [])
            |> snd

    let latestChecklistRounds (task: TaskModel) : ChecklistRound list =
        task.Checklists
        |> List.distinctBy (fun round -> round.WorkItemId, round.Mandate)
        |> List.map (fun round ->
            task.Checklists
            |> List.filter (fun current -> current.WorkItemId = round.WorkItemId && current.Mandate = round.Mandate)
            |> List.last)

    let private currentChecklistResult (task: TaskModel) (workItemId: string) (mandate: EvidenceKind) (criterion: ChecklistCriterion) =
        task.Checklists
        |> List.filter (fun round -> round.WorkItemId = workItemId && round.Mandate = mandate)
        |> List.collect (fun round ->
            round.Criteria
            |> List.tryFind (fun candidate -> candidate.Id = criterion.Id && Set.ofList candidate.Files = Set.ofList criterion.Files)
            |> Option.map (fun _ -> round.Results |> List.filter (fun result -> result.CriterionId = criterion.Id))
            |> Option.defaultValue [])
        |> List.tryLast

    let private checklistEvidenceLapsed (task: TaskModel) =
        let valid = validEvidenceIds task

        latestChecklistRounds task
        |> List.exists (fun round ->
            round.Criteria
            |> List.exists (fun criterion ->
                match currentChecklistResult task round.WorkItemId round.Mandate criterion with
                | Some { Outcome = Passed refs } -> refs |> List.exists (fun reference -> not (List.contains reference valid))
                | _ -> false))

    let private findingIdsOf (task: TaskModel) (mandate: EvidenceKind) =
        let checklistFindings =
            task.Checklists
            |> List.filter (fun round -> round.Mandate = mandate)
            |> List.collect _.Results
            |> List.collect (fun result ->
                match result.Outcome with
                | Failed refs -> refs
                | _ -> [])

        checklistFindings |> List.distinct

    let private openChecklistFindings (task: TaskModel) =
        let valid = validEvidenceIds task

        task.Checklists
        |> List.collect _.Results
        |> List.collect (fun result ->
            match result.Outcome with
            | Failed refs -> refs
            | _ -> [])
        |> List.distinct
        |> List.filter (fun reference -> List.contains reference valid)

    let private attachedRecords (task: TaskModel) (references: string list) =
        references
        |> List.choose (fun reference -> task.Evidence |> List.tryFind (fun record -> record.Evidence.Id = reference))

    // independent production needs concrete, distinct producer
    // identities. Independence is proven against the guarded WorkItem's effective
    // owner; a TaskTarget guard has no owner identity and stays unsatisfied.
    let private guardSatisfied (task: TaskModel) (guard: Guard) =
        match guard.Disposition with
        | GuardDisposition.NotApplicable reference
        | GuardDisposition.Waived reference -> dispositionSatisfied task guard reference
        | GuardDisposition.Applicable ->
            match guard.Requirement with
            | EvidenceRequired requirement ->
                let matching =
                    guardEvidence task guard
                    |> List.filter (fun record ->
                        record.Validity = Valid
                        && record.Evidence.Kind = requirement.Kind
                        && (requirement.ProducerRole |> Option.forall (fun role -> record.Evidence.ProducerRole = Some role)))
                    // a WorkItem may reference the same Evidence more
                    // than once; each distinct Evidence counts once toward
                    // MinimumCount and independent-producer satisfaction.
                    |> List.distinctBy (fun record -> record.Evidence.Id)

                if requirement.RequireIndependentProducer then
                    match guard.Target with
                    | TaskTarget -> false
                    | WorkItemTarget targetId ->
                        match effectiveOwner task targetId |> Option.bind (fun owner -> owner.AgentId) with
                        | None -> false
                        | Some ownerAgentId ->
                            matching
                            |> List.filter (fun record ->
                                match record.Evidence.ProducerId with
                                | Some producerId -> producerId <> ownerAgentId
                                | None -> false)
                            |> List.length
                            >= requirement.MinimumCount
                else
                    matching.Length >= requirement.MinimumCount
            | ChecklistRequired mandate ->
                match guard.Target with
                | WorkItemTarget targetId -> task.Checklists |> List.exists (fun round -> round.WorkItemId = targetId && round.Mandate = mandate)
                | TaskTarget -> false

    let private beforeStartGuards (task: TaskModel) (workItem: WorkItem) =
        task.Guards
        |> List.filter (fun guard ->
            guard.Checkpoint = BeforeStart
            && (match guard.Target with
                | TaskTarget -> true
                | WorkItemTarget id -> id = workItem.Id))

    let private beforeCompleteGuardsForWorkItem (task: TaskModel) (workItem: WorkItem) =
        task.Guards
        |> List.filter (fun guard ->
            guard.Checkpoint = BeforeComplete
            && (match guard.Target with
                | TaskTarget -> false
                | WorkItemTarget id -> id = workItem.Id))

    let reviewScopeKinds (guards: Guard list) =
        guards
        |> List.choose (fun guard ->
            match guard.Disposition, guard.Requirement with
            | GuardDisposition.Applicable, EvidenceRequired requirement -> Some requirement.Kind
            | GuardDisposition.Applicable, ChecklistRequired mandate -> Some mandate
            | _ -> None)
        |> List.filter isReviewScope

    let completionReviewScopes (task: TaskModel) command =
        match command with
        | CompleteWorkItem(id, _) ->
            findWorkItem id task.WorkItems
            |> Option.map (beforeCompleteGuardsForWorkItem task)
            |> Option.defaultValue []
            |> reviewScopeKinds
        | CompleteTask _ ->
            task.Guards
            |> List.filter (fun guard -> guard.Checkpoint = BeforeComplete && guard.Target = TaskTarget)
            |> reviewScopeKinds
        | _ -> []
        |> List.distinct

    let private planApproved (task: TaskModel) =
        task.Decisions
        |> List.exists (fun decision ->
            decision.Authority = User
            && decision.Kind = UserDecision
            && decision.Targets |> List.contains (PlanApprovalTarget task.Id))

    let readiness (task: TaskModel) (workItem: WorkItem) =
        match workItem.State with
        | PendingWork ->
            let unmet =
                workItem.DependsOn
                |> List.filter (fun dependency ->
                    match findWorkItem dependency task.WorkItems with
                    | Some target -> not (isTerminalState target.State)
                    | None -> true)

            let unmetGuards =
                beforeStartGuards task workItem
                |> List.filter (fun guard -> not (guardSatisfied task guard))
                |> List.map (fun guard -> UnmetGuard guard.Id)

            let openQuestions =
                openQuestionsForWorkItem task workItem.Id |> List.map (fun question -> OpenQuestion question.Id)

            let planApproval =
                if task.Kind = Execution && not (planApproved task) then
                    [ PlanApprovalRequired ]
                else
                    []

            let suspended =
                match task.Suspension with
                | Some suspension -> [ TaskSuspended suspension.ReportId ]
                | None -> []

            let reasons =
                suspended @ planApproval @ (unmet |> List.map UnmetDependency) @ unmetGuards @ openQuestions

            if reasons.IsEmpty then Ready else NotReady reasons
        | _ -> NotReady [ WorkItemNotPending ]

    let private describeReadiness (task: TaskModel) reasons =
        reasons
        |> List.map (fun reason ->
            match reason with
            | PlanApprovalRequired -> "planApprovalRequired: the execution plan needs approve-plan before work starts"
            | WorkItemNotPending -> "work item is not pending"
            | UnmetDependency id -> $"dependency '{id}' is not satisfied"
            | UnmetGuard id ->
                match task.Guards |> List.tryFind (fun guard -> guard.Id = id) with
                | Some guard ->
                    match guard.Requirement with
                    | ChecklistRequired _ -> $"{ChecklistCodes.required}: guard '{id}' needs a registered checklist"
                    | _ -> $"guard '{id}' is not satisfied"
                | None -> $"guard '{id}' is not satisfied"
            | OpenQuestion id -> $"question '{id}' is open"
            | TaskSuspended id -> $"task is suspended by blocking report '{id}'; resume requires User authority")
        |> String.concat "; "

    let ancestorIsActive (ancestor: WorkItem) = ancestor.State = ActiveWork

    let private startEligibility (task: TaskModel) (id: string) =
        match findWorkItem id task.WorkItems with
        | None -> Error(NotFound $"WorkItem '{id}' was not found")
        | Some _ when not (isTaskOpen task) -> Error(InvalidTransition "a complete task cannot start work")
        | Some item when item.State <> PendingWork -> Error(InvalidTransition $"WorkItem '{id}' must be pending before it starts")
        | Some item ->
            match readiness task item with
            | NotReady reasons -> Error(InvalidTransition $"WorkItem '{id}' is not ready: {describeReadiness task reasons}")
            | Ready ->
                match ancestorItems id task.WorkItems |> List.tryFind (ancestorIsActive >> not) with
                | Some ancestor -> Error(InvalidTransition $"WorkItem '{id}' cannot start while ancestor '{ancestor.Id}' is {stateName ancestor.State}")
                | None ->
                    match
                        ancestorItems id task.WorkItems
                        |> List.tryFind (fun ancestor -> questionBlocksWorkItem task ancestor.Id)
                    with
                    | Some ancestor -> Error(InvalidTransition $"WorkItem '{id}' cannot start while ancestor '{ancestor.Id}' is blocked by an open question")
                    | None -> Ok()

    let canStartWorkItem (task: TaskModel) (id: string) = startEligibility task id

    let private allAcceptanceVerified (task: TaskModel) =
        task.AcceptanceCriteria
        |> List.forall (fun criterion ->
            match criterion.State with
            | Verified refs -> not refs.IsEmpty
            | Pending -> false)

    let private normalizeGuardSpec (task: TaskModel) (spec: GuardSpec) : Result<GuardSpec, RuntimeError> = result {
        let! id = guardId spec.Id
        let! target =
            match spec.Target with
            | TaskTarget -> Ok TaskTarget
            | WorkItemTarget targetId -> result {
                let! validId = workItemId targetId

                if findWorkItem validId task.WorkItems |> Option.isNone then
                    return! Error(InvalidInput $"guard '{spec.Id}' targets unknown WorkItem '{validId}'")

                return WorkItemTarget validId
              }
        let! requirement =
            match spec.Requirement with
            | EvidenceRequired value -> result {
                if value.MinimumCount < 1 then
                    return! Error(InvalidInput "guard minimumCount must be at least 1")

                if value.RequireIndependentProducer && target = TaskTarget then
                    return! Error(InvalidInput $"guard '{id}' {independentTaskGuardMessage}")

                let! producerRole = optionalNonEmpty "guard producerRole" value.ProducerRole
                return EvidenceRequired { value with ProducerRole = producerRole }
              }
            | ChecklistRequired mandate -> result {
                if target = TaskTarget || spec.Checkpoint <> BeforeStart then
                    return! Error(InvalidInput "a checklistRequired guard must target a WorkItem before start")
                match target with
                | WorkItemTarget targetId ->
                    match findWorkItem targetId task.WorkItems with
                    | Some item when item.State <> PendingWork ->
                        return! Error(InvalidTransition $"checklistRequired guard '{id}' requires Pending WorkItem '{targetId}'")
                    | _ -> ()
                | TaskTarget -> ()
                if
                    spec.Applicability <> Always
                    && spec.Applicability <> ExplicitDecision MinimumAuthority.UserAuthority
                then
                    return! Error(InvalidInput "a checklistRequired guard applicability must be always or explicitDecision:user")
                if spec.Waiver <> NotWaivable && spec.Waiver <> WaivableBy MinimumAuthority.UserAuthority then
                    return! Error(InvalidInput "a checklistRequired guard waiver must be notWaivable or waivableBy:user")
                return ChecklistRequired mandate
              }
        return { spec with Id = id; Target = target; Requirement = requirement }
    }

    let private validateGuardSpec (task: TaskModel) (spec: GuardSpec) =
        normalizeGuardSpec task spec
        |> Result.map (fun normalized -> {
            Id = normalized.Id
            Target = normalized.Target
            Checkpoint = normalized.Checkpoint
            Origin = TaskDesign
            Requirement = normalized.Requirement
            Applicability = normalized.Applicability
            Waiver = normalized.Waiver
            Disposition = GuardDisposition.Applicable
        })

    // Completion may attach only known, still-Valid Evidence to the WorkItem.
    let private validatedCompletionEvidence (task: TaskModel) (refs: string list) = result {
        let! validRefs = refs |> List.map evidenceId |> collectResults
        let knownIds = task.Evidence |> List.map _.Evidence.Id
        let missing = validRefs |> List.filter (fun reference -> not (List.contains reference knownIds))

        if not missing.IsEmpty then
            return! Error(InvalidInput $"completion references unknown Evidence '{missing.Head}'")

        let validIds = validEvidenceIds task
        let superseded = validRefs |> List.filter (fun reference -> not (List.contains reference validIds))

        if not superseded.IsEmpty then
            return! Error(InvalidInput $"completion references superseded Evidence '{superseded.Head}'")

        return validRefs
    }

    // The canonical mechanical completion invariant for CompleteTask.
    let private taskCompletionGuards (task: TaskModel) = task.Guards |> List.filter (fun guard -> guard.Checkpoint = BeforeComplete)

    let canCompleteTask (task: TaskModel) =
        allAcceptanceVerified task
        && allWorkTerminal task
        && not (hasOpenTaskWideQuestion task)
        && (taskCompletionGuards task |> List.forall (guardSatisfied task))

    // reopening invalidates exactly the named targets, clears the
    // current handoff into immutable history, and returns the task to Open. Existing
    // Evidence/Decisions remain untouched history.
    let private applyReopen (task: TaskModel) (request: ReopenRequest) =
        let targets = request.Targets

        let acceptanceCriteria =
            task.AcceptanceCriteria
            |> List.map (fun criterion ->
                if
                    targets |> List.contains (ReopenTarget.AcceptanceCriterionTarget criterion.Id)
                    && criterion.State <> Pending
                then
                    { criterion with State = Pending }
                else
                    criterion)

        let rec applyItems (items: WorkItem list) =
            items
            |> List.map (fun item ->
                let reopened =
                    targets |> List.contains (ReopenTarget.WorkItemTarget item.Id) && isTerminalState item.State

                {
                    item with
                        State = (if reopened then PendingWork else item.State)
                        // Non-Task Result field: this is the WorkItem record payload.
                        Result = (if reopened then None else item.Result)
                        Children = applyItems item.Children
                })

        let guards =
            task.Guards
            |> List.map (fun guard ->
                if
                    targets |> List.contains (ReopenTarget.GuardTarget guard.Id)
                    && guard.Disposition <> GuardDisposition.Applicable
                then
                    { guard with Disposition = GuardDisposition.Applicable }
                else
                    guard)

        archiveHandoff {
            task with
                AcceptanceCriteria = acceptanceCriteria
                WorkItems = applyItems task.WorkItems
                Guards = guards
        }

    let private reopenInvalidWorkItems (task: TaskModel) =
        let rec apply (items: WorkItem list) =
            items
            |> List.map (fun item ->
                let children = apply item.Children

                let reopened =
                    item.State = DoneWork
                    && (task.Guards
                        |> List.filter (fun guard ->
                            guard.Checkpoint = BeforeComplete
                            && (match guard.Target with
                                | WorkItemTarget targetId -> targetId = item.Id
                                | TaskTarget -> false))
                        |> List.exists (fun guard -> not (guardSatisfied task guard)))

                {
                    item with
                        State = (if reopened then PendingWork else item.State)
                        // Non-Task Result field: this is the WorkItem record payload.
                        Result = (if reopened then None else item.Result)
                        Children = children
                })

        apply task.WorkItems

    let private reopenNonTerminalParents (items: WorkItem list) =
        // Explicit return type disambiguates WorkItem from WorkItemDto, which
        // share the State/Children labels used by the copy-and-update below.
        let rec fix (item: WorkItem) : WorkItem =
            let children = item.Children |> List.map fix
            let hasNonTerminalChild = children |> List.exists (fun child -> not (isTerminalState child.State))
            let reopened = item.State = DoneWork && hasNonTerminalChild

            {
                item with
                    State = (if reopened then PendingWork else item.State)
                    // Non-Task Result field: this is the WorkItem record payload.
                    Result = (if reopened then None else item.Result)
                    Children = children
            }

        items |> List.map fix

    // Cascade steps 3-6: deterministic Evidence invalidation cascade.
    let private invalidationCascade (task: TaskModel) =
        let workItems = reopenNonTerminalParents (reopenInvalidWorkItems task)

        let next = { task with WorkItems = workItems }

        if not (isTaskOpen next) && (not (canCompleteTask next) || checklistEvidenceLapsed next) then
            archiveHandoff next
        else
            next

    type private AuthorizationOutcome =
        | ReuseDecision of DecisionRef
        | NewDecision of Decision

    let private authorize
        (now: DateTimeOffset)
        (task: TaskModel)
        (operation: string)
        (decisionKind: DecisionKind)
        (operationTarget: DecisionTarget)
        (minimumAuthority: MinimumAuthority)
        (decisionRef: DecisionRef option)
        (trustedContext: TrustedDecisionContext option)
        : Result<AuthorizationOutcome, RuntimeError> = result {
        let! target = validateDecisionTarget task operationTarget

        match decisionRef with
        | Some(DecisionRef referenceId) ->
            match findDecision referenceId task.Decisions with
            | None -> return! Error(NotFound $"Decision '{referenceId}' was not found")
            | Some decision when decision.Kind <> decisionKind ->
                return!
                    Error(
                        InvalidInput
                            $"Decision '{referenceId}' has kind {decisionKindToString decision.Kind}; operation requires kind {decisionKindToString decisionKind}"
                    )
            | Some decision when not (decision.Targets |> List.contains target) ->
                return! Error(InvalidInput $"Decision '{referenceId}' does not authorize the exact operation {decisionTargetToString target}")
            | Some decision when decisionAuthorizes decision minimumAuthority target -> return ReuseDecision(DecisionRef referenceId)
            | Some _ ->
                return!
                    Error(
                        AuthorityDenied(
                            {
                                RequiredAuthority = minimumAuthority
                                Operation = operation
                                DecisionKind = Some decisionKind
                                Target = Some target
                                DecisionRefStatus = DecisionRefStatus.Present
                            },
                            $"Decision '{referenceId}' matches the operation but does not provide {minimumAuthorityToString minimumAuthority} authority"
                        )
                    )
        | None ->
            let trustedDecision =
                match trustedContext with
                | Some context when
                    minimumAuthority = MinimumAuthority.UserAuthority
                    && context.TaskId = task.Id
                    && context.StateRevision = task.StateRevision
                    && context.Operation = operation
                    && context.Kind = decisionKind
                    && context.Target = target
                    && not (String.IsNullOrWhiteSpace context.ConfirmationRef)
                    ->
                    Some(
                        NewDecision {
                            Id = nextDecisionId task
                            Authority = User
                            Kind = decisionKind
                            Targets = [ target ]
                            Rationale = $"trusted User confirmation for {operation} on {decisionTargetToString target}"
                            CreatedAt = now
                            ConfirmationRef = Some context.ConfirmationRef
                        }
                    )
                | _ -> None

            match trustedDecision with
            | Some decision -> return decision
            | None ->
                if minimumAuthority <> MinimumAuthority.CoordinatorAuthority then
                    return!
                        Error(
                            AuthorityDenied(
                                {
                                    RequiredAuthority = minimumAuthority
                                    Operation = operation
                                    DecisionKind = Some decisionKind
                                    Target = Some target
                                    DecisionRefStatus = DecisionRefStatus.Absent
                                },
                                $"operation requires {minimumAuthorityToString minimumAuthority} authority; ordinary Coordinator invocation cannot authorize it"
                            )
                        )
                else
                    // Atomic creation avoids relying on model-supplied authority.
                    let decision: Decision = {
                        Id = nextDecisionId task
                        Authority = Coordinator
                        Kind = decisionKind
                        Targets = [ target ]
                        Rationale = $"coordinator authorization for {decisionTargetToString target}"
                        CreatedAt = now
                        ConfirmationRef = None
                    }

                    return NewDecision decision
    }

    let private validateContractPatch (task: TaskModel) (patch: ContractPatch) : Result<ContractPatch, RuntimeError> =
        match patch with
        | ContractPatch.AddAcceptanceCriterion draft -> result {
            let! id = acceptanceId draft.Id
            let! text = nonEmpty "acceptance text" draft.Text

            if findAcceptance id task.AcceptanceCriteria |> Option.isSome then
                return! Error(InvalidInput $"Acceptance Criterion '{id}' already exists")

            return ContractPatch.AddAcceptanceCriterion { Id = id; Text = text }
          }
        | ContractPatch.AddGuard spec -> result {
            let! normalized = normalizeGuardSpec task spec

            if task.Guards |> List.exists (fun guard -> guard.Id = normalized.Id) then
                return! Error(InvalidInput $"guard '{normalized.Id}' already exists")

            return ContractPatch.AddGuard normalized
          }
        | ContractPatch.RemoveGuard id -> result {
            let! valid = guardId id

            if task.Guards |> List.exists (fun guard -> guard.Id = valid) |> not then
                return! Error(InvalidInput $"guard '{valid}' was not found")

            // Decisions are historical records and must keep a valid target,
            // so a guard that any Decision references, directly or inside a
            // reopen target, stays in the contract.
            let referencedByHistory =
                task.Decisions
                |> List.exists (fun decision ->
                    decision.Targets
                    |> List.exists (function
                        | GuardDispositionTarget target -> target = valid
                        | ReopenTaskTarget(_, targets) -> targets |> List.contains (ReopenTarget.GuardTarget valid)
                        | _ -> false))

            if referencedByHistory then
                return! Error(InvalidInput $"guard '{valid}' is referenced by a Decision and cannot be removed; use a disposition instead")

            return ContractPatch.RemoveGuard valid
          }
        | ContractPatch.UpdateAcceptanceCriterion(id, text) -> result {
            let! validId = acceptanceId id

            if findAcceptance validId task.AcceptanceCriteria |> Option.isNone then
                return! Error(InvalidInput $"Acceptance Criterion '{validId}' was not found")

            let! validText = nonEmpty "acceptance text" text
            return ContractPatch.UpdateAcceptanceCriterion(validId, validText)
          }
        | ContractPatch.RemoveAcceptanceCriterion id -> result {
            let! validId = acceptanceId id

            if findAcceptance validId task.AcceptanceCriteria |> Option.isNone then
                return! Error(InvalidInput $"Acceptance Criterion '{validId}' was not found")

            return ContractPatch.RemoveAcceptanceCriterion validId
          }
        | ContractPatch.SetObjective text -> nonEmpty "contract objective" text |> Result.map ContractPatch.SetObjective
        | ContractPatch.SetScope text -> nonEmpty "contract scope" text |> Result.map ContractPatch.SetScope
        | ContractPatch.SetNonGoals text -> nonEmpty "contract nonGoals" text |> Result.map ContractPatch.SetNonGoals
        | ContractPatch.AddWorkItem draft -> result {
            let! id = workItemId draft.Id
            let! title = nonEmpty "work item title" draft.Title
            let! dependencies = draft.DependsOn |> List.map workItemId |> collectResults
            let! parent =
                match draft.ParentId with
                | None -> Ok None
                | Some parentId -> workItemId parentId |> Result.map Some
            if findWorkItem id task.WorkItems |> Option.isSome then
                return! Error(InvalidInput $"WorkItem '{id}' already exists")
            if
                task.Decisions
                |> List.exists (fun decision -> decision.Targets |> List.contains (WorkItemPatchTarget id))
            then
                return! Error(InvalidTransition $"WorkItem id '{id}' is retained in patch history and cannot be reused")
            if dependencies.Length <> (Set.ofList dependencies).Count then
                return! Error(InvalidInput "dependencies must be unique")
            match parent with
            | None when id.Contains '.' -> return! Error(InvalidInput "root WorkItem id must not contain a hierarchical suffix")
            | Some parentId when
                not (id.StartsWith(parentId + ".", StringComparison.Ordinal))
                || id.Substring(parentId.Length + 1).Contains '.'
                ->
                return! Error(InvalidInput "child WorkItem id must identify its immediate parent")
            | Some parentId ->
                match findWorkItem parentId task.WorkItems with
                | None -> return! Error(InvalidInput $"parent WorkItem '{parentId}' was not found")
                | Some item when item.State <> PendingWork && item.State <> ActiveWork -> return! Error(InvalidTransition "parent must be pending or active")
                | _ -> ()
            | _ -> ()
            return
                ContractPatch.AddWorkItem {
                    Id = id
                    Title = title
                    ParentId = parent
                    DependsOn = dependencies |> List.sort
                }
          }
        | ContractPatch.UpdateWorkItem(id, title) -> result {
            let! validId = workItemId id
            let! validTitle = nonEmpty "work item title" title
            match findWorkItem validId task.WorkItems with
            | None -> return! Error(InvalidInput $"WorkItem '{validId}' was not found")
            | Some item when item.State <> PendingWork -> return! Error(InvalidTransition "only pending WorkItems may be updated")
            | Some item when item.Title = validTitle -> return! Error(InvalidInput "work item update must change the title")
            | _ -> return ContractPatch.UpdateWorkItem(validId, validTitle)
          }
        | ContractPatch.RemoveWorkItem id -> result {
            let! validId = workItemId id
            match findWorkItem validId task.WorkItems with
            | None -> return! Error(InvalidInput $"WorkItem '{validId}' was not found")
            | Some({ Result = None } as item) when
                item.State = PendingWork
                && item.Children.IsEmpty
                && item.EvidenceRefs.IsEmpty
                && item.Owner.IsNone
                && (flattenItems task.WorkItems).Length > 1
                ->
                let referencedByHistory =
                    task.Decisions
                    |> List.exists (fun decision ->
                        decision.Targets
                        |> List.exists (function
                            | SkipWorkItemTarget target
                            | RequirementChangeTarget target
                            | WorkItemPatchTarget target -> target = validId
                            | ReopenTaskTarget(_, targets) ->
                                targets
                                |> List.exists (function
                                    | ReopenTarget.WorkItemTarget target -> target = validId
                                    | _ -> false)
                            | _ -> false))
                let referencedByPolicy =
                    (task.Guards |> List.exists (fun guard -> guard.Target = WorkItemTarget validId))
                    || (task.Questions
                        |> List.exists (fun question ->
                            match question.Impact with
                            | WorkItems ids -> List.contains validId ids
                            | TaskWide -> false))
                let hasIncomingDependency =
                    flattenItems task.WorkItems
                    |> List.exists (fun candidate -> candidate.Id <> validId && List.contains validId candidate.DependsOn)
                let hasChecklistRounds = task.Checklists |> List.exists (fun round -> round.WorkItemId = validId)
                if referencedByHistory then
                    return! Error(InvalidTransition "a WorkItem referenced by historical decision targets cannot be removed")
                elif referencedByPolicy then
                    return! Error(InvalidTransition "a WorkItem referenced by a guard or question cannot be removed")
                elif hasIncomingDependency then
                    return! Error(InvalidTransition "a WorkItem with dependent WorkItems cannot be removed")
                elif hasChecklistRounds then
                    return! Error(InvalidTransition "a WorkItem with registered checklist rounds cannot be removed")
                else
                    return ContractPatch.RemoveWorkItem validId
            | _ -> return! Error(InvalidTransition "only a non-last, unowned, evidence-free pending leaf may be removed")
          }
        | ContractPatch.SetDependencies(id, dependencies) -> result {
            let! validId = workItemId id
            let! validDependencies = dependencies |> List.map workItemId |> collectResults
            if (Set.ofList validDependencies).Count <> validDependencies.Length then
                return! Error(InvalidInput "dependencies must be unique")

            match findWorkItem validId task.WorkItems with
            | None -> return! Error(InvalidInput $"WorkItem '{validId}' was not found")
            | Some item when item.State <> PendingWork -> return! Error(InvalidTransition "dependencies may change only on pending WorkItems")
            | Some item when Set.ofList item.DependsOn = Set.ofList validDependencies ->
                return! Error(InvalidInput "dependency update must change the dependency set")
            | Some _ -> return ContractPatch.SetDependencies(validId, validDependencies |> List.sort)
          }

    // a Draft guard removal is limited to task-design guards;
    // profile-materialized obligations are never manually deleted.
    let private validateDraftGuardRemoval (task: TaskModel) (patch: ContractPatch) =
        match patch with
        | ContractPatch.RemoveGuard id ->
            match task.Guards |> List.tryFind (fun guard -> guard.Id = id) with
            | Some guard when guard.Origin = ProfileMaterialized ->
                Error(InvalidInput $"guard '{id}' is profile-materialized and cannot be removed from a draft contract")
            | _ -> Ok()
        | _ -> Ok()

    // post-baseline authority is fixed per operation. RemoveGuard is
    // forbidden after baseline; weakening prose/AC operations require User.
    let private baselinedPatchAuthority (task: TaskModel) (patch: ContractPatch) : Result<MinimumAuthority, RuntimeError> =
        match patch with
        | ContractPatch.AddAcceptanceCriterion _
        | ContractPatch.AddGuard _ -> Ok MinimumAuthority.CoordinatorAuthority
        | ContractPatch.RemoveGuard _ -> Error(InvalidInput "a baselined guard cannot be physically removed; use a disposition or a profile/contract revision")
        | ContractPatch.UpdateAcceptanceCriterion _
        | ContractPatch.RemoveAcceptanceCriterion _
        | ContractPatch.SetObjective _
        | ContractPatch.SetScope _
        | ContractPatch.SetNonGoals _ -> Ok MinimumAuthority.UserAuthority
        | ContractPatch.AddWorkItem _ -> Ok MinimumAuthority.CoordinatorAuthority
        | ContractPatch.UpdateWorkItem _
        | ContractPatch.RemoveWorkItem _ -> Ok MinimumAuthority.UserAuthority
        | ContractPatch.SetDependencies(id, dependencies) ->
            let oldSet =
                findWorkItem id task.WorkItems
                |> Option.map (fun item -> Set.ofList item.DependsOn)
                |> Option.defaultValue Set.empty
            let newSet = Set.ofList dependencies
            if Set.isSubset oldSet newSet then
                Ok MinimumAuthority.CoordinatorAuthority
            else
                Ok MinimumAuthority.UserAuthority

    let private applyContractPatch (task: TaskModel) (patch: ContractPatch) =
        match patch with
        | ContractPatch.AddAcceptanceCriterion draft -> {
            task with
                AcceptanceCriteria = task.AcceptanceCriteria @ [ { Id = draft.Id; Text = draft.Text; State = Pending } ]
          }
        | ContractPatch.AddGuard spec ->
            let guard = {
                Id = spec.Id
                Target = spec.Target
                Checkpoint = spec.Checkpoint
                Origin = TaskDesign
                Requirement = spec.Requirement
                Applicability = spec.Applicability
                Waiver = spec.Waiver
                Disposition = GuardDisposition.Applicable
            }

            { task with Guards = task.Guards @ [ guard ] }
        | ContractPatch.RemoveGuard id -> { task with Guards = task.Guards |> List.filter (fun guard -> guard.Id <> id) }
        | ContractPatch.UpdateAcceptanceCriterion(id, text) ->
            // a Verified criterion is bound to its recorded text, so
            // a text change invalidates that verification and returns the criterion
            // to Pending. Evidence history itself is retained, not superseded.
            {
                task with
                    AcceptanceCriteria =
                        task.AcceptanceCriteria
                        |> List.map (fun criterion ->
                            if criterion.Id = id then
                                if criterion.Text = text then
                                    criterion
                                else
                                    { criterion with Text = text; State = Pending }
                            else
                                criterion)
            }
        | ContractPatch.RemoveAcceptanceCriterion id ->
            // acceptanceRefs are traceability only. Removing the
            // criterion must prune the now-dangling references from every
            // WorkItem; otherwise the persisted sidecar fails to re-read.
            let rec pruneAcceptanceRefs (items: WorkItem list) =
                items
                |> List.map (fun item -> {
                    item with
                        AcceptanceRefs = item.AcceptanceRefs |> List.filter (fun reference -> reference <> id)
                        Children = pruneAcceptanceRefs item.Children
                })

            {
                task with
                    AcceptanceCriteria = task.AcceptanceCriteria |> List.filter (fun criterion -> criterion.Id <> id)
                    WorkItems = pruneAcceptanceRefs task.WorkItems
            }
        | ContractPatch.SetObjective text -> { task with Objective = text }
        | ContractPatch.SetScope text -> { task with Scope = text }
        | ContractPatch.SetNonGoals text -> { task with NonGoals = text }
        | ContractPatch.AddWorkItem draft ->
            let item = {
                Id = draft.Id
                Title = draft.Title
                State = PendingWork
                Result = None
                AcceptanceRefs = task.AcceptanceCriteria |> List.map _.Id
                DependsOn = draft.DependsOn
                Owner = None
                EvidenceRefs = []
                Children = []
            }
            match draft.ParentId with
            | None -> { task with WorkItems = task.WorkItems @ [ item ] }
            | Some parent -> {
                task with
                    WorkItems = mapWorkItem parent (fun (current: WorkItem) -> { current with Children = current.Children @ [ item ] }) task.WorkItems
              }
        | ContractPatch.UpdateWorkItem(id, title) -> {
            task with
                WorkItems = mapWorkItem id (fun item -> { item with Title = title }) task.WorkItems
          }
        | ContractPatch.RemoveWorkItem id ->
            let rec remove (items: WorkItem list) =
                items
                |> List.choose (fun (item: WorkItem) ->
                    if item.Id = id then
                        None
                    else
                        Some { item with Children = remove item.Children })
            { task with WorkItems = remove task.WorkItems }
        | ContractPatch.SetDependencies(id, dependencies) -> {
            task with
                WorkItems = mapWorkItem id (fun item -> { item with DependsOn = dependencies }) task.WorkItems
          }

    let private workItemPatchDetails (task: TaskModel) (patch: ContractPatch) =
        let itemId =
            match patch with
            | ContractPatch.AddWorkItem draft -> Some draft.Id
            | ContractPatch.UpdateWorkItem(id, _)
            | ContractPatch.RemoveWorkItem id
            | ContractPatch.SetDependencies(id, _) -> Some id
            | _ -> None

        match itemId with
        | None -> None
        | Some id ->
            let after = applyContractPatch task patch
            let snapshot items =
                findWorkItem id items
                |> Option.map
                    (fun
                        ({
                             Id = itemId
                             Title = title
                             State = state
                             Result = result
                             DependsOn = dependsOn
                             EvidenceRefs = evidenceRefs
                             Children = children
                         }: WorkItem) ->
                        JsonSerializer.Serialize {|
                            id = itemId
                            title = title
                            state = stateName state
                            result = result
                            dependsOn = dependsOn
                            evidenceRefs = evidenceRefs
                            children = children |> List.map _.Id
                        |})
                |> Option.defaultValue "null"

            let patchText =
                match patch with
                | ContractPatch.AddWorkItem draft ->
                    JsonSerializer.Serialize {|
                        operation = "addWorkItem"
                        id = draft.Id
                        title = draft.Title
                        parentId = draft.ParentId |> Option.defaultValue null
                        dependsOn = draft.DependsOn
                    |}
                | ContractPatch.UpdateWorkItem(_, title) -> JsonSerializer.Serialize {| operation = "updateWorkItem"; id = id; title = title |}
                | ContractPatch.RemoveWorkItem _ -> JsonSerializer.Serialize {| operation = "removeWorkItem"; id = id |}
                | ContractPatch.SetDependencies(_, dependencies) ->
                    JsonSerializer.Serialize {| operation = "setDependencies"; id = id; dependsOn = dependencies |}
                | _ -> ""

            Some(id, patchText, snapshot task.WorkItems, snapshot after.WorkItems)

    // Adapter-captured facts are supplied beside the command, never inside it.
    type Observed = {
        Files: FileIdentity list option
        Allocation: ChangeTracking option
        Changes: Map<string, ChangeObservation> option
    }

    let unobserved = { Files = None; Allocation = None; Changes = None }

    let observerRequired =
        codedTransition ChecklistCodes.observerUnavailable "this command needs a repository observation that was not provided"

    let changesObserverRequired =
        codedTransition ChangesCodes.observerUnavailable "this command needs a repository observation that was not provided"

    // Runs before any repository observation so an invalid request never reaches Git.
    let validateBaselineRequest (task: TaskModel) (request: ChangeBaselineRequest) : Result<ChangeBaselineRequest, RuntimeError> = result {
        if not (isTaskOpen task) then
            return! Error(codedTransition ChangesCodes.invalid "task is not open")

        if not (validRepositoryUrl request.Repository) then
            return! Error(codedInput ChangesCodes.invalid "repository must be a valid remote URL without credentials")

        let! baseBranch =
            match request.BaseBranch with
            | None -> Ok None
            | Some value when validBaseRef value -> Ok(Some value)
            | Some _ ->
                Error(
                    codedInput
                        ChangesCodes.invalidBaseRef
                        $"baseBranch must be 1..{ChangesRules.maxBaseRefLength} characters without whitespace, control characters or a leading '-'"
                )

        return ({ request with BaseBranch = baseBranch }: ChangeBaselineRequest)
    }

    let existingBaseline (task: TaskModel) (request: ChangeBaselineRequest) =
        task.ChangeTracking
        |> List.tryFind (fun tracking -> tracking.Url = request.Repository)
        |> Option.map (fun tracking -> tracking, tracking.Baseline.BaseBranch = request.BaseBranch)

    // Checks a repository that is not tracked yet; the adapter runs it before cloning.
    let newRepositoryError (task: TaskModel) (name: string) =
        // Clone directories compare case-insensitively on Windows and macOS.
        if
            task.ChangeTracking
            |> List.exists (fun entry -> String.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase))
        then
            Some(codedTransition ChangesCodes.baselineExists $"repository name '{name}' is already assigned")
        elif task.ChangeTracking.Length >= ChangesRules.maxRepositories then
            Some(codedTransition ChangesCodes.limit $"at most {ChangesRules.maxRepositories} repositories are allowed")
        else
            None

    let private decideEstablishChangeBaseline (task: TaskModel) (observed: Observed) (request: ChangeBaselineRequest) =
        result {
            let! normalized = validateBaselineRequest task request

            match existingBaseline task normalized with
            | Some(_, true) -> return []
            | Some(_, false) -> return! Error(codedTransition ChangesCodes.baselineExists "repository already has a different baseline request")
            | None ->
                let! allocation =
                    match observed.Allocation with
                    | Some allocation -> Ok allocation
                    | None -> Error changesObserverRequired
                do! newRepositoryError task allocation.Name |> Option.map Error |> Option.defaultValue (Ok())
                return [ ChangeBaselineEstablished allocation ]
        }
        |> Result.mapError List.singleton

    let private reviewKey (entry: ReviewedChange) = evidenceKindToString entry.ReviewScope, entry.Identity.Path

    // One entry per scope and path: a replaced identity keeps its position, new ones are appended.
    let mergeReviews (existing: ReviewedChange list) (recorded: ReviewedChange list) (pruned: ReviewedChange list) : ReviewedChange list =
        let dropped = pruned |> List.map reviewKey |> Set.ofList
        let latest = recorded |> List.map (fun entry -> reviewKey entry, entry) |> Map.ofList
        let kept = existing |> List.filter (fun entry -> not (dropped.Contains(reviewKey entry)))
        let keptKeys = kept |> List.map reviewKey |> Set.ofList

        (kept |> List.map (fun entry -> latest |> Map.tryFind (reviewKey entry) |> Option.defaultValue entry))
        @ (recorded |> List.filter (fun entry -> not (keptKeys.Contains(reviewKey entry))))

    let private decideRecordReview (task: TaskModel) (observed: Observed) (submission: ReviewSubmission) =
        result {
            if not (isTaskOpen task) then
                return! Error(codedTransition ChangesCodes.invalid "task is not open")

            let! tracking =
                match task.ChangeTracking |> List.tryFind (fun entry -> entry.Name = submission.Repository) with
                | Some tracking -> Ok tracking
                | None -> Error(codedTransition ChangesCodes.baselineRequired "establish a change baseline before recording a review")

            if submission.Items.IsEmpty || submission.Items.Length > ChangesRules.maxReviewItems then
                return! Error(codedInput ChangesCodes.invalid $"items must contain 1..{ChangesRules.maxReviewItems} entries")

            if not (allDistinct (submission.Items |> List.map _.Path)) then
                return! Error(codedInput ChangesCodes.invalid "item paths must be unique within one call")

            if
                submission.Items
                |> List.exists (fun item -> not (ChangePaths.safe item.Path) || not (validContentId item.ContentId))
            then
                return! Error(codedInput ChangesCodes.invalid "every item needs a safe repository-relative path and a valid contentId")

            let! snapshotTree = ReviewSnapshot.treeIdOf submission.Snapshot

            let! observation =
                match observed.Changes |> Option.bind (Map.tryFind submission.Repository) with
                | Some observation -> Ok observation
                | None -> Error changesObserverRequired

            let current =
                observation.Changes
                |> List.map (fun change -> change.Identity.Path, change.Identity.ContentId)
                |> Map.ofList

            let! _ =
                submission.Items
                |> List.map (fun item ->
                    match Map.tryFind item.Path current with
                    | None -> Error(codedInput ChangesCodes.unknownPath $"'{item.Path}' is not in the current change inventory")
                    | Some live when live <> item.ContentId ->
                        Error(codedTransition ChangesCodes.stale $"'{item.Path}' changed since it was reviewed; list the changes again")
                    | Some _ -> Ok())
                |> collectResults

            let latest =
                tracking.Reviewed |> List.map (fun entry -> reviewKey entry, entry.Identity.ContentId) |> Map.ofList

            let fresh =
                submission.Items
                |> List.map (fun item ->
                    ({
                        ReviewScope = submission.ReviewScope
                        Identity = item
                        Snapshot = snapshotTree
                    }
                    : ReviewedChange))
                |> List.filter (fun entry -> Map.tryFind (reviewKey entry) latest <> Some entry.Identity.ContentId)

            if fresh.IsEmpty then
                return! Error(codedTransition ChangesCodes.noop "every item is already the latest reviewed identity for this scope; nothing changed")

            // Entries for paths that left the inventory are dropped, so history alone can never exhaust the limit.
            let present = observation.Changes |> List.map (fun change -> change.Identity.Path) |> Set.ofList
            let pruned = tracking.Reviewed |> List.filter (fun entry -> not (present.Contains entry.Identity.Path))

            if (mergeReviews tracking.Reviewed fresh pruned).Length > ChangesRules.maxReviewed then
                return! Error(codedTransition ChangesCodes.limit $"at most {ChangesRules.maxReviewed} active scope and path identities are retained")

            return [ ReviewRecorded(submission.Repository, fresh, pruned) ]
        }
        |> Result.mapError List.singleton

    type ReviewState =
        | ReviewCurrent
        | ReviewNew
        | ReviewStale

    type ClassifiedChange = { Change: ObservedChange; Review: ReviewState; Divergent: bool }

    type ChangeSummary = {
        Entries: ClassifiedChange list
        Removed: string list
        Excluded: string list
        Fingerprint: string
    }

    let reviewStateName state =
        match state with
        | ReviewCurrent -> "reviewed"
        | ReviewNew -> "new"
        | ReviewStale -> "changed"

    // A path stays in the remaining view until its current working-tree identity is reviewed and it is
    // not divergent.
    let isRemaining (entry: ClassifiedChange) = entry.Review <> ReviewCurrent || entry.Divergent

    // A path with an index or HEAD entry is divergent exactly when its index identity differs from the
    // working-tree identity, so the next commit of the index would not contain the reviewed bytes. A path
    // with neither entry has nothing in the index to disagree and is not divergent.
    let isDivergent (change: ObservedChange) =
        let absent = "absent"
        (change.IndexId <> absent || change.HeadId <> absent) && change.IndexId <> change.Identity.ContentId

    // The Git ref a path is diffed against: the snapshot last reviewed in the scope, else the baseline commit.
    let reviewBase (tracking: ChangeTracking) (scope: EvidenceKind) (path: string) : string =
        tracking.Reviewed
        |> List.tryFind (fun entry -> entry.ReviewScope = scope && entry.Identity.Path = path)
        |> Option.map (fun entry -> ReviewSnapshot.refOf entry.Snapshot)
        |> Option.defaultValue tracking.Baseline.Base

    // Review state is exact-identity per scope against the one latest reviewed identity of each path.
    let classifyChanges (tracking: ChangeTracking) (scope: EvidenceKind) (observation: ChangeObservation) : ChangeSummary =
        let recorded =
            tracking.Reviewed
            |> List.filter (fun entry -> entry.ReviewScope = scope)
            |> List.map (fun entry -> entry.Identity.Path, entry.Identity.ContentId)
            |> Map.ofList

        let entries =
            observation.Changes
            |> List.map (fun change ->
                let identity = change.Identity

                let review =
                    match Map.tryFind identity.Path recorded with
                    | None -> ReviewNew
                    | Some contentId when contentId = identity.ContentId -> ReviewCurrent
                    | Some _ -> ReviewStale

                { Change = change; Review = review; Divergent = isDivergent change })

        let present = observation.Changes |> List.map (fun change -> change.Identity.Path) |> Set.ofList

        let flags (change: ObservedChange) =
            [ change.Staged; change.Committed; change.Unstaged; change.HeadChanged ]
            |> List.map (fun flag -> if flag then "1" else "0")
            |> String.concat ""

        {
            Entries = entries
            Removed = recorded |> Map.keys |> Seq.filter (present.Contains >> not) |> Seq.toList |> ordinalSorted
            Excluded = observation.Excluded
            Fingerprint =
                canonicalHash (
                    [ "changes"; tracking.Name; tracking.Baseline.Base ]
                    @ counted (
                        observation.Changes
                        |> List.collect (fun change -> [ change.Identity.Path; change.Identity.ContentId; change.IndexId; change.HeadId; flags change ])
                    )
                    @ counted observation.Excluded
                )
        }

    let private reviewCoverageError (task: TaskModel) command (observed: Observed) =
        match task.ChangeTracking, completionReviewScopes task command with
        | (_ :: _ as trackings), (_ :: _ as scopes) ->
            match observed.Changes with
            | None -> Some changesObserverRequired
            | Some observations when trackings |> List.exists (fun tracking -> not (Map.containsKey tracking.Name observations)) -> Some changesObserverRequired
            | Some observations ->
                let items =
                    trackings
                    |> List.collect (fun tracking ->
                        scopes
                        |> List.collect (fun scope ->
                            (classifyChanges tracking scope observations[tracking.Name]).Entries
                            |> List.filter (fun entry -> entry.Review <> ReviewCurrent)
                            |> List.map (fun entry ->
                                $"{tracking.Name}:{evidenceKindToString scope}:{entry.Change.Identity.Path} ({reviewStateName entry.Review})")))
                    |> ordinalSorted

                if items.IsEmpty then
                    None
                else
                    let detail = items |> List.truncate 20 |> String.concat ", "
                    let suffix = if items.Length > 20 then $", and {items.Length - 20} more" else ""
                    Some(codedTransition ChangesCodes.unreviewed $"{detail}{suffix}; task_review or waive the guard")
        | _ -> None

    let private evidenceKindOf (task: TaskModel) (reference: string) =
        task.Evidence
        |> List.tryFind (fun record -> record.Evidence.Id = reference)
        |> Option.map (fun record -> record.Evidence.Kind)

    // Findings stay open until their Evidence is superseded through the existing evidence boundary.
    let openFindings (task: TaskModel) (mandate: EvidenceKind) =
        let valid = validEvidenceIds task |> Set.ofList
        findingIdsOf task mandate |> List.filter valid.Contains

    // Paths re-identified around a checklist command so a write cannot certify a racing edit.
    let checklistPathsNeeded (task: TaskModel) (command: TaskCommand) : string list =
        match command with
        | RecordChecklistResults submission ->
            task.Checklists
            |> List.filter (fun round -> round.WorkItemId = submission.WorkItemId && round.Mandate = submission.Mandate)
            |> List.tryLast
            |> Option.map (fun round ->
                let ids = submission.Results |> List.map fst |> Set.ofList
                round.Criteria
                |> List.filter (fun criterion -> ids.Contains criterion.Id)
                |> List.collect _.Files
                |> ordinalSorted)
            |> Option.defaultValue []
        | CompleteWorkItem(id, _) when isTaskOpen task ->
            latestChecklistRounds task
            |> List.filter (fun round -> round.WorkItemId = id)
            |> List.collect (fun round -> round.Criteria |> List.collect _.Files)
            |> List.distinct
            |> ordinalSorted
        | CompleteTask _ when isTaskOpen task ->
            latestChecklistRounds task
            |> List.collect (fun round -> round.Criteria |> List.collect _.Files)
            |> List.distinct
            |> ordinalSorted
        | _ -> []

    let private decideRegisterChecklist (task: TaskModel) (registration: ChecklistRegistration) =
        result {
            let name = evidenceKindToString registration.Mandate
            let invalid message =
                codedInput ChecklistCodes.invalid $"WorkItem '{registration.WorkItemId}', mandate '{name}': {message}"
            if not (isTaskOpen task) then
                return! Error(codedTransition ChecklistCodes.invalid "task is not open")
            match findWorkItem registration.WorkItemId task.WorkItems with
            | None -> return! Error(invalid "WorkItem does not exist")
            | Some item when item.State <> PendingWork -> return! Error(invalid "WorkItem must be pending")
            | Some _ -> ()
            if registration.Criteria.IsEmpty || registration.Criteria.Length > ChecklistRules.maxCriteria then
                return! Error(invalid $"criteria count must be 1..{ChecklistRules.maxCriteria}")
            let! criteria =
                registration.Criteria
                |> List.map (fun criterion -> result {
                    if not (criterionIdRegex.IsMatch criterion.Id) then
                        return! Error(invalid $"criterion '{criterion.Id}' has an invalid ID")
                    if String.IsNullOrWhiteSpace criterion.Text || criterion.Text.Length > ChecklistRules.maxText then
                        return! Error(invalid $"criterion '{criterion.Id}' text is blank or too long")
                    let! files =
                        criterion.Files
                        |> List.map (fun path ->
                            normalizeIncludePath task.Id path
                            |> Result.mapError (fun _ -> invalid $"criterion '{criterion.Id}' file '{path}' is not a safe repository-relative path"))
                        |> collectResults
                    if files.Length <> (List.distinct files).Length then
                        return! Error(invalid $"criterion '{criterion.Id}' has duplicate files")
                    return { criterion with Text = criterion.Text.Trim(); Files = files }
                })
                |> collectResults
            if (criteria |> List.map _.Id |> List.distinct).Length <> criteria.Length then
                return! Error(invalid "criterion IDs must be unique")
            if (criteria |> List.collect _.Files |> List.distinct).Length > ChecklistRules.maxFiles then
                return! Error(invalid $"at most {ChecklistRules.maxFiles} distinct files are allowed")
            let earlier = task.Checklists |> List.filter (fun round -> round.Mandate = registration.Mandate)
            let dropped =
                earlier
                |> List.collect _.Criteria
                |> List.tryFind (fun old ->
                    match criteria |> List.tryFind (fun item -> item.Id = old.Id) with
                    | Some item -> item.Text <> old.Text || not (Set.isSubset (Set.ofList old.Files) (Set.ofList item.Files))
                    | None -> true)
            match dropped with
            | Some old -> return! Error(invalid $"criterion '{old.Id}' must retain its text and files")
            | None -> ()
            let previous =
                earlier |> List.filter (fun round -> round.WorkItemId = registration.WorkItemId) |> List.tryLast
            if previous |> Option.exists (fun round -> round.Criteria = criteria) then
                return! Error(invalid "criteria are identical to the latest round")
            if task.Checklists.Length >= ChecklistRules.maxRounds then
                return! Error(invalid $"round limit {ChecklistRules.maxRounds} reached")
            return [
                ChecklistRegistered {
                    WorkItemId = registration.WorkItemId
                    Mandate = registration.Mandate
                    Criteria = criteria
                    Results = []
                }
            ]
        }
        |> Result.mapError List.singleton

    let private decideRecordChecklistResults (now: DateTimeOffset) (task: TaskModel) (observed: Observed) (submission: ChecklistSubmission) =
        result {
            let name = evidenceKindToString submission.Mandate
            let invalid message =
                codedInput ChecklistCodes.invalid $"WorkItem '{submission.WorkItemId}', mandate '{name}': {message}"
            if not (isTaskOpen task) then
                return! Error(codedTransition ChecklistCodes.invalid "task is not open")
            match findWorkItem submission.WorkItemId task.WorkItems with
            // A done WorkItem accepts re-verification of its latest round so final acceptance can recover from staleness.
            | Some { State = ActiveWork | WaitingWork _ | BlockedWork _ | DoneWork } -> ()
            | _ -> return! Error(codedTransition ChecklistCodes.invalid $"WorkItem '{submission.WorkItemId}' must be active, waiting, blocked or done")
            let round =
                task.Checklists
                |> List.filter (fun item -> item.WorkItemId = submission.WorkItemId && item.Mandate = submission.Mandate)
                |> List.tryLast
            let! round =
                round
                |> Option.map Ok
                |> Option.defaultValue (
                    Error(codedInput ChecklistCodes.required $"WorkItem '{submission.WorkItemId}', mandate '{name}' has no registered round")
                )
            if submission.Results.IsEmpty || submission.Results.Length > ChecklistRules.maxBatch then
                return! Error(invalid "result batch size is invalid")
            if submission.Results |> List.map fst |> List.distinct |> List.length <> submission.Results.Length then
                return! Error(invalid "result IDs must be unique")
            let valid = validEvidenceIds task |> Set.ofList
            let! role = optionalNonEmpty "checklist producerRole" submission.ProducerRole
            let! producer = optionalNonEmpty "checklist producerId" submission.ProducerId
            let! results =
                submission.Results
                |> List.map (fun (id, outcome) -> result {
                    let! criterion =
                        round.Criteria
                        |> List.tryFind (fun item -> item.Id = id)
                        |> Option.map Ok
                        |> Option.defaultValue (Error(invalid $"criterion '{id}' is not in the current round"))
                    let! outcome =
                        match outcome with
                        | Passed refs
                        | Failed refs ->
                            if refs.IsEmpty || refs.Length > ChecklistRules.maxRefs then
                                Error(invalid $"criterion '{id}' requires 1..{ChecklistRules.maxRefs} evidence refs")
                            elif refs |> List.exists (valid.Contains >> not) then
                                Error(invalid $"criterion '{id}' references invalid Evidence")
                            else
                                Ok outcome
                        | NotApplicableCriterion reason when String.IsNullOrWhiteSpace reason || reason.Length > ChecklistRules.maxText ->
                            Error(invalid $"criterion '{id}' requires a valid not-applicable reason")
                        | NotApplicableCriterion reason -> Ok(NotApplicableCriterion(reason.Trim()))
                    let! files =
                        if criterion.Files.IsEmpty then
                            Ok []
                        else
                            match observed.Files with
                            | None -> Error observerRequired
                            | Some identities -> Ok(identities |> List.filter (fun file -> List.contains file.Path criterion.Files))
                    return {
                        CriterionId = id
                        Outcome = outcome
                        Files = files
                        BindingId = checklistBindingId task submission.Mandate
                        ProducerRole = role
                        ProducerId = producer
                        RecordedAt = now
                    }
                })
                |> collectResults
            if (retainedChecklistResults task round.Results results).Length > ChecklistRules.maxResults then
                return! Error(invalid "result count limit exceeded")
            return [ ChecklistResultsRecorded(submission.WorkItemId, submission.Mandate, results) ]
        }
        |> Result.mapError List.singleton

    let private canonicalPlanExceptions (exceptions: PlanExceptions) : PlanExceptions =
        let trimmed (item: PlanException) = {
            item with
                Reason = if String.IsNullOrWhiteSpace item.Reason then "" else item.Reason.Trim()
        }

        {
            NotApplicable = exceptions.NotApplicable |> List.map trimmed
            Waived = exceptions.Waived |> List.map trimmed
        }

    // One trusted User confirmation approves the current plan and its named guard exceptions.
    // Each exception gets its own User Decision of the disposition's kind, so existing disposition rules apply unchanged.
    let private decidePlanApproval (now: DateTimeOffset) (trustedContext: TrustedDecisionContext option) (task: TaskModel) (proposed: PlanExceptions) =
        result {
            if not (isTaskOpen task) then
                return! Error(InvalidTransition "only an open task can approve its plan")

            if task.Kind <> Execution then
                return! Error(InvalidTransition "only an execution task has a plan to approve")

            if planApproved task then
                return! Error(InvalidTransition "the plan is already approved")

            let canonical = canonicalPlanExceptions proposed

            let requested =
                (canonical.NotApplicable |> List.map (fun item -> item, true))
                @ (canonical.Waived |> List.map (fun item -> item, false))

            if (requested |> List.map (fun (item, _) -> item.GuardId) |> List.distinct).Length <> requested.Length then
                return! Error(InvalidInput "a guard can be named only once in a plan approval")

            let! exceptions =
                requested
                |> List.map (fun (item, isNotApplicable) ->
                    let id = item.GuardId

                    match task.Guards |> List.tryFind (fun guard -> guard.Id = id) with
                    | _ when String.IsNullOrWhiteSpace item.Reason -> Error(InvalidInput $"Guard '{id}' needs a reason for its plan approval exception")
                    | None -> Error(NotFound $"Guard '{id}' was not found")
                    | Some guard when guard.Disposition <> GuardDisposition.Applicable -> Error(InvalidTransition $"Guard '{id}' is already disposed")
                    | Some { Applicability = Always } when isNotApplicable ->
                        Error(InvalidTransition $"Guard '{id}' is always applicable and cannot be marked NotApplicable")
                    | Some { Waiver = NotWaivable } when not isNotApplicable -> Error(InvalidTransition $"Guard '{id}' is not waivable")
                    | Some _ -> Ok(id, item.Reason, isNotApplicable))
                |> collectResults

            let! outcome =
                authorize now task "task_apply.approve-plan" UserDecision (PlanApprovalTarget task.Id) MinimumAuthority.UserAuthority None trustedContext

            match outcome with
            | NewDecision approval when approval.Authority = User ->
                let baseline =
                    match (contractStateOf task) with
                    | Draft -> [ ContractBaselined(contractFingerprintOf (contractContentOf task)) ]
                    // A started research task reclassified to execution is already baselined.
                    | Baselined -> []

                let _, dispositionEvents =
                    exceptions
                    |> List.fold
                        (fun (current: TaskModel, events) (id, reason, isNotApplicable) ->
                            let decision = {
                                approval with
                                    Id = nextDecisionId current
                                    Kind = (if isNotApplicable then ApplicabilityDecision else WaiverDecision)
                                    Targets = [ GuardDispositionTarget id ]
                                    Rationale = reason
                            }

                            let disposition =
                                if isNotApplicable then
                                    GuardDisposition.NotApplicable decision.Id
                                else
                                    GuardDisposition.Waived decision.Id

                            { current with Decisions = current.Decisions @ [ decision ] },
                            events @ [ DecisionAdded decision; GuardDispositionSet(id, disposition) ])
                        ({ task with Decisions = task.Decisions @ [ approval ] }, [])

                return baseline @ [ DecisionAdded approval ] @ dispositionEvents
            | _ -> return! Error(InvalidTransition "plan approval requires a trusted User confirmation")
        }
        |> Result.mapError List.singleton

    let internal resumeTargetOf (task: TaskModel) (suspension: Suspension) = OtherDecisionTarget $"resume:{task.Id}:{suspension.ReportId}"

    // Resume lifts the suspension only through a trusted User decision that attests the blocking report is resolved.
    let private decideResume (now: DateTimeOffset) (trustedContext: TrustedDecisionContext option) (task: TaskModel) (resolution: string) =
        result {
            let! validResolution = nonEmpty "resume resolution" resolution

            match task.Suspension with
            | None -> return! Error(InvalidTransition "the task is not suspended")
            | Some suspension ->
                let! outcome =
                    authorize now task "task_apply.resume-task" UserDecision (resumeTargetOf task suspension) MinimumAuthority.UserAuthority None trustedContext

                match outcome with
                | NewDecision decision when decision.Authority = User ->
                    let attestation = $"attested blocking report {suspension.ReportId} resolved: {validResolution}"
                    return [ DecisionAdded { decision with Rationale = attestation }; TaskResumed ]
                | _ -> return! Error(InvalidTransition "resume requires a trusted User confirmation that the blocking report is resolved")
        }
        |> Result.mapError List.singleton

    let checklistRoundStatus (task: TaskModel) (files: FileIdentity list option) (workItemId: string) (mandate: EvidenceKind) : ChecklistRoundStatus option =
        match
            latestChecklistRounds task
            |> List.tryFind (fun round -> round.WorkItemId = workItemId && round.Mandate = mandate)
        with
        | None -> None
        | Some currentRound ->
            let valid = validEvidenceIds task
            let liveBinding = checklistBindingId task mandate
            let isFresh (criterion: ChecklistCriterion) (result: ChecklistResult) =
                let identitiesMatch =
                    if criterion.Files.IsEmpty then
                        true
                    else
                        match files with
                        | None -> false
                        | Some live ->
                            criterion.Files
                            |> List.forall (fun path ->
                                let recorded = result.Files |> List.tryFind (fun identity -> identity.Path = path)
                                let current = live |> List.tryFind (fun identity -> identity.Path = path)
                                match recorded, current with
                                | Some recorded, Some current -> recorded.ContentId = current.ContentId
                                | _ -> false)
                let refsValid =
                    match result.Outcome with
                    | Passed refs -> refs |> List.forall (fun reference -> List.contains reference valid)
                    | Failed _
                    | NotApplicableCriterion _ -> true
                result.BindingId = liveBinding && identitiesMatch && refsValid
            let statuses =
                currentRound.Criteria
                |> List.map (fun criterion ->
                    match currentChecklistResult task workItemId mandate criterion with
                    | None -> criterion.Id, true, false, false, false
                    | Some result when not (isFresh criterion result) -> criterion.Id, false, true, false, false
                    | Some result ->
                        let failed =
                            match result.Outcome with
                            | Failed _ -> true
                            | _ -> false
                        criterion.Id, false, false, failed, true)
            Some {
                WorkItemId = workItemId
                Mandate = mandate
                Missing = statuses |> List.choose (fun (id, missing, _, _, _) -> if missing then Some id else None)
                Stale = statuses |> List.choose (fun (id, _, stale, _, _) -> if stale then Some id else None)
                Failed = statuses |> List.choose (fun (id, _, _, failed, _) -> if failed then Some id else None)
                Assessed = statuses |> List.sumBy (fun (_, _, _, _, assessed) -> if assessed then 1 else 0)
            }

    let private checklistRoundError (task: TaskModel) (files: FileIdentity list option) (workItemId: string) (mandate: EvidenceKind) : RuntimeError option =
        match checklistRoundStatus task files workItemId mandate with
        | None -> None
        | Some status ->
            let currentRound =
                latestChecklistRounds task
                |> List.find (fun round -> round.WorkItemId = workItemId && round.Mandate = mandate)
            let detail =
                $"WorkItem '{workItemId}' {evidenceKindToString mandate} checklist: missing [{String.Join(',', status.Missing)}]; stale [{String.Join(',', status.Stale)}]"

            if
                currentRound.Criteria |> List.exists (fun criterion -> not criterion.Files.IsEmpty)
                && Option.isNone files
            then
                Some observerRequired
            elif not status.Missing.IsEmpty then
                Some(codedTransition ChecklistCodes.incomplete detail)
            elif not status.Stale.IsEmpty then
                Some(codedTransition ChecklistCodes.stale detail)
            else
                None

    let private checklistGate (task: TaskModel) (files: FileIdentity list option) (item: WorkItem) : RuntimeError option =
        let registeredMandates =
            task.Checklists
            |> List.filter (fun round -> round.WorkItemId = item.Id)
            |> List.map _.Mandate
            |> Set.ofList

        let requiredError =
            task.Guards
            |> List.tryPick (fun guard ->
                match guard.Requirement, guard.Disposition, guard.Target with
                | ChecklistRequired mandate, GuardDisposition.Applicable, WorkItemTarget target when
                    target = item.Id && not (registeredMandates.Contains mandate)
                    ->
                    Some(
                        codedTransition
                            ChecklistCodes.required
                            $"WorkItem '{item.Id}' needs a registered {evidenceKindToString mandate} checklist (guard '{guard.Id}')"
                    )
                | _ -> None)

        match requiredError with
        | Some error -> Some error
        | None ->
            let mandates =
                task.Checklists
                |> List.filter (fun round -> round.WorkItemId = item.Id)
                |> List.map _.Mandate
                |> List.distinct

            mandates |> List.tryPick (checklistRoundError task files item.Id)

    // Final acceptance re-checks only the latest round per WorkItem and mandate; earlier rounds are history.
    let private latestChecklistError (task: TaskModel) (files: FileIdentity list option) : RuntimeError option =
        latestChecklistRounds task
        |> List.tryPick (fun round -> checklistRoundError task files round.WorkItemId round.Mandate)

    let private decideUngated (now: DateTimeOffset) (trustedContext: TrustedDecisionContext option) (observed: Observed) (task: TaskModel) command =
        match command with
        | ApprovePlan exceptions -> decidePlanApproval now trustedContext task exceptions
        | ResumeTask resolution -> decideResume now trustedContext task resolution
        | StartWorkItem id ->
            match startEligibility task id with
            | Error error -> Error [ error ]
            | Ok() ->
                // A research task records its baseline at the first start; an approved execution plan is already baselined.
                match (contractStateOf task) with
                | Draft -> Ok [ ContractBaselined(contractFingerprintOf (contractContentOf task)); StartWorkItem id ]
                | Baselined -> Ok [ StartWorkItem id ]
        | CompleteWorkItem(id, completion) ->
            match findWorkItem id task.WorkItems with
            | None -> Error [ NotFound $"WorkItem '{id}' was not found" ]
            | Some _ when not (isTaskOpen task) -> Error [ InvalidTransition "a complete task cannot complete work" ]
            | Some item when item.State <> ActiveWork -> Error [ InvalidTransition $"WorkItem '{id}' must be active before completion" ]
            | Some item ->
                // a parent is never implicitly Done; it may complete only
                // once every direct child is terminal, which recursively clears the subtree.
                match item.Children |> List.tryFind (fun child -> not (isTerminalState child.State)) with
                | Some child -> Error [ InvalidTransition $"WorkItem '{id}' cannot complete while child '{child.Id}' is not terminal" ]
                | None ->
                    // Non-Task Result field: this is the WorkCompletion record payload.
                    match nonEmpty "work item result" completion.Result with
                    | Error error -> Error [ error ]
                    | Ok result ->
                        match validatedCompletionEvidence task completion.EvidenceRefs with
                        | Error error -> Error [ error ]
                        | Ok evidenceRefs ->
                            // BeforeComplete Guards are evaluated against the
                            // completion payload, so the newly attached refs are visible.
                            let prospectiveItem = { item with EvidenceRefs = evidenceRefs }

                            let prospective = {
                                task with
                                    WorkItems = mapWorkItem id (fun _ -> prospectiveItem) task.WorkItems
                            }

                            let unsatisfied =
                                beforeCompleteGuardsForWorkItem prospective prospectiveItem
                                |> List.filter (fun guard -> not (guardSatisfied prospective guard))

                            match unsatisfied with
                            | guard :: _ ->
                                match guard.Requirement with
                                | EvidenceRequired _ -> Error [ InvalidTransition $"WorkItem '{id}' cannot complete while guard '{guard.Id}' is not satisfied" ]
                                | ChecklistRequired mandate ->
                                    Error [
                                        codedTransition
                                            ChecklistCodes.required
                                            $"WorkItem '{id}' requires a registered checklist of mandate {evidenceKindToString mandate} before start and current results before completion (guard '{guard.Id}')"
                                    ]
                            | [] ->
                                match checklistGate task observed.Files item with
                                | Some error -> Error [ error ]
                                | None ->
                                    match reviewCoverageError task command observed with
                                    | Some error -> Error [ error ]
                                    | None -> Ok [ CompleteWorkItem(id, { Result = result; EvidenceRefs = evidenceRefs }) ]
        | WaitWorkItem(id, condition) ->
            match findWorkItem id task.WorkItems with
            | None -> Error [ NotFound $"WorkItem '{id}' was not found" ]
            | Some _ when not (isTaskOpen task) -> Error [ InvalidTransition "a complete task cannot wait work" ]
            | Some item when item.State <> ActiveWork -> Error [ InvalidTransition $"WorkItem '{id}' must be active before it waits" ]
            | Some _ ->
                match validatedResumeCondition condition with
                | Ok valid -> Ok [ WaitWorkItem(id, valid) ]
                | Error error -> Error [ error ]
        | BlockWorkItem(id, blocker) ->
            match findWorkItem id task.WorkItems with
            | None -> Error [ NotFound $"WorkItem '{id}' was not found" ]
            | Some _ when not (isTaskOpen task) -> Error [ InvalidTransition "a complete task cannot block work" ]
            | Some item ->
                match item.State with
                | PendingWork
                | ActiveWork
                | WaitingWork _ ->
                    match validatedBlocker blocker with
                    | Ok valid -> Ok [ BlockWorkItem(id, valid) ]
                    | Error error -> Error [ error ]
                | _ -> Error [ InvalidTransition $"WorkItem '{id}' cannot block from state {stateName item.State}" ]
        | ResumeWorkItem(id, observation) ->
            match findWorkItem id task.WorkItems with
            | None -> Error [ NotFound $"WorkItem '{id}' was not found" ]
            | Some _ when not (isTaskOpen task) -> Error [ InvalidTransition "a complete task cannot resume work" ]
            | Some item ->
                match item.State with
                | WaitingWork _
                | BlockedWork _ ->
                    match observation with
                    | None -> Ok [ ResumeWorkItem(id, None) ]
                    | Some value ->
                        match validatedObservation value with
                        | Ok valid -> Ok [ ResumeWorkItem(id, Some valid) ]
                        | Error error -> Error [ error ]
                | _ -> Error [ InvalidTransition $"WorkItem '{id}' must be waiting or blocked before it resumes" ]
        | RebindOwner(id, owner, reason) ->
            if not (isTaskOpen task) then
                Error [ InvalidTransition "a terminal task cannot rebind a WorkItem owner" ]
            else
                match findWorkItem id task.WorkItems with
                | None -> Error [ NotFound $"WorkItem '{id}' was not found" ]
                | Some _ ->
                    match validateOwner owner, nonEmpty "owner rebind reason" reason with
                    | Error error, _
                    | _, Error error -> Error [ error ]
                    | Ok validOwner, Ok _ -> Ok [ OwnerRebound(id, validOwner) ]
        | OwnerRebound _ -> Error [ InvalidInput "owner rebind events are produced by decide and cannot be applied as commands" ]
        | ReopenTask request ->
            if isTaskOpen task then
                Error [ InvalidTransition "only a terminal task can be reopened" ]
            else
                match validateReopenRequest task request with
                | Error error -> Error [ error ]
                | Ok validRequest ->
                    let target = ReopenTaskTarget(task.Id, validRequest.Targets)
                    let minimumAuthority = MinimumAuthority.CoordinatorAuthority

                    let taskLifecycleReopen = validRequest.Targets = [ ReopenTarget.TaskTarget ]

                    // Task lifecycle reopen archives the handoff without changing contract obligations.
                    if taskLifecycleReopen || not (canCompleteTask (applyReopen task validRequest)) then
                        match authorize now task "task_apply.reopen" DesignDecision target minimumAuthority request.DecisionRef trustedContext with
                        | Error error -> Error [ error ]
                        | Ok(ReuseDecision _) -> Ok [ TaskReopened validRequest ]
                        | Ok(NewDecision decision) ->
                            let authorizedRequest =
                                if decision.Authority = User then
                                    { validRequest with DecisionRef = Some(DecisionRef decision.Id) }
                                else
                                    validRequest
                            Ok [ DecisionAdded decision; TaskReopened authorizedRequest ]
                    else
                        Error [ InvalidTransition "reopening must invalidate at least one completion requirement" ]
        | TaskReopened _ -> Error [ InvalidInput "task reopen events are produced by decide and cannot be applied as commands" ]
        | ContractBaselined _ -> Error [ InvalidInput "contract baseline events are produced by decide and cannot be applied as commands" ]
        | ApplyContractPatch(patch, decisionRef) ->
            if not (isTaskOpen task) then
                Error [ InvalidTransition "a terminal task cannot apply a contract patch" ]
            else
                match validateContractPatch task patch with
                | Error error -> Error [ error ]
                | Ok validPatch ->
                    let proposedItems = (applyContractPatch task validPatch).WorkItems
                    let topologyValidation =
                        match validPatch with
                        | ContractPatch.AddWorkItem _
                        | ContractPatch.SetDependencies _ ->
                            validateWorkTreeDependencies proposedItems
                            |> Result.bind (fun () -> validateNewLifecycleCycles task.WorkItems proposedItems)
                        | _ -> Ok()
                    match topologyValidation with
                    | Error error -> Error [ error ]
                    | Ok() ->
                        match (contractStateOf task) with
                        | Draft ->
                            // Draft edits precede baseline history, so Coordinator authority suffices.
                            match validateDraftGuardRemoval task validPatch with
                            | Error error -> Error [ error ]
                            | Ok() -> Ok [ ContractPatchApplied(validPatch, false) ]
                        | Baselined ->
                            match baselinedPatchAuthority task validPatch with
                            | Error error -> Error [ error ]
                            | Ok minimumAuthority ->
                                // The exact patch payload is authorized, not its resulting revision.
                                let target = ContractPatchTarget(contractPatchIdOf validPatch)

                                match
                                    authorize now task "task_apply.apply-contract-patch" ContractRevision target minimumAuthority decisionRef trustedContext
                                with
                                | Error error -> Error [ error ]
                                | Ok(ReuseDecision(DecisionRef referenceId)) ->
                                    match workItemPatchDetails task validPatch with
                                    | None -> Ok [ ContractPatchApplied(validPatch, true) ]
                                    | Some(id, patchText, before, after) ->
                                        let audit: Decision = {
                                            Id = nextDecisionId task
                                            Authority = Coordinator
                                            Kind = ContractRevision
                                            Targets = [ target; WorkItemPatchTarget id ]
                                            Rationale =
                                                $"runtime application audit; patch={patchText}; before={before}; after={after}; contractRevision={task.ContractRevision}->{task.ContractRevision + 1}; stateRevision={task.StateRevision}->{task.StateRevision + 1}; authorizedBy={referenceId}"
                                            CreatedAt = now
                                            ConfirmationRef = None
                                        }
                                        Ok [ DecisionAdded audit; ContractPatchApplied(validPatch, true) ]
                                | Ok(NewDecision decision) ->
                                    match workItemPatchDetails task validPatch with
                                    | None -> Ok [ DecisionAdded decision; ContractPatchApplied(validPatch, true) ]
                                    | Some(id, patchText, before, after) ->
                                        let decision = {
                                            decision with
                                                Targets =
                                                    if decision.Authority = User then
                                                        [ target ]
                                                    else
                                                        [ target; WorkItemPatchTarget id ]
                                                Rationale =
                                                    $"{decision.Rationale}; runtime application audit; patch={patchText}; before={before}; after={after}; contractRevision={task.ContractRevision}->{task.ContractRevision + 1}; stateRevision={task.StateRevision}->{task.StateRevision + 1}"
                                        }
                                        Ok [ DecisionAdded decision; ContractPatchApplied(validPatch, true) ]
        | ContractPatchApplied _ -> Error [ InvalidInput "contract patch events are produced by decide and cannot be applied as commands" ]
        | ReconcileContractDrift plan ->
            if not (isTaskOpen task) then
                Error [ InvalidTransition "a terminal task cannot reconcile contract drift" ]
            elif not (contractDrift task) then
                Error [ InvalidTransition "contract reconciliation requires unresolved contract drift" ]
            else
                match plan with
                | ReconciliationPlan.RestoreCanonicalContract content ->
                    // restoring the recorded canonical contract is
                    // Coordinator-authorized and fingerprint-verified.
                    if contractFingerprintOf content <> task.ContractFingerprint then
                        Error [ InvalidInput "restore payload does not match the recorded contract fingerprint" ]
                    else
                        let target = ContractPatchTarget(contractReconciliationId plan)

                        match
                            authorize
                                now
                                task
                                "task_apply.reconcile-contract-drift"
                                ContractRevision
                                target
                                MinimumAuthority.CoordinatorAuthority
                                None
                                trustedContext
                        with
                        | Error error -> Error [ error ]
                        | Ok(ReuseDecision _) -> Ok [ ContractDriftReconciled plan ]
                        | Ok(NewDecision decision) -> Ok [ DecisionAdded decision; ContractDriftReconciled plan ]
                | ReconciliationPlan.AcceptExternalContract ->
                    // Accepting an out-of-band rewrite is a material
                    // User-authorized change; it fails closed without a trusted
                    // User ingress.
                    let target = ContractPatchTarget(contractReconciliationId plan)

                    match
                        authorize now task "task_apply.reconcile-contract-drift" ContractRevision target MinimumAuthority.UserAuthority None trustedContext
                    with
                    | Error error -> Error [ error ]
                    | Ok(ReuseDecision _) -> Ok [ ContractDriftReconciled plan ]
                    | Ok(NewDecision decision) -> Ok [ DecisionAdded decision; ContractDriftReconciled plan ]
        | ContractDriftReconciled _ ->
            Error [
                InvalidInput "contract reconciliation events are produced by decide and cannot be applied as commands"
            ]
        | AddEvidence evidence ->
            if not (isTaskOpen task) then
                Error [ InvalidTransition "a complete task cannot add evidence" ]
            else
                match validateEvidence evidence with
                | Error error -> Error [ error ]
                | Ok validEvidence ->
                    if task.Evidence |> List.exists (fun record -> record.Evidence.Id = validEvidence.Id) then
                        Error [ InvalidInput $"evidence '{validEvidence.Id}' already exists" ]
                    else
                        Ok [ AddEvidence validEvidence ]
        | SupersedeEvidence(id, reason) ->
            match task.Evidence |> List.tryFind (fun record -> record.Evidence.Id = id) with
            | None -> Error [ NotFound $"Evidence '{id}' was not found" ]
            | Some { Validity = Superseded _ } -> Error [ InvalidTransition $"Evidence '{id}' is already superseded" ]
            | Some _ ->
                match nonEmpty "supersede reason" reason with
                | Ok validReason -> Ok [ SupersedeEvidence(id, validReason) ]
                | Error error -> Error [ error ]
        | VerifyAcceptanceCriterion(id, evidenceRefs) ->
            match findAcceptance id task.AcceptanceCriteria with
            | None -> Error [ NotFound $"Acceptance Criterion '{id}' was not found" ]
            | Some _ when not (isTaskOpen task) -> Error [ InvalidTransition "a complete task cannot verify acceptance" ]
            | Some { State = Verified _ } -> Error [ InvalidTransition $"Acceptance Criterion '{id}' is already verified" ]
            | Some _ ->
                match validateEvidenceRefs evidenceRefs with
                | Error error -> Error [ error ]
                | Ok refs ->
                    let validIds = validEvidenceIds task
                    let invalidRefs = refs |> List.filter (fun reference -> not (List.contains reference validIds))

                    if not invalidRefs.IsEmpty then
                        Error [
                            InvalidInput $"Acceptance Criterion '{id}' references unknown or superseded evidence '{invalidRefs.Head}'"
                        ]
                    else
                        Ok [ VerifyAcceptanceCriterion(id, refs) ]
        | AddGuard spec ->
            if not (isTaskOpen task) then
                Error [ InvalidTransition "a complete task cannot add a guard" ]
            else
                match validateGuardSpec task spec with
                | Error error -> Error [ error ]
                | Ok guard when task.Guards |> List.exists (fun existing -> existing.Id = guard.Id) ->
                    Error [ InvalidInput $"guard '{guard.Id}' already exists" ]
                | Ok guard -> Ok [ GuardAdded guard ]
        | GuardAdded _ -> Error [ InvalidInput "guard addition events are produced by decide and cannot be applied as commands" ]
        | GuardDispositionSet _ -> Error [ InvalidInput "guard disposition events are produced by decide and cannot be applied as commands" ]
        | MarkGuardNotApplicable(id, decisionRef) ->
            if not (isTaskOpen task) then
                Error [ InvalidTransition "a complete task cannot dispose a guard" ]
            else
                match task.Guards |> List.tryFind (fun guard -> guard.Id = id) with
                | None -> Error [ NotFound $"Guard '{id}' was not found" ]
                | Some guard when guard.Disposition <> GuardDisposition.Applicable -> Error [ InvalidTransition $"Guard '{id}' is already disposed" ]
                | Some guard ->
                    match guard.Applicability with
                    | Always -> Error [ InvalidTransition $"Guard '{id}' is always applicable and cannot be marked NotApplicable" ]
                    | ExplicitDecision minimumAuthority ->
                        match
                            authorize
                                now
                                task
                                "task_apply.mark-not-applicable"
                                ApplicabilityDecision
                                (GuardDispositionTarget id)
                                minimumAuthority
                                decisionRef
                                trustedContext
                        with
                        | Error error -> Error [ error ]
                        | Ok(ReuseDecision(DecisionRef reference)) -> Ok [ GuardDispositionSet(id, GuardDisposition.NotApplicable reference) ]
                        | Ok(NewDecision decision) -> Ok [ DecisionAdded decision; GuardDispositionSet(id, GuardDisposition.NotApplicable decision.Id) ]
        | WaiveGuard(id, decisionRef) ->
            if not (isTaskOpen task) then
                Error [ InvalidTransition "a complete task cannot dispose a guard" ]
            else
                match task.Guards |> List.tryFind (fun guard -> guard.Id = id) with
                | None -> Error [ NotFound $"Guard '{id}' was not found" ]
                | Some guard when guard.Disposition <> GuardDisposition.Applicable -> Error [ InvalidTransition $"Guard '{id}' is already disposed" ]
                | Some guard ->
                    match guard.Waiver with
                    | NotWaivable -> Error [ InvalidTransition $"Guard '{id}' is not waivable" ]
                    | WaivableBy minimumAuthority ->
                        match
                            authorize now task "task_apply.waive-guard" WaiverDecision (GuardDispositionTarget id) minimumAuthority decisionRef trustedContext
                        with
                        | Error error -> Error [ error ]
                        | Ok(ReuseDecision(DecisionRef reference)) -> Ok [ GuardDispositionSet(id, GuardDisposition.Waived reference) ]
                        | Ok(NewDecision decision) -> Ok [ DecisionAdded decision; GuardDispositionSet(id, GuardDisposition.Waived decision.Id) ]
        | AddDecision draft ->
            if not (isTaskOpen task) then
                Error [ InvalidTransition "a complete task cannot add a decision" ]
            else
                // ordinary input is Coordinator-only; the runtime assigns
                // Id/Authority/CreatedAt so authority is never self-declared.
                match validateDecisionDraft now task draft with
                | Error error -> Error [ error ]
                | Ok decision -> Ok [ DecisionAdded decision ]
        | DecisionAdded _ -> Error [ InvalidInput "decision addition events are produced by decide and cannot be applied as commands" ]
        | AddQuestion draft ->
            if not (isTaskOpen task) then
                Error [ InvalidTransition "a complete task cannot add a question" ]
            else
                match validateQuestionDraft task draft with
                | Error error -> Error [ error ]
                | Ok question -> Ok [ QuestionOpened question ]
        | QuestionOpened _ -> Error [ InvalidInput "question opening events are produced by decide and cannot be applied as commands" ]
        | ResolveQuestion(id, reference) ->
            if not (isTaskOpen task) then
                Error [ InvalidTransition "a complete task cannot resolve a question" ]
            else
                match task.Questions |> List.tryFind (fun question -> question.Id = id) with
                | None -> Error [ NotFound $"Question '{id}' was not found" ]
                | Some { State = Resolved _ } -> Error [ InvalidTransition $"Question '{id}' is already resolved" ]
                | Some question ->
                    match reference with
                    | DecisionRef referenceId ->
                        match findDecision referenceId task.Decisions with
                        | None -> Error [ NotFound $"Decision '{referenceId}' was not found" ]
                        | Some decision when decision.Targets |> List.contains (QuestionResolutionTarget question.Id) -> Ok [ QuestionResolved(id, reference) ]
                        | Some _ -> Error [ InvalidInput $"Decision '{referenceId}' does not target Question '{question.Id}'" ]
        | QuestionResolved _ ->
            Error [
                InvalidInput "question resolution events are produced by decide and cannot be applied as commands"
            ]
        | ReclassifyTask _ -> Error [ InvalidInput "reclassification commands are handled by the profile resolver" ]
        | TaskReclassified _ ->
            Error [
                InvalidInput "task reclassification events are produced by decide and cannot be applied as commands"
            ]
        | ReconcileProfileDrift -> Error [ InvalidInput "profile reconciliation commands are handled by the profile resolver" ]
        | ProfileDriftReconciled _ ->
            Error [
                InvalidInput "profile reconciliation events are produced by decide and cannot be applied as commands"
            ]
        | ProfileGuardsSynced _ ->
            Error [
                InvalidInput "profile guard sync events are produced by decide and cannot be applied as commands"
            ]
        | CompleteTask handoff ->
            if not (isTaskOpen task) then
                Error [ InvalidTransition "only an open task can complete" ]
            else
                match validateTerminalHandoff handoff with
                | Error error -> Error [ error ]
                | Ok validHandoff ->
                    if not (allWorkTerminal task) then
                        Error [ InvalidTransition "all WorkItems must be done before task completion" ]
                    elif not (allAcceptanceVerified task) then
                        Error [ InvalidTransition "all Acceptance Criteria must be verified before task completion" ]
                    elif hasOpenTaskWideQuestion task then
                        Error [ InvalidTransition "task cannot complete while a TaskWide question is open" ]
                    elif not (openChecklistFindings task).IsEmpty then
                        Error [
                            codedTransition
                                ChecklistCodes.findingsOpen
                                $"checklist findings are still valid Evidence: {String.Join(',', openChecklistFindings task)}; supersede them first"
                        ]
                    elif Option.isSome (latestChecklistError task observed.Files) then
                        Error [ Option.get (latestChecklistError task observed.Files) ]
                    elif not (canCompleteTask task) then
                        let unsatisfied =
                            taskCompletionGuards task |> List.tryFind (fun guard -> not (guardSatisfied task guard))

                        match unsatisfied with
                        | Some guard -> Error [ InvalidTransition $"guard '{guard.Id}' is not satisfied" ]
                        | None -> Error [ InvalidTransition "task completion requirements are not satisfied" ]
                    else
                        match reviewCoverageError task command observed with
                        | Some error -> Error [ error ]
                        | None -> Ok [ CompleteTask validHandoff ]
        | RegisterChecklist registration -> decideRegisterChecklist task registration
        | RecordChecklistResults submission -> decideRecordChecklistResults now task observed submission
        | EstablishChangeBaseline request -> decideEstablishChangeBaseline task observed request
        | RecordReview submission -> decideRecordReview task observed submission
        | ChecklistRegistered _
        | ChecklistResultsRecorded _
        | ChangeBaselineEstablished _
        | ReviewRecorded _
        | TaskResumed -> Error [ InvalidInput "internal events are produced by decide and cannot be applied as commands" ]

    // the registry is required for reclassification and profile
    // reconciliation. The bare messages are shared with read-only validation so
    // the drift markers stay a single reporting protocol; the reconcile command
    // appends its remedy. Mutation itself no longer refuses on drift.
    let private profileUnavailableMessage (task: TaskModel) =
        $"PROFILE_DRIFT: profile '{task.Profile}' is not available in the current registry"

    let private profileDriftMessage (task: TaskModel) =
        $"PROFILE_DRIFT: profile '{task.Profile}' no longer matches the recorded fingerprint"

    let private contractDriftMessage =
        "CONTRACT_DRIFT: the persisted contract no longer matches its recorded fingerprint"

    let private profileUnavailableError (task: TaskModel) =
        InvalidTransition(profileUnavailableMessage task + "; restore the profile before reconciling profile drift")

    // read-only validation findings. Structural parsing stays
    // lenient so getTask can always surface state; validateTask must still fail
    // explicitly on a missing/drifted profile and on contract drift. Empty means
    // the persisted state is consistent with the current registry and its own
    // recorded fingerprints.
    let validationFindings (profiles: Map<string, EffectiveProfile>) (task: TaskModel) = [
        match Map.tryFind task.Profile profiles with
        | None -> yield profileUnavailableMessage task
        | Some profile when profile.Fingerprint <> task.ProfileFingerprint -> yield profileDriftMessage task
        | Some _ -> ()
        if contractDrift task then
            yield contractDriftMessage
    ]

    let private reclassificationTarget (kind: Kind) (profileIdText: string) = ReclassificationTarget($"{kindToString kind}|{profileIdText}")

    let internal reclassificationGuardAdditions (profiles: Map<string, EffectiveProfile>) (task: TaskModel) (request: ReclassificationRequest) : Guard list =
        let kind = request.Kind |> Option.defaultValue task.Kind
        let targetProfileId = request.Profile |> Option.defaultValue task.Profile

        match Map.tryFind targetProfileId profiles with
        | None -> []
        | Some targetProfile ->
            let existingIds = task.Guards |> List.map _.Id

            syncProfileGuards task.Guards task.ProfileGuardKeys targetProfile kind ((contractStateOf task) = Baselined)
            |> List.map _.Guard
            |> List.filter (fun guard -> not (List.contains guard.Id existingIds))

    // Baselined weakening requires User authority through the trusted context path.
    let private decideReclassification
        (profiles: Map<string, EffectiveProfile>)
        (now: DateTimeOffset)
        (trustedContext: TrustedDecisionContext option)
        (task: TaskModel)
        (request: ReclassificationRequest)
        = result {
        let! _ = nonEmpty "reclassification reason" request.Reason
        let kind = request.Kind |> Option.defaultValue task.Kind
        let targetProfileId = request.Profile |> Option.defaultValue task.Profile

        if kind = task.Kind && targetProfileId = task.Profile then
            return! Error(InvalidInput "reclassification must change the task kind or profile")

        let! targetProfile =
            match Map.tryFind targetProfileId profiles with
            | Some profile -> Ok profile
            | None -> Error(InvalidInput $"unknown profile '{targetProfileId}'")

        let syncEvents = [
            TaskReclassified(kind, targetProfileId, targetProfile.Fingerprint)
            ProfileGuardsSynced(syncProfileGuards task.Guards task.ProfileGuardKeys targetProfile kind ((contractStateOf task) = Baselined))
        ]

        match (contractStateOf task) with
        | Draft -> return syncEvents
        | Baselined ->
            let weakening =
                kind <> task.Kind
                || (match Map.tryFind task.Profile profiles with
                    | Some current -> profileWeakening current targetProfile
                    | None -> true)

            let minimumAuthority =
                if weakening then
                    MinimumAuthority.UserAuthority
                else
                    MinimumAuthority.CoordinatorAuthority

            match
                authorize
                    now
                    task
                    "task_apply.reclassify-task"
                    ContractRevision
                    (reclassificationTarget kind targetProfileId)
                    minimumAuthority
                    None
                    trustedContext
            with
            | Error error -> return! Error error
            | Ok(ReuseDecision _) -> return syncEvents
            | Ok(NewDecision decision) -> return DecisionAdded decision :: syncEvents
    }

    let private decideCommand (now: DateTimeOffset) (trustedContext: TrustedDecisionContext option) (observed: Observed) (task: TaskModel) command =
        decideUngated now trustedContext observed task command

    // baselined profile drift reconciles monotonically toward the
    // current registry profile; removed requirements are never deleted.
    let private decideProfileReconciliation
        (profiles: Map<string, EffectiveProfile>)
        (now: DateTimeOffset)
        (trustedContext: TrustedDecisionContext option)
        (task: TaskModel)
        =
        if not (isTaskOpen task) then
            Error [ InvalidTransition "a terminal task cannot reconcile profile drift; reopen it instead" ]
        else
            match Map.tryFind task.Profile profiles with
            | None -> Error [ profileUnavailableError task ]
            | Some profile when profile.Fingerprint = task.ProfileFingerprint ->
                Error [ InvalidTransition "profile reconciliation requires unresolved profile drift" ]
            | Some profile ->
                match
                    authorize
                        now
                        task
                        "task_apply.reconcile-profile-drift"
                        ContractRevision
                        (ReclassificationTarget($"profileDrift:{task.Profile}"))
                        MinimumAuthority.CoordinatorAuthority
                        None
                        trustedContext
                with
                | Error error -> Error [ error ]
                | Ok(ReuseDecision _) ->
                    Ok [
                        ProfileDriftReconciled profile.Fingerprint
                        ProfileGuardsSynced(syncProfileGuards task.Guards task.ProfileGuardKeys profile task.Kind true)
                    ]
                | Ok(NewDecision decision) ->
                    Ok [
                        DecisionAdded decision
                        ProfileDriftReconciled profile.Fingerprint
                        ProfileGuardsSynced(syncProfileGuards task.Guards task.ProfileGuardKeys profile task.Kind true)
                    ]

    let private applyProfileGuards (syncedGuards: MaterializedGuard list) (task: TaskModel) = {
        task with
            Guards =
                (task.Guards |> List.filter (fun guard -> guard.Origin <> ProfileMaterialized))
                @ (syncedGuards |> List.map _.Guard)
            ProfileGuardKeys =
                syncedGuards
                |> List.choose (fun item -> item.Key |> Option.map (fun key -> item.Guard.Id, key))
                |> Map.ofList
    }

    // A drifted Draft contract absorbs the current profile guards before any
    // command is validated; returns the synced guards and the prospective task.
    let private draftProfileSync (profile: EffectiveProfile) (task: TaskModel) =
        let syncedGuards = syncProfileGuards task.Guards task.ProfileGuardKeys profile task.Kind false

        syncedGuards, applyProfileGuards syncedGuards task

    // The task a command is decided against: a drifted Draft is shown with the
    // profile guards the same apply will sync, so a confirmation renders exactly
    // the guards it commits.
    let internal effectiveTask (profiles: Map<string, EffectiveProfile>) (task: TaskModel) =
        match Map.tryFind task.Profile profiles with
        | Some profile when profile.Fingerprint <> task.ProfileFingerprint && (contractStateOf task) = Draft -> snd (draftProfileSync profile task)
        | _ -> task

    // The command as decide normalizes and persists it, derived with the same validation decide runs.
    // A command that reached the User-authority denial has already passed that validation.
    let internal canonicalCommand (task: TaskModel) (command: TaskCommand) : TaskCommand =
        match command with
        | ApplyContractPatch(patch, decisionRef) ->
            match validateContractPatch task patch with
            | Ok valid -> ApplyContractPatch(valid, decisionRef)
            | Error _ -> command
        | ApprovePlan exceptions -> ApprovePlan(canonicalPlanExceptions exceptions)
        | ReclassifyTask request ->
            match nonEmpty "reclassification reason" request.Reason with
            | Ok reason -> ReclassifyTask { request with Reason = reason }
            | Error _ -> command
        | ResumeTask resolution ->
            match nonEmpty "resume resolution" resolution with
            | Ok valid -> ResumeTask valid
            | Error _ -> command
        | _ -> command

    // A missing or drifted profile no longer refuses mutation. The guards
    // materialized when the task was created remain the policy; a Draft contract
    // still absorbs the current profile so its guards are materialized before the
    // command is validated, and an explicit reconcile remains available.
    let private decideCore
        (profiles: Map<string, EffectiveProfile>)
        (now: DateTimeOffset)
        (trustedContext: TrustedDecisionContext option)
        (observed: Observed)
        (task: TaskModel)
        command
        =
        match command with
        | ReconcileProfileDrift -> decideProfileReconciliation profiles now trustedContext task
        | ReclassifyTask request -> decideReclassification profiles now trustedContext task request |> Result.mapError List.singleton
        | _ ->
            match Map.tryFind task.Profile profiles with
            | None -> decideCommand now trustedContext observed task command
            | Some profile ->
                let drift = profile.Fingerprint <> task.ProfileFingerprint

                match command with
                | ReopenTask request when drift ->
                    // reopen re-resolves the profile and materializes
                    // new/stronger requirements in the same apply as the reopen.
                    match decideCommand now trustedContext observed task command with
                    | Error errors -> Error errors
                    | Ok events ->
                        let reopened = applyReopen task request

                        Ok(
                            events
                            @ [
                                ProfileGuardsSynced(syncProfileGuards reopened.Guards task.ProfileGuardKeys profile task.Kind true)
                                ProfileDriftReconciled profile.Fingerprint
                            ]
                        )
                | _ when drift && (contractStateOf task) = Draft ->
                    // a Draft contract absorbs the current
                    // Profile, and its mandatory guards must be materialized before
                    // the command is validated so the command cannot bypass the
                    // newly materialized obligations.
                    let syncedGuards, prospective = draftProfileSync profile task

                    match decideCommand now trustedContext observed prospective command with
                    | Error errors -> Error errors
                    | Ok events -> Ok(ProfileGuardsSynced syncedGuards :: ProfileDriftReconciled profile.Fingerprint :: events)
                | _ ->
                    match decideCommand now trustedContext observed task command with
                    | Error errors -> Error errors
                    | Ok events -> Ok events

    let private guardTransition (current: TaskModel) event =
        match event with
        | GuardAdded guard -> Some { current with Guards = current.Guards @ [ guard ] }
        | ContractPatchApplied(patch, baselined) ->
            let next = applyContractPatch current patch
            Some(
                if baselined then
                    {
                        next with
                            ContractRevision = current.ContractRevision + 1
                            ContractFingerprint = contractFingerprintOf (contractContentOf next)
                    }
                else
                    next
            )
        | TaskReopened request -> Some(applyReopen current request)
        | GuardDispositionSet(id, disposition) ->
            Some {
                current with
                    Guards =
                        current.Guards
                        |> List.map (fun guard -> if guard.Id = id then { guard with Disposition = disposition } else guard)
            }
        | ProfileGuardsSynced synced -> Some(applyProfileGuards synced current)
        | _ -> None

    // Only a resume-task command passes a suspended task.
    let internal suspensionRefusal (task: TaskModel) command : RuntimeError option =
        match command, task.Suspension with
        | ResumeTask _, _ -> None
        | _, Some suspension ->
            Some(InvalidTransition $"{SuspensionRefusalPrefix} '{suspension.ReportId}'; only a resume-task with User-confirmed resolution can lift it")
        | _, None -> None

    // while the persisted contract no longer matches its recorded
    // fingerprint, material mutations are rejected; only reconciliation may
    // proceed. Read-only analysis uses getTask/validateTask, not decide. The
    // decision instant is an explicit input so decide stays pure and
    // deterministic; the imperative apply boundary supplies it.
    let private decideWithTrustedContext
        (profiles: Map<string, EffectiveProfile>)
        (now: DateTimeOffset)
        trustedContext
        (observed: Observed)
        (task: TaskModel)
        command
        =
        let decision =
            match command with
            | ResumeTask _ -> decideCore profiles now trustedContext observed task command
            | _ when (suspensionRefusal task command).IsSome -> Error [ (suspensionRefusal task command).Value ]
            | ReconcileContractDrift _ -> decideCore profiles now trustedContext observed task command
            | _ when contractDrift task -> Error [ InvalidTransition(contractDriftMessage + "; reconcile before mutating state") ]
            | _ -> decideCore profiles now trustedContext observed task command
        decision

    let decideObserved (profiles: Map<string, EffectiveProfile>) (now: DateTimeOffset) (observed: Observed) (task: TaskModel) command =
        decideWithTrustedContext profiles now None observed task command

    let decide (profiles: Map<string, EffectiveProfile>) (now: DateTimeOffset) (task: TaskModel) command = decideObserved profiles now unobserved task command

    let decideTrusted (profiles: Map<string, EffectiveProfile>) (now: DateTimeOffset) context task command =
        decideWithTrustedContext profiles now (Some context) unobserved task command

    let private supersedeEvidence (current: TaskModel) (ids: string list) (reason: string) =
        let retiring (record: EvidenceRecord) = record.Validity = Valid && List.contains record.Evidence.Id ids

        let evidence =
            current.Evidence
            |> List.map (fun record -> if retiring record then { record with Validity = Superseded reason } else record)

        let validIds =
            evidence
            |> List.filter (fun record -> record.Validity = Valid)
            |> List.map (fun record -> record.Evidence.Id)

        let acceptanceCriteria =
            current.AcceptanceCriteria
            |> List.map (fun criterion ->
                match criterion.State with
                | Verified refs ->
                    let remaining = refs |> List.filter (fun reference -> List.contains reference validIds)
                    if remaining.IsEmpty then
                        { criterion with State = Pending }
                    else
                        { criterion with State = Verified remaining }
                | Pending -> criterion)

        // Cascade steps 3-6: the mechanical cascade reopens affected
        // WorkItems/parents and the Task lifecycle after the Evidence flips.
        // Superseded Evidence no longer counts as attached to a WorkItem,
        // so stale refs are pruned before the cascade evaluates Guards.
        let rec pruneEvidenceRefs (items: WorkItem list) =
            items
            |> List.map (fun item -> {
                item with
                    EvidenceRefs = item.EvidenceRefs |> List.filter (fun reference -> List.contains reference validIds)
                    Children = pruneEvidenceRefs item.Children
            })

        invalidationCascade {
            current with
                Evidence = evidence
                AcceptanceCriteria = acceptanceCriteria
                WorkItems = pruneEvidenceRefs current.WorkItems
        }

    let evolve (task: TaskModel) events =
        events
        |> List.fold
            (fun (current: TaskModel) event ->
                match event with
                | StartWorkItem id -> {
                    current with
                        WorkItems = mapWorkItem id (fun item -> { item with State = ActiveWork }) current.WorkItems
                  }
                | ContractBaselined fingerprint ->
                    // the fingerprint recorded at baseline anchors the
                    // canonical contract; the initial revision established at create
                    // is retained, so no revision bump occurs here.
                    { current with ContractFingerprint = fingerprint }
                | CompleteWorkItem(id, completion) -> {
                    current with
                        WorkItems =
                            current.WorkItems
                            |> mapWorkItem id (fun item -> {
                                item with
                                    State = DoneWork
                                    // Non-Task Result field: this is the WorkCompletion record payload.
                                    Result = Some completion.Result
                                    // Persist the exact refs decide evaluated so target-scoped
                                    // Guards still see them after a reload or supersession cascade.
                                    EvidenceRefs = completion.EvidenceRefs
                            })
                  }
                | WaitWorkItem(id, condition) -> {
                    current with
                        WorkItems =
                            current.WorkItems
                            |> mapWorkItem id (fun item -> { item with State = WaitingWork condition; Result = None })
                  }
                | BlockWorkItem(id, blocker) -> {
                    current with
                        WorkItems =
                            current.WorkItems
                            |> mapWorkItem id (fun item -> { item with State = BlockedWork blocker; Result = None })
                  }
                | ResumeWorkItem(id, _) -> {
                    current with
                        WorkItems = current.WorkItems |> mapWorkItem id (fun item -> { item with State = PendingWork; Result = None })
                  }
                | RebindOwner _ ->
                    // Command-only form; decide always normalizes it into OwnerRebound.
                    current
                | OwnerRebound(id, owner) -> {
                    current with
                        WorkItems = current.WorkItems |> mapWorkItem id (fun item -> { item with Owner = Some owner })
                  }
                | AddEvidence evidence -> {
                    current with
                        Evidence = current.Evidence @ [ { Evidence = evidence; Validity = Valid } ]
                  }
                | SupersedeEvidence(id, reason) -> supersedeEvidence current [ id ] reason
                | VerifyAcceptanceCriterion(id, refs) -> {
                    current with
                        AcceptanceCriteria =
                            current.AcceptanceCriteria
                            |> List.map (fun item -> if item.Id = id then { item with State = Verified refs } else item)
                  }
                | AddGuard _ ->
                    // Command-only form; decide always normalizes it into GuardAdded.
                    current
                | GuardAdded _
                | GuardDispositionSet _
                | TaskReopened _
                | ContractPatchApplied _
                | ProfileGuardsSynced _ -> guardTransition current event |> Option.get
                | ApprovePlan _
                | MarkGuardNotApplicable _
                | WaiveGuard _ ->
                    // Command-only forms; decide always normalizes them into
                    // DecisionAdded, GuardDispositionSet and, for a draft plan, ContractBaselined.
                    current
                | AddDecision _ ->
                    // Command-only form; decide always normalizes it into DecisionAdded.
                    current
                | DecisionAdded decision -> { current with Decisions = current.Decisions @ [ decision ] }
                | AddQuestion _ ->
                    // Command-only form; decide always normalizes it into QuestionOpened.
                    current
                | QuestionOpened question -> { current with Questions = current.Questions @ [ question ] }
                | ResolveQuestion _ ->
                    // Command-only form; decide always normalizes it into QuestionResolved.
                    current
                | QuestionResolved(id, reference) -> {
                    current with
                        Questions =
                            current.Questions
                            |> List.map (fun question ->
                                if question.Id = id then
                                    { question with State = Resolved reference }
                                else
                                    question)
                  }
                | ReopenTask _ ->
                    // Command-only form; decide always normalizes it into TaskReopened.
                    current
                | ApplyContractPatch _ ->
                    // Command-only form; decide always normalizes it into ContractPatchApplied.
                    current
                | ReconcileContractDrift _ ->
                    // Command-only form; decide always normalizes it into ContractDriftReconciled.
                    current
                | ContractDriftReconciled plan ->
                    match plan with
                    | ReconciliationPlan.RestoreCanonicalContract content ->
                        // restore prose and AC ids/text, preserving the
                        // verification state of criteria that survive by id.
                        let acceptanceCriteria =
                            content.AcceptanceCriteria
                            |> List.map (fun (id, text) ->
                                match current.AcceptanceCriteria |> List.tryFind (fun criterion -> criterion.Id = id) with
                                | Some existing -> { existing with Text = text }
                                | None -> { Id = id; Text = text; State = Pending })

                        {
                            current with
                                Objective = content.Objective
                                Scope = content.Scope
                                NonGoals = content.NonGoals
                                AcceptanceCriteria = acceptanceCriteria
                                ContractRevision = current.ContractRevision + 1
                        }
                    | ReconciliationPlan.AcceptExternalContract ->
                        // adopt the current content as the new canonical
                        // contract, clearing drift without discarding history.
                        {
                            current with
                                ContractFingerprint = contractFingerprintOf (contractContentOf current)
                                ContractRevision = current.ContractRevision + 1
                        }
                | ReclassifyTask _ ->
                    // Command-only form; decide always normalizes it into TaskReclassified.
                    current
                | TaskReclassified(kind, profile, fingerprint) -> {
                    current with
                        Kind = kind
                        Profile = profile
                        ProfileFingerprint = fingerprint
                  }
                | ReconcileProfileDrift ->
                    // Command-only form; decide always normalizes it into ProfileDriftReconciled.
                    current
                | ProfileDriftReconciled fingerprint -> { current with ProfileFingerprint = fingerprint }
                | CompleteTask handoff -> { current with TerminalHandoff = Some handoff }
                | RegisterChecklist _
                | RecordChecklistResults _ ->
                    // Command-only forms; decide always normalizes them into events.
                    current
                | EstablishChangeBaseline _
                | RecordReview _ ->
                    // Command-only forms; decide always normalizes them into events.
                    current
                | ResumeTask _ ->
                    // Command-only form; decide always normalizes it into TaskResumed.
                    current
                | TaskResumed -> { current with Suspension = None }
                | ChangeBaselineEstablished tracking -> { current with ChangeTracking = current.ChangeTracking @ [ tracking ] }
                | ReviewRecorded(repository, recorded, pruned) -> {
                    current with
                        ChangeTracking =
                            current.ChangeTracking
                            |> List.map (fun tracking ->
                                if tracking.Name = repository then
                                    { tracking with Reviewed = mergeReviews tracking.Reviewed recorded pruned }
                                else
                                    tracking)
                  }
                | ChecklistRegistered round -> { current with Checklists = current.Checklists @ [ round ] }
                | ChecklistResultsRecorded(workItemId, mandate, results) ->
                    let target =
                        current.Checklists
                        |> List.mapi (fun index round -> index, round)
                        |> List.filter (fun (_, round) -> round.WorkItemId = workItemId && round.Mandate = mandate)
                        |> List.tryLast
                        |> Option.map fst
                    match target with
                    | None -> current
                    | Some targetIndex -> {
                        current with
                            Checklists =
                                current.Checklists
                                |> List.mapi (fun index round ->
                                    if index = targetIndex then
                                        { round with Results = retainedChecklistResults current round.Results results }
                                    else
                                        round)
                      })
            task

// Pure decide receives the decision instant explicitly. This public variant is
// the explicit-time entry used by the imperative apply boundary (see applyTask);
// passing time as an argument keeps decide deterministic with no ambient clock
// read inside the domain.
let decideAt (profiles: Map<string, EffectiveProfile>) (now: DateTimeOffset) (task: TaskModel) command = Domain.decide profiles now task command

// Only the commands that can require a User decision need an identity; the rest are never prepared.
let private trustedCommandParts (command: TaskCommand) =
    let reference (decisionRef: DecisionRef option) =
        decisionRef |> Option.map (fun (DecisionRef text) -> text) |> Option.defaultValue ""

    match command with
    | ApprovePlan exceptions ->
        let entries (items: PlanException list) = counted (items |> List.collect (fun item -> [ item.GuardId; item.Reason ]))
        ("approve-plan" :: entries exceptions.NotApplicable) @ entries exceptions.Waived
    | ApplyContractPatch(patch, decisionRef) -> [ "patch"; contractPatchIdOf patch; reference decisionRef ]
    | ReconcileContractDrift plan -> [ "reconcile"; contractReconciliationId plan ]
    | ReclassifyTask request -> [
        "reclassify"
        request.Kind |> Option.map kindToString |> Option.defaultValue ""
        request.Profile |> Option.defaultValue ""
        request.Reason
      ]
    | MarkGuardNotApplicable(id, decisionRef) -> [ "mark-not-applicable"; id; reference decisionRef ]
    | WaiveGuard(id, decisionRef) -> [ "waive-guard"; id; reference decisionRef ]
    | ResumeTask resolution -> [ "resume"; resolution ]
    | _ -> []

let private trustedBinding
    (profiles: Map<string, EffectiveProfile>)
    (task: TaskModel)
    (effective: TaskModel)
    (command: TaskCommand)
    (operation: string)
    (kind: DecisionKind)
    (target: DecisionTarget)
    (additions: Guard list)
    =
    let snapshot (model: TaskModel) = model |> Dto.fromDomain |> Dto.toCanonicalJson

    let profileParts =
        profiles
        |> Map.toList
        |> List.collect (fun (id, profile) ->
            let origin =
                match profile.Origin with
                | BuiltIn -> "builtIn"
                | Global -> "global"
                | Project -> "project"
                | Overlay -> "overlay"

            [ id; profile.Fingerprint; origin ])

    let guardParts (guard: Guard) =
        let spec: GuardSpec = {
            Id = guard.Id
            Target = guard.Target
            Checkpoint = guard.Checkpoint
            Requirement = guard.Requirement
            Applicability = guard.Applicability
            Waiver = guard.Waiver
        }

        canonicalGuardSpec spec + "|" + guardOriginToString guard.Origin

    [
        "trusted-binding"
        task.Id
        string task.StateRevision
        string task.ContractRevision
        task.ContractFingerprint
        snapshot task
        snapshot effective
        operation
        decisionKindToString kind
        decisionTargetToString target
    ]
    @ counted (trustedCommandParts command)
    @ counted profileParts
    @ counted (additions |> List.map guardParts)
    |> canonicalHash

let internal prepareTrustedDecision
    (profiles: Map<string, EffectiveProfile>)
    (now: DateTimeOffset)
    (task: TaskModel)
    (command: TaskCommand)
    : Result<TrustedDecisionRequest, RuntimeError list> =
    match decideAt profiles now task command with
    | Ok _ -> Error [ InvalidTransition "the command does not require a new trusted User decision" ]
    | Error errors ->
        match errors with
        | [ AuthorityDenied(metadata, _) ] when
            metadata.RequiredAuthority = MinimumAuthority.UserAuthority
            && metadata.DecisionRefStatus = DecisionRefStatus.Absent
            && metadata.Target.IsSome
            && metadata.DecisionKind.IsSome
            ->
            match metadata.DecisionKind, metadata.Target with
            | Some kind, Some target ->
                let effective = Domain.effectiveTask profiles task

                let additions =
                    match command with
                    | ReclassifyTask request -> Domain.reclassificationGuardAdditions profiles task request
                    | _ -> []

                let capabilities =
                    match command with
                    | ReclassifyTask request ->
                        let required (profile: EffectiveProfile) = profile.Definition.CapabilityEnvelope.Required

                        Map.tryFind (request.Profile |> Option.defaultValue task.Profile) profiles
                        |> Option.map (fun target -> {
                            CurrentRequired = Map.tryFind task.Profile profiles |> Option.map required
                            TargetRequired = required target
                        })
                    | _ -> None

                Ok {
                    TaskId = task.Id
                    StateRevision = task.StateRevision
                    Command = command
                    Operation = metadata.Operation
                    Kind = kind
                    Target = target
                    Task = effective
                    GuardAdditions = additions
                    Capabilities = capabilities
                    Canonical = Domain.canonicalCommand effective command
                    Binding = trustedBinding profiles task effective command metadata.Operation kind target additions
                }
            | _ -> Error errors
        | _ -> Error errors

// Only this canonical denial can lead from the ordinary Coordinator path to a native confirmation.
let internal isUserAuthorityDenial (error: RuntimeError) =
    match error with
    | AuthorityDenied(metadata, _) ->
        metadata.RequiredAuthority = MinimumAuthority.UserAuthority
        && metadata.Target.IsSome
        && metadata.DecisionKind.IsSome
    | _ -> false

// A command that needs no new User decision, or fails for another reason, keeps its own diagnostic.
let private preparedTrustedDecision
    (profiles: Map<string, EffectiveProfile>)
    (task: TaskModel)
    (command: TaskCommand)
    : Result<TrustedDecisionRequest, RuntimeError> =
    match prepareTrustedDecision profiles DateTimeOffset.UtcNow task command with
    | Ok request -> Ok request
    | Error [ error ] -> Error error
    | Error errors ->
        match
            errors
            |> List.tryFind (function
                | InvalidTransition message -> message.StartsWith(SuspensionRefusalPrefix, StringComparison.Ordinal)
                | _ -> false)
        with
        | Some refusal -> Error refusal
        | None -> Error(InvalidInput(errors |> List.map errorMessage |> String.concat "; "))

// Revalidation under the lock prevents stale confirmation from authorizing a changed task.
let internal decideTrustedAt
    (profiles: Map<string, EffectiveProfile>)
    (now: DateTimeOffset)
    (context: TrustedDecisionContext)
    (task: TaskModel)
    (command: TaskCommand)
    : Result<TaskCommand list, RuntimeError list> =
    if
        context.TaskId <> task.Id
        || context.StateRevision <> task.StateRevision
        || context.Command <> command
    then
        Error [
            InvalidTransition "trusted User decision context does not match this task, revision, and command"
        ]
    else
        match prepareTrustedDecision profiles now task command with
        | Error errors -> Error errors
        | Ok request when
            request.Operation = context.Operation
            && request.Kind = context.Kind
            && request.Target = context.Target
            ->
            Domain.decideTrusted profiles now context task command
        | Ok _ ->
            Error [
                InvalidTransition "trusted User decision context does not match the canonical authorization requirement"
            ]

// Deterministic 3-arg entry for callers/tests that already hold a task: it
// anchors runtime-created Decisions to the task creation instant, so replaying
// a domain model yields identical events with no ambient time read.
let decide (profiles: Map<string, EffectiveProfile>) (task: TaskModel) command = decideAt profiles task.Created task command

let evolve task events = Domain.evolve task events

let canCompleteTask task = Domain.canCompleteTask task

// The Assignment adapter consumes a WorkItem's durable effective owner
// (including inheritance) through this boundary instead of re-deriving ownership.
// A WorkItem with no effective owner cannot be assigned.
let resolveWorkItemOwner (task: TaskModel) (workItemIdText: string) : Result<WorkItem * Owner, RuntimeError> =
    match Domain.findWorkItem workItemIdText task.WorkItems with
    | None -> Error(NotFound $"WorkItem '{workItemIdText}' was not found")
    | Some item ->
        match Domain.effectiveOwner task workItemIdText with
        | Some owner -> Ok(item, owner)
        | None -> Error(InvalidInput $"WorkItem '{workItemIdText}' has no effective owner; assign or inherit an owner before projecting an Assignment")

let serialize task = task |> Dto.fromDomain |> Dto.toCanonicalJson

// Pure deserialization validates against the built-in general profile only.
let deserialize json =
    match Dto.fromJson json with
    | Error error -> Error error
    | Ok dto -> Domain.fromDto builtinProfiles true dto

let private hasPersistedUserClaim (dto: TaskDto) =
    dto.Decisions
    |> List.exists (fun decision ->
        String.Equals(decision.Authority, "user", StringComparison.OrdinalIgnoreCase)
        || not (String.IsNullOrWhiteSpace decision.ConfirmationRef))

let private parseTaskDto requestedId json =
    match Dto.fromJson json with
    | Error error -> Error error
    | Ok dto when dto.Id <> requestedId -> Error(InvalidInput "runtime task identity does not match requested task")
    | Ok dto -> Ok dto

// Runtime sidecars and locks must stay physically inside the project root. A
// junction/symlink planted at `.tasks`, the task directory, or the sidecar/lock
// name would otherwise redirect reads and writes outside the root, so every
// component from the root to the leaf is rejected when it is a reparse point.
module private PathSafety =
    let private comparison =
        if OperatingSystem.IsWindows() then
            StringComparison.OrdinalIgnoreCase
        else
            StringComparison.Ordinal

    let private separator = string Path.DirectorySeparatorChar

    let private normalize (path: string) =
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

    let private isWithin (root: string) (candidate: string) =
        candidate.Equals(root, comparison) || candidate.StartsWith(root + separator, comparison)

    /// True only for an existing file or directory whose final entry is a
    /// reparse point (a junction/symlink itself, not its target).
    let isReparseLeaf (path: string) =
        (File.Exists path || Directory.Exists path)
        && (File.GetAttributes path).HasFlag FileAttributes.ReparsePoint

    /// Resolve a runtime path, failing closed when it escapes the project root or
    /// traverses/lands on a reparse point. The root itself is the trust anchor and
    /// must not be a reparse point.
    let tryResolve (root: string) (candidate: string) : Result<string, RuntimeError> =
        try
            let rootPath = normalize root
            let full = normalize candidate

            if not (Directory.Exists rootPath) then
                Error(InvalidInput $"project root does not exist: {rootPath}")
            elif not (isWithin rootPath full) then
                Error(InvalidInput $"path escapes the project root: {full}")
            elif (File.GetAttributes rootPath).HasFlag FileAttributes.ReparsePoint then
                Error(InvalidInput "project root must not be a reparse point")
            else
                let mutable directory = DirectoryInfo(Path.GetDirectoryName full)
                let mutable reparse = None

                while not (isNull directory) && not (normalize(directory.FullName).Equals(rootPath, comparison)) do
                    if directory.Exists && directory.Attributes.HasFlag FileAttributes.ReparsePoint then
                        reparse <- Some directory.FullName

                    directory <- directory.Parent

                if isNull directory then
                    Error(InvalidInput $"path escapes the project root: {full}")
                elif reparse.IsSome then
                    Error(InvalidInput $"path must not traverse a reparse point: {reparse.Value}")
                elif isReparseLeaf full then
                    Error(InvalidInput $"file must not be a reparse point: {full}")
                else
                    Ok full
        with
        | :? IOException as error -> Error(PersistenceFailure $"could not resolve runtime path: {error.Message}")
        | :? UnauthorizedAccessException as error -> Error(PersistenceFailure $"could not resolve runtime path: {error.Message}")
        | :? ArgumentException as error -> Error(PersistenceFailure $"could not resolve runtime path: {error.Message}")
        | :? NotSupportedException as error -> Error(PersistenceFailure $"could not resolve runtime path: {error.Message}")

// A path check is not an ownership boundary: an attacker can replace an
// already-checked directory with a junction before an operation uses it. Keep
// opened handles to every directory in the root-to-task path for the complete
// lock critical section. Windows' directory handles deny deletion of the opened
// directories. The normal path checks remain useful diagnostics, but the handles
// close the check/use gap for both creation and existing-record operations.
module private DirectoryBoundary =
    [<Literal>]
    let private InvalidHandle = -1

    [<Literal>]
    let private FileShareRead = 0x00000001u

    [<Literal>]
    let private FileShareWrite = 0x00000002u

    [<Literal>]
    let private OpenExisting = 3u

    [<Literal>]
    let private BackupSemantics = 0x02000000u

    [<Literal>]
    let private OpenReparsePoint = 0x00200000u

    [<DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)>]
    extern IntPtr createFile(
        string path,
        uint32 desiredAccess,
        uint32 shareMode,
        IntPtr securityAttributes,
        uint32 creationDisposition,
        uint32 flagsAndAttributes,
        IntPtr templateFile
    )

    [<DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)>]
    extern uint32 getFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint32 capacity, uint32 flags)

    let private closeHandle (handle: SafeFileHandle) =
        if not (isNull handle) then
            handle.Dispose()

    let private windowsPathMatchesHandle (path: string) (handle: SafeFileHandle) =
        if not (OperatingSystem.IsWindows()) then
            true
        else
            let normalizeComparisonPath (value: string) =
                let full = Path.GetFullPath value
                let filesystemRoot = Path.GetPathRoot full

                if String.Equals(full, filesystemRoot, StringComparison.OrdinalIgnoreCase) then
                    filesystemRoot
                else
                    full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

            let buffer = StringBuilder(1024)
            let length = getFinalPathNameByHandle (handle, buffer, uint32 buffer.Capacity, 0u)

            if length = 0u || length >= uint32 buffer.Capacity then
                false
            else
                let actual = buffer.ToString()
                let withoutDevicePrefix =
                    if actual.StartsWith("\\\\?\\", StringComparison.Ordinal) then
                        actual.Substring(4)
                    else
                        actual

                String.Equals(normalizeComparisonPath withoutDevicePrefix, normalizeComparisonPath path, StringComparison.OrdinalIgnoreCase)

    let openExisting (path: string) : Result<SafeFileHandle, RuntimeError> =
        try
            let handle =
                if OperatingSystem.IsWindows() then
                    let nativeHandle =
                        createFile (
                            path,
                            0u,
                            (FileShareRead ||| FileShareWrite),
                            IntPtr.Zero,
                            OpenExisting,
                            (BackupSemantics ||| OpenReparsePoint),
                            IntPtr.Zero
                        )

                    if nativeHandle = IntPtr(InvalidHandle) then
                        Error(PersistenceFailure $"could not open directory boundary: {path}")
                    else
                        Ok(new SafeFileHandle(nativeHandle, true))
                else
                    Error(PersistenceFailure "directory handle boundaries are unsupported on this platform")

            match handle with
            | Error error -> Error error
            | Ok directoryHandle ->
                if not (windowsPathMatchesHandle path directoryHandle) then
                    closeHandle directoryHandle
                    Error(InvalidInput $"directory boundary changed before creation: {path}")
                elif PathSafety.isReparseLeaf path then
                    closeHandle directoryHandle
                    Error(InvalidInput $"path must not be a reparse point: {path}")
                else
                    Ok directoryHandle
        with
        | :? IOException as error -> Error(PersistenceFailure $"could not open directory boundary: {error.Message}")
        | :? UnauthorizedAccessException as error -> Error(PersistenceFailure $"could not open directory boundary: {error.Message}")
        | :? ArgumentException as error -> Error(PersistenceFailure $"could not open directory boundary: {error.Message}")

// Unix FileAttributes maps FIFOs to Normal, so lstat prevents a planted FIFO from stalling the mutex-held read.
module private FileKind =
    [<Literal>]
    let private S_IFMT = 0xF000

    [<Literal>]
    let private S_IFREG = 0x8000

    // Sequential layout matches release/11.0/pal_io.h FileStatus fields
    // in declaration order with default natural alignment; same order as
    // the C# struct in release/11.0/Interop.Stat.cs.
    [<StructLayout(LayoutKind.Sequential)>]
    type private FileStatus =
        struct
            val Flags: int32
            val Mode: int32
            val Uid: uint32
            val Gid: uint32
            val Size: int64
            val ATime: int64
            val ATimeNsec: int64
            val MTime: int64
            val MTimeNsec: int64
            val CTime: int64
            val CTimeNsec: int64
            val BirthTime: int64
            val BirthTimeNsec: int64
            val Dev: int64
            val RDev: int64
            val Ino: int64
            val UserFlags: uint32
            val HardLinkCount: int32
        end

    [<DllImport("libSystem.Native", EntryPoint = "SystemNative_LStat", CallingConvention = CallingConvention.Cdecl)>]
    extern int private lstat([<MarshalAs(UnmanagedType.LPUTF8Str)>] string path, FileStatus& output)

    /// Result of the Unix native classification. `Failure` carries the
    /// original exception so the caller can surface it as a typed
    /// `PersistenceFailure` instead of swallowing it.
    type private Classification =
        | Regular
        | NotRegular
        | Failure of exn

    let private unixClassify (path: string) : Classification =
        try
            let mutable status: FileStatus = Unchecked.defaultof<FileStatus>
            let result = lstat (path, &status)

            if result <> 0 then
                // Native lstat returns -1 on missing path, permission denied,
                // symlink loop, name too long, etc. None of these is a
                // regular file, so the entry is rejected at the same boundary
                // as a directory / FIFO / socket; the outer operation continues
                // with the remaining entries.
                NotRegular
            elif (status.Mode &&& S_IFMT) = S_IFREG then
                Regular
            else
                NotRegular
        with
        | :? DllNotFoundException as error -> Failure error
        | :? EntryPointNotFoundException as error -> Failure error
        | :? TypeLoadException as error ->
            // Struct layout mismatch with the native shim is a runtime /
            // configuration defect; surface it instead of treating it as a
            // safe "not regular".
            Failure error

    /// True only when the leaf at `path` is a regular file at that path.
    /// On Unix, the .NET 11 `SystemNative_LStat` shim classifies the entry
    /// itself, so symlinks, FIFOs, sockets, character devices, and block
    /// devices all yield `Ok false` without opening or blocking on them.
    /// A missing native shim or layout mismatch yields `Error
    /// PersistenceFailure`; expected per-entry failures (path missing,
    /// permission denied) yield `Ok false`.
    let isRegularFile (path: string) : Result<bool, RuntimeError> =
        if OperatingSystem.IsWindows() then
            try
                let attrs = File.GetAttributes path

                Ok(not (attrs.HasFlag FileAttributes.Directory) && not (attrs.HasFlag FileAttributes.ReparsePoint))
            with
            | :? IOException -> Ok false
            | :? UnauthorizedAccessException -> Ok false
        else
            match unixClassify path with
            | Regular -> Ok true
            | NotRegular -> Ok false
            | Failure error -> Error(PersistenceFailure $"SystemNative_LStat shim unavailable for {path}: {error.GetType().Name}: {error.Message}")

let private sidecarPath root requestedTaskId =
    match taskId requestedTaskId with
    | Error error -> Error error
    | Ok validId ->
        let fullRoot = Path.GetFullPath root
        let taskDirectory = Path.Combine(fullRoot, ".tasks", validId)

        result {
            let! safeTaskDirectory = PathSafety.tryResolve fullRoot taskDirectory
            let! sidecar = PathSafety.tryResolve fullRoot (Path.Combine(safeTaskDirectory, SidecarFileName))
            return sidecar, safeTaskDirectory
        }

// The OS mutex coordinates processes without leaving task-directory artifacts.
let private coordinationName (path: string) =
    let canonical =
        let fullPath = Path.GetFullPath path
        if OperatingSystem.IsWindows() then fullPath.ToUpperInvariant() else fullPath

    let digest = SHA256.HashData(Encoding.UTF8.GetBytes canonical) |> Convert.ToHexString
    if OperatingSystem.IsWindows() then
        $"Local\\Mcp.Workflow.Runtime.{digest}"
    else
        $"Mcp.Workflow.Runtime.{digest}"

// Internal observation of live native owner threads for the lock-exit regression.
let private lockOwnerGate = obj ()
let mutable private lockOwnerThreads = 0
let internal activeLockOwnerThreads () = lockOwnerThreads
let private adjustLockOwnerThreads delta = lock lockOwnerGate (fun () -> lockOwnerThreads <- lockOwnerThreads + delta)

// Named OS mutexes are thread-affine, so a dedicated background owner
// thread acquires and releases while the async transaction runs on the
// thread pool.
type internal LockObservation =
    | BeforeUnixGuard of abandoned: bool
    | AcquisitionPublished of Result<unit, exn>
    | ReleaseAttempt
    | ReleaseSucceeded

let internal withLockCore
    (observe: LockObservation -> unit)
    (path: string)
    (action: unit -> Async<Result<'a, RuntimeError>>)
    : Async<Result<'a, RuntimeError>> =
    let safeObserve observation =
        try
            observe observation
        with _ ->
            ()
    async {
        let! cancellationToken = Async.CancellationToken
        let name = coordinationName path
        let acquisitionCancelled = new ManualResetEvent(false)
        let releaseRequested = new ManualResetEvent(false)

        // Carries the raw exception so expected coordination failures can be typed
        // and unexpected faults re-raised instead of fabricated as persistence errors.
        let acquired =
            TaskCompletionSource<Result<unit, exn>>(TaskCreationOptions.RunContinuationsAsynchronously)

        let released = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        // The async only signals; the owner thread owns both event lifetimes.
        // Cancellation may abandon acquisition only; it must never release a held mutex.
        let signalAcquisitionCancelled () =
            try
                acquisitionCancelled.Set() |> ignore
            with :? ObjectDisposedException ->
                ()

        let signalRelease () =
            try
                releaseRequested.Set() |> ignore
            with :? ObjectDisposedException ->
                ()

        let owner =
            Thread(
                ThreadStart(fun () ->
                    let mutable mutex: Mutex = null
                    let mutable held = false
                    // Set on Unix when the acquire came from an AbandonedMutexException
                    // (the prior holder terminated without releasing), so the
                    // BeforeUnixGuard observation mirrors the actual native outcome.
                    let mutable acquiredThroughAbandonment = false
                    adjustLockOwnerThreads 1

                    let publishAcquire (result: Result<unit, exn>) =
                        if acquired.TrySetResult result then
                            safeObserve (AcquisitionPublished result)

                    try
                        try
                            mutex <- new Mutex(false, name)

                            // Windows WaitAny combines the cancel handle and the named
                            // mutex atomically; the Unix branch polls Mutex.WaitOne(50ms)
                            // because a named OS mutex cannot participate in any
                            // multi-handle wait. The owner thread holds the entire
                            // acquire/release cycle; abandonment occurs when a prior
                            // holder terminates without releasing.
                            let mutable signalled = -1

                            if OperatingSystem.IsWindows() then
                                let handles: WaitHandle[] = [| acquisitionCancelled :> WaitHandle; mutex :> WaitHandle |]

                                try
                                    signalled <- WaitHandle.WaitAny handles
                                with :? AbandonedMutexException as abandoned ->
                                    signalled <- abandoned.MutexIndex

                                    // Ownership transfers only when the abandoned handle
                                    // is the mutex slot, never the cancel slot.
                                    if abandoned.MutexIndex = 1 then
                                        held <- true
                            else
                                let acquisitionPollMs = 50
                                let mutable cancelled = false

                                while not cancelled && signalled < 0 do
                                    if acquisitionCancelled.WaitOne 0 then
                                        cancelled <- true
                                    else
                                        try
                                            if mutex.WaitOne acquisitionPollMs then
                                                held <- true
                                                signalled <- 1
                                        with :? AbandonedMutexException ->
                                            // Mutex.WaitOne raises AbandonedMutexException
                                            // without a MutexIndex (single-handle wait).
                                            acquiredThroughAbandonment <- true
                                            held <- true
                                            signalled <- 1

                            if signalled = 1 then
                                held <- true

                            // On Unix the polling cancel check runs before each WaitOne(50ms),
                            // so a cancel arriving during the wait itself is missed by that
                            // check. Recheck once on this owner thread so an interleaved
                            // successful or abandoned acquire still publishes CancellationError
                            // instead of Ok; held stays true so the existing finally releases
                            // the named mutex exactly once.

                            // BeforeUnixGuard fires between held-from-Unix and the
                            // cancelAfterAcquire recheck for deterministic test gating:
                            // a cancellation signaled inside the gate must be observed by
                            // the recheck that follows, never cached before the gate.
                            if held && not (OperatingSystem.IsWindows()) then
                                safeObserve (BeforeUnixGuard acquiredThroughAbandonment)

                            let cancelAfterAcquire = held && not (OperatingSystem.IsWindows()) && acquisitionCancelled.WaitOne 0

                            if cancelAfterAcquire then
                                publishAcquire (Error(OperationCanceledException "workflow lock acquisition was cancelled"))
                            elif held then
                                publishAcquire (Ok())
                                releaseRequested.WaitOne() |> ignore
                            else
                                // Cancelled before acquisition: nothing is held, so
                                // the owner exits without a release.
                                publishAcquire (Error(OperationCanceledException "workflow lock acquisition was cancelled"))
                        with error ->
                            // Any failure must still complete the await so the caller
                            // never waits on a dead owner thread.
                            publishAcquire (Error error)
                    finally
                        if held && not (isNull mutex) then
                            try
                                safeObserve ReleaseAttempt
                                mutex.ReleaseMutex()
                                safeObserve ReleaseSucceeded
                            with
                            | :? ApplicationException -> ()
                            | :? ObjectDisposedException -> ()

                        released.TrySetResult(()) |> ignore

                        if not (isNull mutex) then
                            mutex.Dispose()

                        acquisitionCancelled.Dispose()
                        releaseRequested.Dispose()
                        adjustLockOwnerThreads -1)
            )

        // Async.AwaitTask ignores F# cancellation, so the token is registered to
        // abandon acquisition only; a held mutex is released solely by the async
        // caller's post-action completion/finally.
        use cancellationRegistration = cancellationToken.Register(signalAcquisitionCancelled)

        owner.IsBackground <- true
        owner.Name <- "Mcp.Workflow.LockOwner"
        owner.Start()

        let acquireAndRun () = async {
            match! Async.AwaitTask acquired.Task with
            | Error error ->
                let expectedCoordinationFailure =
                    match error with
                    | :? UnauthorizedAccessException -> true
                    | :? IOException -> true
                    | :? WaitHandleCannotBeOpenedException -> true
                    | :? ArgumentException -> true
                    | _ -> false

                if expectedCoordinationFailure then
                    return Error(PersistenceFailure $"could not coordinate runtime operation: {error.Message}")
                else
                    return raise error
            | Ok() ->
                let! outcome = async {
                    try
                        let! value = action ()
                        return Choice1Of2 value
                    with error ->
                        return Choice2Of2 error
                }

                signalRelease ()
                do! Async.AwaitTask released.Task

                match outcome with
                | Choice1Of2 value -> return value
                | Choice2Of2 error -> return raise error
        }

        // Signal on every completion path, including cancellation before the owner
        // acquires, so a caller exit can never strand the owner holding the mutex.
        try
            return! acquireAndRun ()
        finally
            signalRelease ()
    }

let internal withLock (path: string) (action: unit -> Async<Result<'a, RuntimeError>>) : Async<Result<'a, RuntimeError>> = withLockCore ignore path action

let private withWindowsDirectoryBoundaries
    root
    taskDirectory
    createMissing
    (action: unit -> Async<Result<'a, RuntimeError>>)
    : Async<Result<'a, RuntimeError>> = async {
    let fullRoot = Path.GetFullPath root
    let tasksDirectory = Path.Combine(fullRoot, ".tasks")

    try
        // Unix has no complete descriptor-relative implementation, so only
        // Windows opens handles here; they are held across the awaited action.
        match DirectoryBoundary.openExisting fullRoot with
        | Error error -> return Error error
        | Ok rootHandle ->
            use rootHandle = rootHandle

            if createMissing then
                Directory.CreateDirectory tasksDirectory |> ignore

            match DirectoryBoundary.openExisting tasksDirectory with
            | Error error -> return Error error
            | Ok tasksHandle ->
                use tasksHandle = tasksHandle

                if createMissing then
                    Directory.CreateDirectory taskDirectory |> ignore

                match DirectoryBoundary.openExisting taskDirectory with
                | Error error -> return Error error
                | Ok taskHandle ->
                    use taskHandle = taskHandle
                    return! action ()
    with
    | :? OperationCanceledException as error -> return raise error
    | :? IOException as error -> return Error(PersistenceFailure $"could not establish runtime directory boundary: {error.Message}")
    | :? UnauthorizedAccessException as error -> return Error(PersistenceFailure $"could not establish runtime directory boundary: {error.Message}")
    | :? ArgumentException as error -> return Error(PersistenceFailure $"could not establish runtime directory boundary: {error.Message}")
    | :? NotSupportedException as error -> return Error(PersistenceFailure $"could not establish runtime directory boundary: {error.Message}")
}

// Read-only get path: lenient and registry-free so a task can still be inspected
// while its profile entry is missing or drifted.
let private readTaskLenient root requestedId path : Async<Result<TaskModel, RuntimeError>> = async {
    try
        if not (File.Exists path) then
            return Error(NotFound $"runtime sidecar does not exist: {path}")
        elif PathSafety.isReparseLeaf path then
            return Error(PersistenceFailure $"runtime sidecar must not be a reparse point: {path}")
        else
            let! bytes = awaitOperational (File.ReadAllBytesAsync path)
            let text = Encoding.UTF8.GetString bytes

            match parseTaskDto requestedId text with
            | Error error -> return Error error
            | Ok dto -> return Domain.fromStoredDto Map.empty false dto
    with
    | :? OperationCanceledException as error -> return raise error
    | :? IOException as error -> return Error(PersistenceFailure $"could not read runtime sidecar: {error.Message}")
    | :? UnauthorizedAccessException as error -> return Error(PersistenceFailure $"could not read runtime sidecar: {error.Message}")
}

// Registry-backed read used by apply/validate: a fingerprint mismatch is
// tolerated so decide can surface and reconcile drift.
let private readTaskWith root requestedId profiles path : Async<Result<TaskModel, RuntimeError>> = async {
    try
        if not (File.Exists path) then
            return Error(NotFound $"runtime sidecar does not exist: {path}")
        elif PathSafety.isReparseLeaf path then
            return Error(PersistenceFailure $"runtime sidecar must not be a reparse point: {path}")
        else
            let! bytes = awaitOperational (File.ReadAllBytesAsync path)
            let text = Encoding.UTF8.GetString bytes

            match parseTaskDto requestedId text with
            | Error error -> return Error error
            | Ok dto -> return Domain.fromStoredDto profiles false dto
    with
    | :? OperationCanceledException as error -> return raise error
    | :? IOException as error -> return Error(PersistenceFailure $"could not read runtime sidecar: {error.Message}")
    | :? UnauthorizedAccessException as error -> return Error(PersistenceFailure $"could not read runtime sidecar: {error.Message}")
}

// Reusing the read bytes prevents decisions from applying to a different snapshot.
let private readTaskWithSnapshot root requestedId profiles path : Async<Result<TaskModel * byte array, RuntimeError>> = async {
    try
        if not (File.Exists path) then
            return Error(NotFound $"runtime sidecar does not exist: {path}")
        elif PathSafety.isReparseLeaf path then
            return Error(PersistenceFailure $"runtime sidecar must not be a reparse point: {path}")
        else
            let! bytes = awaitOperational (File.ReadAllBytesAsync path)
            let text = Encoding.UTF8.GetString bytes

            match parseTaskDto requestedId text with
            | Error error -> return Error error
            | Ok dto ->
                match Domain.fromStoredDto profiles false dto with
                | Error error -> return Error error
                | Ok task -> return Ok(task, bytes)
    with
    | :? OperationCanceledException as error -> return raise error
    | :? IOException as error -> return Error(PersistenceFailure $"could not read runtime sidecar: {error.Message}")
    | :? UnauthorizedAccessException as error -> return Error(PersistenceFailure $"could not read runtime sidecar: {error.Message}")
}

let private loadTaskLenient root requestedId path = readTaskLenient root requestedId path

let private loadTaskWith root requestedId (profiles: Map<string, EffectiveProfile>) path = readTaskWith root requestedId profiles path

// Nested task-root contents stay opaque so validation never follows user-controlled files or directories.
let private validateTaskDirectory (taskDirectory: string) : Result<unit, RuntimeError> =
    let comparison =
        if OperatingSystem.IsWindows() then
            StringComparison.OrdinalIgnoreCase
        else
            StringComparison.Ordinal

    let isDirectory (attributes: FileAttributes) = attributes.HasFlag FileAttributes.Directory

    let isAllowlistedEntry (entryPath: string) (entryName: string) (attributes: FileAttributes) : Result<bool, RuntimeError> =
        if isDirectory attributes then
            Ok(
                String.Equals(entryName, "docs", comparison)
                || String.Equals(entryName, "scripts", comparison)
                || String.Equals(entryName, "temp", comparison)
                || String.Equals(entryName, RepositoryLayout.clonesDirectory, comparison)
            )
        else
            match FileKind.isRegularFile entryPath with
            | Error error -> Error error
            | Ok isRegular -> Ok(isRegular && String.Equals(entryName, SidecarFileName, comparison))

    try
        if not (Directory.Exists taskDirectory) then
            Ok()
        else
            let entries = Directory.EnumerateFileSystemEntries taskDirectory |> Seq.toList

            let rec visit (remaining: string list) : Result<unit, RuntimeError> =
                match remaining with
                | [] -> Ok()
                | entry :: rest ->
                    let attributes = File.GetAttributes entry
                    let entryName = Path.GetFileName entry

                    if attributes.HasFlag FileAttributes.ReparsePoint then
                        Error(InvalidInput $"task directory must not contain a reparse point: {entry}")
                    else
                        match isAllowlistedEntry entry entryName attributes with
                        | Error error -> Error error
                        | Ok true -> visit rest
                        | Ok false -> Error(InvalidInput $"task directory contains unsupported entry: {entry}")

            visit entries
    with
    | :? IOException as error -> Error(PersistenceFailure $"could not inspect task directory: {error.Message}")
    | :? UnauthorizedAccessException as error -> Error(PersistenceFailure $"could not inspect task directory: {error.Message}")

let private withExistingSidecar root taskDirectory (path: string) (action: unit -> Async<Result<'a, RuntimeError>>) : Async<Result<'a, RuntimeError>> =
    // A missing task directory fails closed before any Windows handle is opened so
    // the not-found contract is identical on every platform.
    if not (Directory.Exists taskDirectory) then
        async { return Error(NotFound $"runtime sidecar does not exist: {path}") }
    else
        withLock path (fun () ->
            let withinDirectoryBoundary action =
                if OperatingSystem.IsWindows() then
                    withWindowsDirectoryBoundaries root taskDirectory false action
                else
                    action ()

            withinDirectoryBoundary (fun () -> async {
                match validateTaskDirectory taskDirectory with
                | Error error -> return Error error
                | Ok() ->
                    if not (File.Exists path) then
                        return Error(NotFound $"runtime sidecar does not exist: {path}")
                    else
                        let! result = action ()

                        if File.Exists path then
                            return result
                        else
                            return Error(NotFound $"runtime sidecar does not exist: {path}")
            }))

let private replacementRetryDelays = [| 25; 50; 100; 200 |]

// Win32 sharing violation, lock violation and unable-to-remove-replaced; other IOException values are not transient.
let private isTransientReplacementFailure (error: IOException) =
    OperatingSystem.IsWindows()
    && (error.HResult >>> 16) &&& 0xFFFF = 0x8007
    && (error.HResult &&& 0xFFFF = 32 || error.HResult &&& 0xFFFF = 33 || error.HResult &&& 0xFFFF = 1175)

// Runs inside the caller's per-file lock and keeps the staged temp across attempts; exhaustion rethrows the last error.
let rec private commitStaged (temporary: string) (path: string) (attempt: int) : Async<unit> = async {
    try
        if File.Exists path then
            File.Replace(temporary, path, null, true)
        else
            File.Move(temporary, path)
    with :? IOException as error when attempt <= replacementRetryDelays.Length && isTransientReplacementFailure error ->
        do! Async.Sleep replacementRetryDelays[attempt - 1]
        return! commitStaged temporary path (attempt + 1)
}

let private atomicWrite (path: string) (content: string) : Async<Result<unit, RuntimeError>> = async {
    let directory = Path.GetDirectoryName path
    let temporary = Path.Combine(directory, $".{Path.GetFileName path}.{Guid.NewGuid():N}.tmp")

    if PathSafety.isReparseLeaf path then
        return Error(PersistenceFailure $"runtime sidecar must not be a reparse point: {path}")
    else
        let cleanupTemporary () =
            try
                if File.Exists temporary then
                    File.Delete temporary
            with
            | :? IOException -> ()
            | :? UnauthorizedAccessException -> ()

        try
            try
                do!
                    awaitComplete (
                        task {
                            use stream =
                                new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough)

                            let bytes = Encoding.UTF8.GetBytes content
                            do! stream.WriteAsync(bytes, 0, bytes.Length)
                            // Durability needs a synchronous flush-to-disk; FlushAsync
                            // alone does not provide the Flush(true) guarantee.
                            stream.Flush true
                        }
                    )

                do! commitStaged temporary path 1

                return Ok()
            with
            | :? OperationCanceledException as error -> return raise error
            | :? IOException as error -> return Error(PersistenceFailure $"could not atomically persist runtime sidecar: {error.Message}")
            | :? UnauthorizedAccessException as error -> return Error(PersistenceFailure $"could not atomically persist runtime sidecar: {error.Message}")
        finally
            // Removes the staged temp on error or cancellation; no-op after
            // a committed move/replace, and cleanup never overwrites the error.
            cleanupTemporary ()
}

let private persist root requestedId path (expectedBytes: byte array option) (creation: bool) taskModel : Async<Result<unit, RuntimeError>> = async {
    try
        let! previous =
            if File.Exists path then
                async {
                    let! bytes = awaitOperational (File.ReadAllBytesAsync path)
                    if
                        expectedBytes
                        |> Option.exists (fun expected -> not (bytes.AsSpan().SequenceEqual(expected.AsSpan())))
                    then
                        return Error(InvalidTransition "task state changed before persistence")
                    else
                        return Ok(Some bytes)
                }
            else
                async {
                    if expectedBytes.IsSome then
                        return Error(InvalidTransition "task state disappeared before persistence")
                    else
                        return Ok None
                }

        match previous with
        | Error error -> return Error error
        | Ok None when not creation -> return Error(InvalidTransition "task state disappeared before continuation")
        | Ok(Some _) when creation -> return Error(InvalidInput "task already exists; creation cannot replace existing state")
        | Ok previous ->
            let nextDto = Dto.fromDomain taskModel

            if previous.IsNone && hasPersistedUserClaim nextDto then
                return Error(InvalidInput "new task cannot contain pre-existing User authority claims")
            else
                let priorValidation =
                    previous
                    |> Option.map (fun bytes -> Encoding.UTF8.GetString bytes |> parseTaskDto requestedId)
                    |> Option.defaultValue (Ok nextDto)

                match priorValidation with
                | Error error -> return Error error
                | Ok _ -> return! atomicWrite path (Dto.toJson nextDto)
    with
    | :? OperationCanceledException as error -> return raise error
    | :? IOException as error -> return Error(PersistenceFailure $"could not persist task state: {error.Message}")
    | :? UnauthorizedAccessException as error -> return Error(PersistenceFailure $"could not persist task state: {error.Message}")
}

// the caller may name an explicit active profile; an omitted profile
// falls back to general and an unknown id fails before any sidecar is written.
let createTaskWithProfile profilesDirectory root profileId request : Async<Result<TaskModel, RuntimeError>> = async {
    match sidecarPath root request.Id with
    | Error error -> return Error error
    | Ok(path, taskDirectory) ->
        let! profilesResult = resolveProfiles profilesDirectory root

        match profilesResult with
        | Error error -> return Error error
        | Ok profiles ->
            let requestedProfile = profileId |> Option.defaultValue GeneralProfileId

            match Map.tryFind requestedProfile profiles with
            | None -> return Error(InvalidInput $"unknown profile '{requestedProfile}'")
            | Some profile ->
                match Domain.create profile request with
                | Error error -> return Error error
                | Ok task ->
                    let createWithinBoundary action =
                        if OperatingSystem.IsWindows() then
                            withWindowsDirectoryBoundaries root taskDirectory true action
                        else
                            async {
                                try
                                    Directory.CreateDirectory taskDirectory |> ignore
                                    return! action ()
                                with
                                | :? OperationCanceledException as error -> return raise error
                                | :? IOException as error -> return Error(PersistenceFailure $"could not create runtime sidecar: {error.Message}")
                                | :? UnauthorizedAccessException as error ->
                                    return Error(PersistenceFailure $"could not create runtime sidecar: {error.Message}")
                                | :? ArgumentException as error -> return Error(PersistenceFailure $"could not create runtime sidecar: {error.Message}")
                                | :? NotSupportedException as error -> return Error(PersistenceFailure $"could not create runtime sidecar: {error.Message}")
                            }

                    let! outcome =
                        createWithinBoundary (fun () ->
                            withLock path (fun () -> async {
                                match validateTaskDirectory taskDirectory with
                                | Error error -> return Error error
                                | Ok() ->
                                    // Reject occupied task directories so create cannot bootstrap
                                    // alongside pre-existing supporting artifacts. An empty
                                    // directory remains reusable; a missing directory is created
                                    // on demand below.
                                    if File.Exists path then
                                        return Error(InvalidInput $"task directory contains runtime state '{SidecarFileName}': {path}")
                                    elif
                                        Directory.Exists taskDirectory
                                        && not (Seq.isEmpty (Directory.EnumerateFileSystemEntries taskDirectory))
                                    then
                                        return Error(InvalidInput $"task directory is already occupied: {taskDirectory}")
                                    else
                                        return! persist root request.Id path None true task
                            }))

                    match outcome with
                    | Ok() -> return Ok task
                    | Error error -> return Error error
}

let createTask profilesDirectory root request = createTaskWithProfile profilesDirectory root None request

let getTask root id : Async<Result<TaskModel, RuntimeError>> = async {
    match sidecarPath root id with
    | Error error -> return Error error
    | Ok(path, taskDirectory) -> return! withExistingSidecar root taskDirectory path (fun () -> loadTaskLenient root id path)
}

let private cleanPathComparison =
    if OperatingSystem.IsWindows() then
        StringComparison.OrdinalIgnoreCase
    else
        StringComparison.Ordinal

let private cleanEntryOptions =
    EnumerationOptions(RecurseSubdirectories = false, AttributesToSkip = enum<FileAttributes> 0, IgnoreInaccessible = false)

let private cleanAttributes (path: string) =
    let attributes = File.GetAttributes path
    let target =
        if attributes.HasFlag FileAttributes.Directory then
            DirectoryInfo(path) :> FileSystemInfo
        else
            FileInfo(path) :> FileSystemInfo
    if attributes.HasFlag FileAttributes.ReparsePoint || not (isNull target.LinkTarget) then
        raise (IOException $"link or reparse point is not allowed: {path}")
    attributes

let private cleanContained (root: string) (path: string) =
    let fullRoot = Path.GetFullPath root
    let fullPath = Path.GetFullPath path
    let prefix =
        fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        + string Path.DirectorySeparatorChar
    if not (fullPath.StartsWith(prefix, cleanPathComparison)) then
        raise (IOException $"path escapes task directory: {fullPath}")
    fullPath

// Deletes disposable content: a link is deleted as an entry and its target is never
// visited, and ReadOnly is cleared first because Git writes read-only object files.
let rec private cleanTree (root: string) (path: string) =
    let path = cleanContained root path
    let attributes = File.GetAttributes path
    let directory = attributes.HasFlag FileAttributes.Directory
    let info =
        if directory then
            DirectoryInfo(path) :> FileSystemInfo
        else
            FileInfo(path) :> FileSystemInfo
    let link = attributes.HasFlag FileAttributes.ReparsePoint || not (isNull info.LinkTarget)
    if not link && attributes.HasFlag FileAttributes.ReadOnly then
        File.SetAttributes(path, attributes &&& ~~~FileAttributes.ReadOnly)
    if directory then
        if not link then
            for entry in Directory.EnumerateFileSystemEntries(path, "*", cleanEntryOptions) do
                cleanTree root entry
        Directory.Delete(path, false)
    else
        File.Delete path

let private pathEntryExists (path: string) =
    try
        File.GetAttributes path |> ignore
        true
    with
    | :? FileNotFoundException -> false
    | :? DirectoryNotFoundException -> false

let internal cloneName (url: string) : Result<string, RuntimeError> =
    if String.IsNullOrWhiteSpace url then
        Error(codedTransition ChangesCodes.baselineRequired "repository URL is empty")
    else
        let segments = url.Split([| '/'; '\\'; ':' |])
        let segment = segments[segments.Length - 1]
        let name =
            if segment.EndsWith(".git", StringComparison.Ordinal) then
                segment.Substring(0, segment.Length - 4)
            else
                segment
        if
            String.IsNullOrWhiteSpace name
            || name = "."
            || name = ".."
            || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
        then
            Error(codedTransition ChangesCodes.baselineRequired "repository URL does not yield a valid directory name")
        else
            Ok name

let internal clonePath taskDirectory name = Path.Combine(taskDirectory, RepositoryLayout.clonesDirectory, name)
let internal taskClonePath root id name =
    sidecarPath root id |> Result.map (fun (_, directory) -> clonePath directory name)

// Adapter-side repository facts. Identify returns current identities of declared paths.
type internal PathObserver = {
    Identify: string list -> Async<Result<FileIdentity list, RuntimeError>>
    // Clones into the path on the branch and returns the base commit.
    Allocate: string -> ChangeBaselineRequest -> string -> Async<Result<string, RuntimeError>>
    ObserveChanges: string -> ChangeBaseline -> Async<Result<ChangeObservation, RuntimeError>>
    // Also stores the observed content as an immutable Git tree and returns its ref name.
    ObserveSnapshot: string -> ChangeBaseline -> Async<Result<ChangeObservation * string, RuntimeError>>
    // Checks that the snapshot tree (by object id) holds exactly the submitted identities.
    VerifySnapshot: string -> string -> FileIdentity list -> Async<Result<unit, RuntimeError>>
    InspectReview: string -> ReviewInspection -> Async<Result<string, RuntimeError>>
}

let internal getTaskWithChecklistStatus root id (observer: PathObserver option) : Async<Result<TaskModel * ChecklistRoundStatus list, RuntimeError>> = async {
    let! loaded = getTask root id
    match loaded with
    | Error error -> return Error error
    | Ok task ->
        let currentRounds = Domain.latestChecklistRounds task
        let paths =
            currentRounds
            |> List.collect (fun round -> round.Criteria |> List.collect _.Files)
            |> List.distinct
            |> ordinalSorted
        let filesResult =
            if paths.IsEmpty then
                async.Return(Ok None)
            else
                match observer with
                | None -> async.Return(Error Domain.observerRequired)
                | Some active -> active.Identify paths |> Async.map (Result.map Some)
        let! files = filesResult
        match files with
        | Error error -> return Error error
        | Ok files ->
            return
                Ok(
                    task,
                    currentRounds
                    |> List.choose (fun round -> Domain.checklistRoundStatus task files round.WorkItemId round.Mandate)
                )
}

type private BaselineStep =
    | Reuse of ChangeTracking
    | Mismatch
    | Clone of request: ChangeBaselineRequest * name: string

// The establish-change-baseline checks that need no Git call; preview stops here.
let private baselineStep (task: TaskModel) request : Result<BaselineStep, RuntimeError list> =
    match Domain.validateBaselineRequest task request with
    | Error error -> Error [ error ]
    | Ok normalized ->
        match Domain.existingBaseline task normalized with
        | Some(entry, true) -> Ok(Reuse entry)
        | Some(_, false) -> Ok Mismatch
        | None ->
            cloneName normalized.Repository
            |> Result.bind (fun name ->
                match Domain.newRepositoryError task name with
                | Some error -> Error error
                | None -> Ok(Clone(normalized, name)))
            |> Result.mapError List.singleton

// Freshness-dependent commands observe before and after decide so an edit racing
// the decision cannot be certified; a missing observer is an error, never a skip.
let private decideWithObservation
    profiles
    taskDirectory
    (task: TaskModel)
    command
    (observer: PathObserver option)
    : Async<Result<TaskCommand list, RuntimeError list>> =
    let now = DateTimeOffset.UtcNow
    let decide observed = Domain.decideObserved profiles now observed task command

    let lifted (source: Async<Result<'a, RuntimeError>>) = async {
        let! outcome = source
        return Result.mapError List.singleton outcome
    }

    let withObserver (observe: PathObserver -> Async<Result<'a, RuntimeError list>>) =
        match observer with
        | Some active -> observe active
        | None -> async { return Error [ Domain.observerRequired ] }

    let decideWithFiles files = async { return decide { Domain.unobserved with Files = files } }

    let paths = Domain.checklistPathsNeeded task command

    let changesStale =
        codedTransition ChangesCodes.stale "the repository changed while the command ran; list the changes again and retry"

    let withChangesObserver (observe: PathObserver -> Async<Result<'a, RuntimeError list>>) =
        match observer with
        | Some active -> observe active
        | None -> async { return Error [ Domain.changesObserverRequired ] }

    match command with
    | _ when (Domain.suspensionRefusal task command).IsSome -> async { return Error [ (Domain.suspensionRefusal task command).Value ] }
    | EstablishChangeBaseline request ->
        match baselineStep task request with
        | Error errors -> async { return Error errors }
        | Ok Mismatch -> async { return decide Domain.unobserved }
        | Ok(Reuse entry) ->
            let path = clonePath taskDirectory entry.Name
            if Directory.Exists path then
                async { return decide Domain.unobserved }
            else
                async { return Error [ codedTransition ChangesCodes.baselineRequired $"repository clone is missing: {path}" ] }
        | Ok(Clone(normalized, name)) ->
            withChangesObserver (fun active -> asyncResult {
                let path = clonePath taskDirectory name
                // A link at the clone parent would redirect allocation and cleanup outside the task.
                // An entry without an assignment is left over from an interrupted allocation.
                let cleanup =
                    try
                        let parent = Path.GetDirectoryName path
                        if pathEntryExists parent then
                            cleanAttributes parent |> ignore
                        if pathEntryExists path then
                            cleanTree parent path
                        Ok()
                    with
                    | :? IOException as error -> Error(codedTransition ChangesCodes.baselineRequired $"cannot remove clone {path}: {error.Message}")
                    | :? UnauthorizedAccessException as error ->
                        Error(codedTransition ChangesCodes.baselineRequired $"cannot remove clone {path}: {error.Message}")
                do! cleanup |> Result.mapError List.singleton
                let branch = "task/" + task.Id.ToLowerInvariant()
                let! baseCommit = lifted (active.Allocate path normalized branch)
                let allocation: ChangeTracking = {
                    Name = name
                    Url = normalized.Repository
                    Branch = branch
                    Baseline = ({ Base = baseCommit; BaseBranch = normalized.BaseBranch }: ChangeBaseline)
                    Reviewed = []
                }
                return! decide { Domain.unobserved with Allocation = Some allocation }
            })
    | RecordReview submission when
        isTaskOpen task
        && (task.ChangeTracking |> List.exists (fun entry -> entry.Name = submission.Repository))
        ->
        let tracking = task.ChangeTracking |> List.find (fun entry -> entry.Name = submission.Repository)
        let path = clonePath taskDirectory tracking.Name

        // Only the submitted paths must hold still; unrelated edits do not invalidate the call.
        let relevant (observation: ChangeObservation) =
            let byPath = observation.Changes |> List.map (fun change -> change.Identity.Path, change) |> Map.ofList
            submission.Items |> List.map (fun item -> Map.tryFind item.Path byPath)

        withChangesObserver (fun active -> asyncResult {
            let! snapshotTree = ReviewSnapshot.treeIdOf submission.Snapshot |> Result.mapError List.singleton
            let! before = lifted (active.ObserveChanges path tracking.Baseline)
            let! events = async { return decide { Domain.unobserved with Changes = Some(Map.ofList [ tracking.Name, before ]) } }

            if not events.IsEmpty then
                do! lifted (active.VerifySnapshot path snapshotTree submission.Items)

            let! after = lifted (active.ObserveChanges path tracking.Baseline)

            if relevant after <> relevant before then
                return! Error [ changesStale ]
            else
                return events
        })
    | _ when not task.ChangeTracking.IsEmpty && not (Domain.completionReviewScopes task command).IsEmpty ->
        withChangesObserver (fun active -> asyncResult {
            let observeAll () = async {
                let rec loop (entries: ChangeTracking list) observations = async {
                    match entries with
                    | [] -> return Ok(Map.ofList observations)
                    | tracking :: rest ->
                        match! active.ObserveChanges (clonePath taskDirectory tracking.Name) tracking.Baseline with
                        | Error error -> return Error [ error ]
                        | Ok value -> return! loop rest ((tracking.Name, value) :: observations)
                }
                return! loop task.ChangeTracking []
            }
            let! beforeChanges = observeAll ()
            let! beforeFiles =
                if paths.IsEmpty then
                    async { return Ok None }
                else
                    lifted (active.Identify paths) |> Async.map (Result.map Some)
            let! events = async { return decide { Domain.unobserved with Changes = Some beforeChanges; Files = beforeFiles } }
            let! afterFiles =
                if paths.IsEmpty then
                    async { return Ok None }
                else
                    lifted (active.Identify paths) |> Async.map (Result.map Some)
            let! afterChanges = observeAll ()
            if afterChanges <> beforeChanges then
                return! Error [ changesStale ]
            elif afterFiles <> beforeFiles then
                return!
                    Error [
                        codedTransition ChecklistCodes.stale "a declared checklist file changed while the command ran; retry"
                    ]
            else
                return events
        })
    | _ when paths.IsEmpty -> decideWithFiles None
    | _ ->
        withObserver (fun active -> asyncResult {
            let! before = lifted (active.Identify paths)
            let! events = decideWithFiles (Some before)
            let! after = lifted (active.Identify paths)

            if after <> before then
                return!
                    Error [
                        codedTransition ChecklistCodes.stale "a declared checklist file changed while the command ran; retry"
                    ]
            else
                return events
        })

// The structured authority remediation passes through unchanged instead of being flattened into a
// text-only InvalidInput, and a suspension refusal keeps its transition code; every other error list
// keeps its flattened envelope.
let private decisionFailure (errors: RuntimeError list) : RuntimeError =
    match
        errors
        |> List.tryPick (fun error ->
            match error with
            | AuthorityDenied _ -> Some error
            | InvalidTransition message when message.StartsWith(SuspensionRefusalPrefix, StringComparison.Ordinal) -> Some error
            | _ -> None)
    with
    | Some authorityError -> authorityError
    | None -> InvalidInput(errors |> List.map errorMessage |> String.concat "; ")

let private applyCore profilesDirectory root id expectedRevision command (observer: PathObserver option) : Async<Result<TaskModel, RuntimeError>> = async {
    match sidecarPath root id with
    | Error error -> return Error error
    | Ok(path, taskDirectory) ->
        let! profilesResult = resolveProfiles profilesDirectory root

        match profilesResult with
        | Error error -> return Error error
        | Ok profiles ->
            return!
                withExistingSidecar root taskDirectory path (fun () -> async {
                    let! taskResult = readTaskWithSnapshot root id profiles path

                    match taskResult with
                    | Error error -> return Error error
                    | Ok(task, originalBytes) ->
                        if task.StateRevision <> expectedRevision then
                            return Error(Conflict(expectedRevision, task.StateRevision))
                        else
                            match! decideWithObservation profiles taskDirectory task command observer with
                            | Error errors -> return Error(decisionFailure errors)
                            | Ok [] -> return Ok task
                            | Ok events ->
                                let next = evolve task events
                                let next = { next with StateRevision = task.StateRevision + 1 }
                                let! persisted = persist root id path (Some originalBytes) false next

                                match persisted with
                                | Error error -> return Error error
                                | Ok() -> return Ok next
                })
}

// Ordinary CLI/model apply boundary. Invocation is Coordinator-only: there is no
// authority parameter, receipt factory, or User ingress, so User-required
// operations fail closed inside decide without a signed-attestation bridge.
let applyTask profilesDirectory root id expectedRevision command : Async<Result<TaskModel, RuntimeError>> =
    applyCore profilesDirectory root id expectedRevision command None

let internal applyObservedTask profilesDirectory root id expectedRevision command (observer: PathObserver) =
    applyCore profilesDirectory root id expectedRevision command (Some observer)

// Await confirmation outside the task lock so user interaction cannot hold synchronization resources.
let internal applyTrustedTask
    profilesDirectory
    root
    id
    expectedRevision
    command
    (confirm: TrustedConfirmationCallback)
    : Async<Result<TaskModel, RuntimeError>> =
    if isNull (box confirm) then
        async { return Error(InvalidInput "trusted confirmation callback is required") }
    else
        async {
            match sidecarPath root id with
            | Error error -> return Error error
            | Ok(path, taskDirectory) ->
                let! prepared =
                    withExistingSidecar root taskDirectory path (fun () -> async {
                        let! profilesResult = resolveProfiles profilesDirectory root

                        match profilesResult with
                        | Error error -> return Error error
                        | Ok profiles ->
                            let! rawBytes = awaitOperational (File.ReadAllBytesAsync path)
                            let taskResult =
                                Encoding.UTF8.GetString rawBytes
                                |> parseTaskDto id
                                |> Result.bind (Domain.fromStoredDto profiles false)

                            match taskResult with
                            | Error error -> return Error error
                            | Ok task when task.Id <> id -> return Error(InvalidInput "runtime task identity does not match requested task")
                            | Ok task when task.StateRevision <> expectedRevision -> return Error(Conflict(expectedRevision, task.StateRevision))
                            | Ok task ->
                                match preparedTrustedDecision profiles task command with
                                | Error error -> return Error error
                                | Ok request -> return Ok(profiles, task, request, rawBytes)
                    })

                match prepared with
                | Error error -> return Error error
                | Ok(profiles, task, request, originalBytes) ->
                    // Confirmation runs after these resources are released to avoid holding them during user interaction.
                    let! confirmation = confirm request

                    match confirmation with
                    | Error error -> return Error error
                    | Ok None -> return Error(InvalidTransition "trusted User confirmation was rejected or cancelled")
                    | Ok(Some confirmationRef) when
                        String.IsNullOrWhiteSpace confirmationRef
                        || confirmationRef.Length > 256
                        || confirmationRef.Contains '\r'
                        || confirmationRef.Contains '\n'
                        || confirmationRef <> confirmationRef.Trim()
                        ->
                        return Error(InvalidInput "trusted confirmation reference is malformed")
                    | Ok(Some confirmationRef) ->
                        return!
                            withExistingSidecar root taskDirectory path (fun () -> async {
                                let! currentProfilesResult = resolveProfiles profilesDirectory root

                                match currentProfilesResult with
                                | Error error -> return Error error
                                | Ok currentProfiles when currentProfiles <> profiles ->
                                    return Error(InvalidTransition "effective profile context changed during trusted confirmation")
                                | Ok currentProfiles ->
                                    let! currentBytes = awaitOperational (File.ReadAllBytesAsync path)

                                    if not (currentBytes.AsSpan().SequenceEqual(originalBytes.AsSpan())) then
                                        return Error(InvalidTransition "task state changed during trusted confirmation")
                                    else
                                        let taskResult =
                                            Encoding.UTF8.GetString currentBytes
                                            |> parseTaskDto id
                                            |> Result.bind (Domain.fromStoredDto currentProfiles false)

                                        match taskResult with
                                        | Error error -> return Error error
                                        | Ok current when
                                            current.Id <> task.Id
                                            || current.StateRevision <> expectedRevision
                                            || current.StateRevision <> task.StateRevision
                                            ->
                                            return Error(Conflict(expectedRevision, current.StateRevision))
                                        | Ok current ->
                                            match bindTrustedDecisionRequest request current command confirmationRef with
                                            | None -> return Error(InvalidTransition "trusted confirmation no longer matches task, revision, and command")
                                            | Some context ->
                                                match decideTrustedAt currentProfiles DateTimeOffset.UtcNow context current command with
                                                | Error errors -> return Error(InvalidInput(errors |> List.map errorMessage |> String.concat "; "))
                                                | Ok [] -> return Ok current
                                                | Ok events ->
                                                    let next = evolve current events
                                                    let next = { next with StateRevision = current.StateRevision + 1 }
                                                    let! persisted = persist root id path (Some originalBytes) false next

                                                    match persisted with
                                                    | Error error -> return Error error
                                                    | Ok() -> return Ok next
                            })
        }

type internal PreviewClassification =
    | OrdinaryCommand
    | UserAuthorityRequired of TrustedDecisionRequest

// Read-only: classifies the command exactly as task_apply would reach it, without prompting, deciding for effect or persisting.
let internal classifyTask profilesDirectory root id expectedRevision command (observer: PathObserver) : Async<Result<PreviewClassification, RuntimeError>> =
    async {
        match sidecarPath root id with
        | Error error -> return Error error
        | Ok(path, taskDirectory) ->
            let! profilesResult = resolveProfiles profilesDirectory root

            match profilesResult with
            | Error error -> return Error error
            | Ok profiles ->
                return!
                    withExistingSidecar root taskDirectory path (fun () -> async {
                        let! taskResult = readTaskWithSnapshot root id profiles path

                        match taskResult with
                        | Error error -> return Error error
                        | Ok(task, _) when task.Id <> id -> return Error(InvalidInput "runtime task identity does not match requested task")
                        | Ok(task, _) when task.StateRevision <> expectedRevision -> return Error(Conflict(expectedRevision, task.StateRevision))
                        | Ok(task, _) ->
                            let! decision =
                                match command with
                                | _ when (Domain.suspensionRefusal task command).IsSome -> async {
                                    return Error [ (Domain.suspensionRefusal task command).Value ]
                                  }
                                | EstablishChangeBaseline request -> async {
                                    return
                                        match baselineStep task request with
                                        | Error errors -> Error errors
                                        | Ok(Clone _) -> Ok []
                                        | Ok _ -> Domain.decideObserved profiles DateTimeOffset.UtcNow Domain.unobserved task command
                                  }
                                | _ -> decideWithObservation profiles taskDirectory task command (Some observer)
                            match decision with
                            | Ok _ -> return Ok OrdinaryCommand
                            | Error errors ->
                                match decisionFailure errors with
                                | denial when isUserAuthorityDenial denial ->
                                    return preparedTrustedDecision profiles task command |> Result.map UserAuthorityRequired
                                | failure -> return Error failure
                    })
    }

let validateTask profilesDirectory root id : Async<Result<TaskModel, RuntimeError>> = async {
    match sidecarPath root id with
    | Error error -> return Error error
    | Ok(path, taskDirectory) ->
        let! profilesResult = resolveProfiles profilesDirectory root

        match profilesResult with
        | Error error -> return Error error
        | Ok profiles ->
            let! taskResult =
                withExistingSidecar root taskDirectory path (fun () -> loadTaskWith root id profiles path)

            match taskResult with
            | Error error -> return Error error
            | Ok task ->
                // validation is read-only but truthful. getTask stays
                // lenient; validate fails explicitly when the recorded profile
                // is missing or drifted, or when the persisted contract no
                // longer matches its recorded fingerprint.
                match Domain.validationFindings profiles task with
                | [] -> return Ok task
                | findings -> return Error(InvalidTransition(findings |> String.concat "; "))
}

let private projectionNode<'T> (value: 'T) : JsonNode = JsonValue.Create<'T>(value) :> JsonNode

let private suspensionNode (suspension: Suspension) : JsonNode =
    let node = JsonObject()
    node["reportId"] <- projectionNode suspension.ReportId
    node["reason"] <- projectionNode suspension.Reason
    node["suspendedAt"] <- projectionNode (suspension.SuspendedAt.ToString("O"))
    node

let private statusProjection (task: TaskModel) =
    let items = Domain.flattenItems task.WorkItems
    let counts = JsonObject()

    [ "pending"; "active"; "waiting"; "blocked"; "done"; "skipped" ]
    |> List.iter (fun state -> counts[state] <- projectionNode (items |> List.filter (fun item -> Domain.stateName item.State = state) |> List.length))

    let result = JsonObject()
    result["validation"] <- projectionNode "notChecked"
    result["taskId"] <- projectionNode task.Id
    result["stateRevision"] <- projectionNode task.StateRevision
    result["contractRevision"] <- projectionNode task.ContractRevision
    result["kind"] <- projectionNode (kindToString task.Kind)
    result["profile"] <- projectionNode task.Profile
    result["workItemProgress"] <- counts
    task.Suspension |> Option.iter (fun suspension -> result["suspension"] <- suspensionNode suspension)
    result

let private projectionBlocker (kind: string) (id: string option) (state: string option) (ancestorId: string option) =
    let blocker = JsonObject()
    blocker["type"] <- projectionNode kind
    match id with
    | Some value -> blocker["id"] <- projectionNode value
    | None -> ()
    match state with
    | Some value -> blocker["state"] <- projectionNode value
    | None -> ()
    match ancestorId with
    | Some value -> blocker["ancestorId"] <- projectionNode value
    | None -> ()
    blocker

let private readyProjection (task: TaskModel) (offset: int) (limit: int) =
    let pendingItems =
        Domain.flattenItems task.WorkItems |> List.filter (fun item -> item.State = PendingWork)
    let total = pendingItems.Length
    let selectedItems =
        if offset >= total then
            []
        else
            pendingItems |> List.skip offset |> List.truncate limit

    let selected =
        selectedItems
        |> List.map (fun item ->
            let blockers = JsonArray()
            let add kind id state ancestorId = blockers.Add(projectionBlocker kind id state ancestorId)

            if not (isTaskOpen task) then
                add "lifecycle" None (Some(lifecycleName task)) None
            let startability = Domain.canStartWorkItem task item.Id
            let startable =
                match startability with
                | Ok() -> true
                | Error _ -> false

            match startability with
            | Ok() -> ()
            | Error _ ->
                match Domain.readiness task item with
                | NotReady reasons ->
                    reasons
                    |> List.iter (function
                        | PlanApprovalRequired -> add "planApprovalRequired" None None None
                        | UnmetDependency id -> add "dependency" (Some id) None None
                        | UnmetGuard id -> add "guard" (Some id) None None
                        | OpenQuestion id -> add "question" (Some id) None None
                        | TaskSuspended id -> add "suspension" (Some id) None None
                        | WorkItemNotPending -> ())
                | Ready -> ()

                Domain.ancestorItems item.Id task.WorkItems
                |> List.iter (fun ancestor ->
                    if not (Domain.ancestorIsActive ancestor) then
                        add "ancestorState" (Some ancestor.Id) (Some(Domain.stateName ancestor.State)) None
                    if Domain.questionBlocksWorkItem task ancestor.Id then
                        Domain.openQuestionsForWorkItem task ancestor.Id
                        |> List.iter (fun question -> add "ancestorQuestion" (Some question.Id) None (Some ancestor.Id)))

                if blockers.Count = 0 then
                    add "denial" None None None

            let visible = blockers |> Seq.truncate 20 |> Seq.map (fun node -> node.DeepClone()) |> Seq.toArray
            let itemResult = JsonObject()
            itemResult["workItemId"] <- projectionNode item.Id
            itemResult["startable"] <- projectionNode startable
            itemResult["blockers"] <- JsonArray(visible)
            itemResult["blockersTotal"] <- projectionNode blockers.Count
            itemResult["blockersTruncated"] <- projectionNode (blockers.Count > visible.Length)
            itemResult)

    let pending = JsonArray(selected |> List.map (fun item -> item :> JsonNode) |> List.toArray)
    let result = JsonObject()
    result["validation"] <- projectionNode "valid"
    result["taskId"] <- projectionNode task.Id
    result["stateRevision"] <- projectionNode task.StateRevision
    result["contractRevision"] <- projectionNode task.ContractRevision
    task.Suspension |> Option.iter (fun suspension -> result["suspension"] <- suspensionNode suspension)
    result["pending"] <- pending
    result["total"] <- projectionNode total
    result["offset"] <- projectionNode offset
    result["limit"] <- projectionNode limit
    result["nextOffset"] <-
        if selected.Length > 0 && selected.Length < total - offset then
            projectionNode (offset + selected.Length)
        else
            null
    result

let projectTask profilesDirectory root id ready offset limit : Async<Result<JsonNode, RuntimeError>> = async {
    if offset < 0 then
        return Error(InvalidInput "offset must be non-negative")
    elif limit < 1 || limit > 100 then
        return Error(InvalidInput "limit must be between 1 and 100")
    else if ready then
        let! loaded = validateTask profilesDirectory root id
        return loaded |> Result.map (fun task -> readyProjection task offset limit :> JsonNode)
    else
        match sidecarPath root id with
        | Error error -> return Error error
        | Ok(path, taskDirectory) ->
            let! loaded = withExistingSidecar root taskDirectory path (fun () -> loadTaskLenient root id path)
            match loaded with
            | Error error -> return Error error
            | Ok task -> return Ok(statusProjection task :> JsonNode)
}

let private jsonStrings (values: string list) =
    JsonArray(values |> List.map (fun value -> projectionNode value) |> List.toArray) :> JsonNode

let private jsonObject (members: (string * JsonNode) list) =
    let node = JsonObject()
    members |> List.iter (fun (name, value) -> node[name] <- value)
    node :> JsonNode

let private nullableString (value: string option) : JsonNode =
    match value with
    | Some text -> projectionNode text
    | None -> null

let private changeRelations (change: ObservedChange) = [
    if change.Committed then
        "committed"
    if change.Staged then
        "staged"
    if change.Unstaged then
        "unstaged"
]

let private changeCounts (summary: Domain.ChangeSummary) =
    let entries = summary.Entries
    let count predicate = entries |> List.filter predicate |> List.length
    count (fun entry -> entry.Review = Domain.ReviewNew),
    count (fun entry -> entry.Review = Domain.ReviewStale),
    summary.Removed.Length,
    count (fun entry -> entry.Divergent),
    count (fun entry -> entry.Review = Domain.ReviewCurrent)

let internal reviewScopes (task: TaskModel) commandScope =
    commandScope :: Domain.reviewScopeKinds task.Guards
    |> List.distinct
    |> List.sortWith (fun left right -> StringComparer.Ordinal.Compare(evidenceKindToString left, evidenceKindToString right))

let private reviewCountMembers (summary: Domain.ChangeSummary) =
    let newCount, changed, removed, divergent, reviewed = changeCounts summary
    [
        "total", projectionNode summary.Entries.Length
        "reviewed", projectionNode reviewed
        "new", projectionNode newCount
        "changed", projectionNode changed
        "removed", projectionNode removed
        "remaining", projectionNode (summary.Entries |> List.filter Domain.isRemaining |> List.length)
    ],
    divergent

let internal reviewCoverageProjection (tracking: ChangeTracking) scope observation =
    let counts, _ = reviewCountMembers (Domain.classifyChanges tracking scope observation)
    jsonObject counts

let internal reviewInventoryProjection (tracking: ChangeTracking) scopes observation =
    let items =
        scopes
        |> List.map (fun scope ->
            let summary = Domain.classifyChanges tracking scope observation
            let counts, _ = reviewCountMembers summary
            jsonObject (("scope", projectionNode (evidenceKindToString scope)) :: counts))
    jsonObject [
        "repository", projectionNode tracking.Name
        "scopes", JsonArray(items |> List.toArray) :> JsonNode
    ]

let private changesProjection
    (task: TaskModel)
    (path: string)
    (tracking: ChangeTracking)
    (scope: EvidenceKind)
    (summary: Domain.ChangeSummary)
    (snapshot: string)
    (viewAll: bool)
    (offset: int)
    (limit: int)
    : JsonNode =
    let entries = summary.Entries

    let reviewCounts, divergent = reviewCountMembers summary

    let counts =
        jsonObject (
            reviewCounts
            @ [ "divergent", projectionNode divergent; "excluded", projectionNode summary.Excluded.Length ]
        )

    let itemNode (entry: Domain.ClassifiedChange) =
        jsonObject [
            "path", projectionNode entry.Change.Identity.Path
            "contentId", projectionNode entry.Change.Identity.ContentId
            "indexId", projectionNode entry.Change.IndexId
            "reviewBase", projectionNode (Domain.reviewBase tracking scope entry.Change.Identity.Path)
            "state", projectionNode (Domain.reviewStateName entry.Review)
            "divergent", projectionNode entry.Divergent
            "changes", jsonStrings (changeRelations entry.Change)
        ]

    let removedNode (path: string) = jsonObject [ "path", projectionNode path; "state", projectionNode "removed" ]

    // The remaining view omits reviewed paths without divergence and removed records.
    let sequence =
        (entries |> List.filter (fun entry -> viewAll || Domain.isRemaining entry) |> List.map itemNode)
        @ (if viewAll then summary.Removed |> List.map removedNode else [])

    let total = sequence.Length
    let page =
        if offset >= total then
            []
        else
            sequence |> List.skip offset |> List.truncate limit
    let baseline = tracking.Baseline

    let baselineNode =
        jsonObject [ "base", projectionNode baseline.Base; "baseBranch", nullableString baseline.BaseBranch ]

    let nextOffset: JsonNode =
        if page.Length > 0 && offset + page.Length < total then
            projectionNode (offset + page.Length)
        else
            null

    jsonObject [
        "taskId", projectionNode task.Id
        "stateRevision", projectionNode task.StateRevision
        "scope", projectionNode (evidenceKindToString scope)
        "view", projectionNode (if viewAll then "all" else "remaining")
        "repository",
        jsonObject [
            "name", projectionNode tracking.Name
            "url", projectionNode tracking.Url
            "branch", projectionNode tracking.Branch
            "path", projectionNode path
        ]
        "baseline", baselineNode
        "snapshot", projectionNode snapshot
        "counts", counts
        "inventoryFingerprint", projectionNode summary.Fingerprint
        "excluded", jsonStrings (summary.Excluded |> List.truncate 50)
        "items", (JsonArray(page |> List.toArray) :> JsonNode)
        "total", projectionNode total
        "offset", projectionNode offset
        "limit", projectionNode limit
        "nextOffset", nextOffset
    ]

// Read-only for task state: the task is read under its lock, then Git is observed outside it, so the result is a
// point-in-time view; consumers restart at offset 0 when the fingerprint or revision changes. The observation
// also stores the viewed content as an immutable Git tree in the assigned clone.
let internal projectChanges
    root
    id
    (repositoryName: string)
    (scopeText: string)
    (viewAll: bool)
    (offset: int)
    (limit: int)
    (observer: PathObserver)
    : Async<Result<JsonNode, RuntimeError>> = async {
    if offset < 0 then
        return Error(InvalidInput "offset must be non-negative")
    elif limit < 1 || limit > ChangesRules.maxPageLimit then
        return Error(InvalidInput $"limit must be between 1 and {ChangesRules.maxPageLimit}")
    else
        match parseEvidenceKind scopeText with
        | Error error -> return Error error
        | Ok scope ->
            let! loaded = getTask root id

            match loaded with
            | Error error -> return Error error
            | Ok task ->
                match task.ChangeTracking |> List.tryFind (fun entry -> entry.Name = repositoryName), sidecarPath root id with
                | None, _ -> return Error(codedTransition ChangesCodes.baselineRequired $"no change baseline exists for repository '{repositoryName}'")
                | _, Error error -> return Error error
                | Some tracking, Ok(_, taskDirectory) ->
                    let path = clonePath taskDirectory tracking.Name
                    let! observed = observer.ObserveSnapshot path tracking.Baseline

                    match observed with
                    | Error error -> return Error error
                    | Ok(observation, snapshot) ->
                        let summary = Domain.classifyChanges tracking scope observation
                        return Ok(changesProjection task path tracking scope summary snapshot viewAll offset limit)
}

let internal projectInspect root (request: ReviewInspectionRequest) (observer: PathObserver) : Async<Result<JsonNode, RuntimeError>> = async {
    match parseEvidenceKind request.Scope with
    | Error error -> return Error error
    | Ok scope ->
        let path = request.Path
        if
            String.IsNullOrEmpty path
            || path.Length > 4096
            || not (ChangePaths.safe path)
            || ChangePaths.runtimeState path
            || ChangePaths.secretLike path
        then
            return Error(codedInput ChangesCodes.invalid "path is invalid")
        elif isNull request.ContentId || not (Domain.validContentId request.ContentId) then
            return Error(codedInput ChangesCodes.invalid "contentId is invalid")
        else
            match ReviewSnapshot.treeIdOf request.Snapshot with
            | Error error -> return Error error
            | Ok treeId ->
                let! loaded = getTask root request.TaskId
                match loaded with
                | Error error -> return Error error
                | Ok task ->
                    match task.ChangeTracking |> List.tryFind (fun entry -> entry.Name = request.Repository), sidecarPath root request.TaskId with
                    | None, _ -> return Error(codedTransition ChangesCodes.baselineRequired $"no change baseline exists for repository '{request.Repository}'")
                    | _, Error error -> return Error error
                    | Some tracking, Ok(_, taskDirectory) ->
                        let baseRef = Domain.reviewBase tracking scope path
                        if request.ReviewBase <> baseRef then
                            return Error(codedTransition ChangesCodes.stale "reviewBase is stale; list the changes again")
                        else
                            let inspection: ReviewInspection = {
                                Repository = tracking.Name
                                ReviewScope = scope
                                SnapshotTree = treeId
                                Path = path
                                ReviewBase = baseRef
                                ContentId = request.ContentId
                            }
                            let! inspected = observer.InspectReview (clonePath taskDirectory tracking.Name) inspection
                            match inspected with
                            | Error error -> return Error error
                            | Ok patch ->
                                return
                                    Ok(
                                        jsonObject [
                                            "taskId", projectionNode task.Id
                                            "repository", projectionNode tracking.Name
                                            "scope", projectionNode (evidenceKindToString scope)
                                            "snapshot", projectionNode request.Snapshot
                                            "path", projectionNode path
                                            "reviewBase", projectionNode baseRef
                                            "contentId", projectionNode request.ContentId
                                            "patch", projectionNode patch
                                        ]
                                    )
}

[<RequireQualifiedAccess>]
type CleanOperation =
    | Cleanup
    | Archive

type CleanResult = {
    TaskId: string
    Operation: CleanOperation
    StateRevision: int
    ArchivePath: string option
}

let rec private inspectCleanTree root path =
    let path = cleanContained root path
    let attributes = cleanAttributes path
    if attributes.HasFlag FileAttributes.Directory then
        for entry in Directory.EnumerateFileSystemEntries(path, "*", cleanEntryOptions) do
            inspectCleanTree root entry

let private temporaryDirectories = [ "temp"; RepositoryLayout.clonesDirectory ]

let private validateTaskRoot requireTemporaryAbsent (taskDirectory: string) =
    let allowed =
        [ SidecarFileName; RepositoryLayout.docsDirectory; RepositoryLayout.scriptsDirectory ]
        @ temporaryDirectories
    let entries = Directory.EnumerateFileSystemEntries(taskDirectory, "*", cleanEntryOptions) |> Seq.toList
    for entry in entries do
        let name = Path.GetFileName entry
        if not (allowed |> List.exists (fun expected -> String.Equals(expected, name, cleanPathComparison))) then
            raise (IOException $"unsupported task root entry: {name}")
        let attrs = cleanAttributes entry
        let runtime = String.Equals(name, SidecarFileName, cleanPathComparison)
        if runtime = attrs.HasFlag FileAttributes.Directory then
            raise (IOException $"task root entry has an unsupported type: {name}")
    if
        not (
            entries
            |> List.exists (fun path -> String.Equals(Path.GetFileName path, SidecarFileName, cleanPathComparison))
        )
    then
        raise (FileNotFoundException("task root is missing runtime.json"))
    if
        requireTemporaryAbsent
        && entries
           |> List.exists (fun path ->
               temporaryDirectories
               |> List.exists (fun name -> String.Equals(Path.GetFileName path, name, cleanPathComparison)))
    then
        raise (IOException "temporary directory remained after cleanup")

let private inspectDurableTask taskDirectory =
    for entry in Directory.EnumerateFileSystemEntries(taskDirectory, "*", cleanEntryOptions) do
        if
            not (
                temporaryDirectories
                |> List.exists (fun name -> String.Equals(Path.GetFileName entry, name, cleanPathComparison))
            )
        then
            inspectCleanTree taskDirectory entry

let private deleteTemporary taskDirectory =
    for name in temporaryDirectories do
        let temp = Path.Combine(taskDirectory, name)
        if Directory.Exists temp then
            cleanAttributes temp |> ignore
            for entry in Directory.EnumerateFileSystemEntries(temp, "*", cleanEntryOptions) do
                cleanTree temp entry
        elif File.Exists temp then
            cleanAttributes temp |> ignore
            raise (IOException "temporary entry is not a directory")

let cleanTask root requestedTaskId operation : Async<Result<CleanResult, RuntimeError>> = async {
    match sidecarPath root requestedTaskId with
    | Error error -> return Error error
    | Ok(sidecar, taskDirectory) ->
        return!
            withLock sidecar (fun () -> async {
                try
                    let taskResult =
                        try
                            let json = File.ReadAllText sidecar
                            parseTaskDto requestedTaskId json |> Result.bind (Domain.fromStoredDto Map.empty false)
                        with
                        | :? FileNotFoundException as error -> Error(NotFound error.Message)
                        | :? DirectoryNotFoundException as error -> Error(NotFound error.Message)
                        | :? IOException as error -> Error(PersistenceFailure error.Message)
                        | :? UnauthorizedAccessException as error -> Error(PersistenceFailure error.Message)
                    match taskResult with
                    | Error error -> return Error error
                    | Ok task when task.Id <> requestedTaskId -> return Error(InvalidInput "runtime task identity does not match requested task")
                    | Ok task ->
                        let eligible = not (isTaskOpen task)
                        if not eligible then
                            return Error(InvalidTransition "cleanup requires a complete task")
                        else
                            try
                                validateTaskRoot false taskDirectory
                                let archive = operation = CleanOperation.Archive
                                if archive then
                                    inspectDurableTask taskDirectory
                                let tasksDirectory = Path.GetDirectoryName taskDirectory
                                let archives = Path.Combine(tasksDirectory, ".archive")
                                let destination = Path.Combine(archives, requestedTaskId)
                                if archive then
                                    if pathEntryExists archives then
                                        let attrs = cleanAttributes archives
                                        if not (attrs.HasFlag FileAttributes.Directory) then
                                            raise (IOException ".archive path is not a directory")
                                    if pathEntryExists destination then
                                        raise (IOException "archive destination already exists")
                                if archive then
                                    Directory.CreateDirectory archives |> ignore
                                    cleanAttributes archives |> ignore
                                deleteTemporary taskDirectory
                                if not archive then
                                    return
                                        Ok {
                                            TaskId = task.Id
                                            Operation = operation
                                            StateRevision = task.StateRevision
                                            ArchivePath = None
                                        }
                                else
                                    for name in temporaryDirectories do
                                        let temp = Path.Combine(taskDirectory, name)
                                        if Directory.Exists temp then
                                            cleanAttributes temp |> ignore
                                            if Directory.EnumerateFileSystemEntries(temp, "*", cleanEntryOptions) |> Seq.isEmpty |> not then
                                                raise (IOException "temporary directory is not empty after cleanup")
                                            Directory.Delete(temp, false)
                                    validateTaskRoot true taskDirectory
                                    if pathEntryExists destination then
                                        raise (IOException "archive destination already exists")
                                    Directory.Move(taskDirectory, destination)
                                    return
                                        Ok {
                                            TaskId = task.Id
                                            Operation = operation
                                            StateRevision = task.StateRevision
                                            ArchivePath = Some destination
                                        }
                            with
                            | :? FileNotFoundException as error -> return Error(NotFound error.Message)
                            | :? DirectoryNotFoundException as error -> return Error(NotFound error.Message)
                            | :? IOException as error -> return Error(PersistenceFailure error.Message)
                            | :? UnauthorizedAccessException as error -> return Error(PersistenceFailure error.Message)
                with
                | :? IOException as error -> return Error(PersistenceFailure error.Message)
                | :? UnauthorizedAccessException as error -> return Error(PersistenceFailure error.Message)
            })
}

[<Literal>]
let BacklogFileName = "backlog.json"

type BacklogReport = {
    Id: string
    TaskId: string option
    Component: string
    Expected: string
    Observed: string
    Evidence: string list
    OccurredAt: DateTimeOffset
    Blocking: bool
    Workaround: string option
}

[<RequireQualifiedAccess>]
type BacklogClassification =
    | Systemic
    | IsolatedAgentMistake

[<RequireQualifiedAccess>]
type BacklogPriority =
    | Low
    | Medium
    | High
    | Critical

[<RequireQualifiedAccess>]
type ProposalAction =
    | Create
    | Update of workItemRef: string

type WorkItemProposal = { Action: ProposalAction; Title: string; Summary: string }

type BacklogReview = {
    Id: string
    ReportIds: string list
    DuplicateOf: string list
    RelatedReports: string list
    Classification: BacklogClassification
    RootCause: string
    CurrentlyRelevant: bool
    RelevanceFinding: string
    Evidence: string list
    Priority: BacklogPriority
    Dependencies: string list
    Proposals: WorkItemProposal list
    ReviewedAt: DateTimeOffset
}

type BacklogReportInput = {
    TaskId: string option
    Component: string
    Expected: string
    Observed: string
    Evidence: string list
    OccurredAt: string option
    Blocking: bool
    Workaround: string option
}

type ProposalInput = { Action: string; WorkItemRef: string option; Title: string; Summary: string }

type BacklogReviewInput = {
    ReportIds: string list
    DuplicateOf: string list
    RelatedReports: string list
    Classification: string
    RootCause: string
    CurrentlyRelevant: bool
    RelevanceFinding: string
    Evidence: string list
    Priority: string
    Dependencies: string list
    Proposals: ProposalInput list
}

type BacklogSuspension =
    | Suspended of stateRevision: int
    | AlreadySuspended of reportId: string
    | NotSuspended of reason: string * detail: string option

type BacklogReportResult = { Report: BacklogReport; TaskSuspension: BacklogSuspension }

type private BacklogDocument = { Reports: BacklogReport list; Reviews: BacklogReview list }

let private emptyBacklog = { Reports = []; Reviews = [] }

let private reportRefRegex = Regex("^R[0-9]+$", RegexOptions.CultureInvariant)

let private backlogTimestampFormats = [| "yyyy-MM-dd'T'HH:mm:ss'Z'"; "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'" |]

let private backlogTimestampText (value: DateTimeOffset) =
    value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", Globalization.CultureInfo.InvariantCulture)

let private parseBacklogTimestamp (name: string) (text: string) : Result<DateTimeOffset, RuntimeError> =
    let styles =
        Globalization.DateTimeStyles.AssumeUniversal ||| Globalization.DateTimeStyles.AdjustToUniversal

    match DateTimeOffset.TryParseExact(text, backlogTimestampFormats, Globalization.CultureInfo.InvariantCulture, styles) with
    | true, parsed -> Ok parsed
    | false, _ -> Error(InvalidInput $"{name} must be an ISO-8601 UTC timestamp ending in 'Z'")

let private backlogText name (limit: int) (value: string) =
    let text = if isNull value then "" else value.Trim()

    if text.Length = 0 then
        Error(InvalidInput $"{name} must not be empty")
    elif text.Length > limit then
        Error(InvalidInput $"{name} must be at most {limit} characters")
    else
        Ok text

let private backlogLine name (limit: int) value = nonEmpty name value |> Result.bind (backlogText name limit)

let private allDistinct (values: string list) = (Set.ofList values).Count = values.Length

let private backlogList name (minimum: int) (maximum: int) (distinct: bool) (validate: string -> Result<string, RuntimeError>) (values: string list) =
    if values.Length < minimum then
        Error(InvalidInput $"{name} requires at least {minimum} entries")
    elif values.Length > maximum then
        Error(InvalidInput $"{name} allows at most {maximum} entries")
    else
        values
        |> List.map validate
        |> collectResults
        |> Result.bind (fun valid ->
            if distinct && not (allDistinct valid) then
                Error(InvalidInput $"{name} entries must be distinct")
            else
                Ok valid)

let private classificationName classification =
    match classification with
    | BacklogClassification.Systemic -> "systemic"
    | BacklogClassification.IsolatedAgentMistake -> "isolatedAgentMistake"

let private parseClassification value =
    match value with
    | "systemic" -> Ok BacklogClassification.Systemic
    | "isolatedAgentMistake" -> Ok BacklogClassification.IsolatedAgentMistake
    | _ -> Error(InvalidInput "classification must be 'systemic' or 'isolatedAgentMistake'")

let private priorityName priority =
    match priority with
    | BacklogPriority.Low -> "low"
    | BacklogPriority.Medium -> "medium"
    | BacklogPriority.High -> "high"
    | BacklogPriority.Critical -> "critical"

let private parsePriority value =
    match value with
    | "low" -> Ok BacklogPriority.Low
    | "medium" -> Ok BacklogPriority.Medium
    | "high" -> Ok BacklogPriority.High
    | "critical" -> Ok BacklogPriority.Critical
    | _ -> Error(InvalidInput "priority must be 'low', 'medium', 'high' or 'critical'")

let private buildBacklogReport (id: string) (input: BacklogReportInput) (occurredAt: DateTimeOffset) : Result<BacklogReport, RuntimeError> = result {
    let! linked =
        match input.TaskId with
        | None -> Ok None
        | Some text -> taskId text |> Result.map Some
    let! componentName = backlogLine "component" 200 input.Component
    let! expected = backlogText "expected" 4000 input.Expected
    let! observed = backlogText "observed" 4000 input.Observed
    let! evidence = backlogList "evidence" 1 50 false (backlogText "evidence entry" 2000) input.Evidence
    let! workaround =
        match input.Workaround with
        | None -> Ok None
        | Some text -> backlogText "workaround" 4000 text |> Result.map Some
    return
        ({
            Id = id
            TaskId = linked
            Component = componentName
            Expected = expected
            Observed = observed
            Evidence = evidence
            OccurredAt = occurredAt
            Blocking = input.Blocking
            Workaround = workaround
        }
        : BacklogReport)
}

let private buildProposal (input: ProposalInput) : Result<WorkItemProposal, RuntimeError> = result {
    let! title = backlogLine "proposal title" 200 input.Title
    let! summary = backlogText "proposal summary" 2000 input.Summary
    let! action =
        match input.Action, input.WorkItemRef with
        | "create", None -> Ok ProposalAction.Create
        | "create", Some _ -> Error(InvalidInput "a create proposal cannot carry workItemRef")
        | "update", Some reference -> backlogLine "workItemRef" 200 reference |> Result.map ProposalAction.Update
        | "update", None -> Error(InvalidInput "an update proposal requires workItemRef")
        | _ -> Error(InvalidInput "proposal action must be 'create' or 'update'")
    return ({ Action = action; Title = title; Summary = summary }: WorkItemProposal)
}

let private buildBacklogReview
    (reports: BacklogReport list)
    (id: string)
    (input: BacklogReviewInput)
    (reviewedAt: DateTimeOffset)
    : Result<BacklogReview, RuntimeError> = result {
    let known = reports |> List.map (fun (report: BacklogReport) -> report.Id) |> Set.ofList

    let reportRefs name minimum values =
        let validate value =
            validateId name reportRefRegex value
            |> Result.bind (fun valid ->
                if known.Contains valid then
                    Ok valid
                else
                    Error(InvalidInput $"{name} references unknown report '{valid}'"))

        backlogList name minimum 100 true validate values

    let! reportIds = reportRefs "reportIds" 1 input.ReportIds
    let! duplicateOf = reportRefs "duplicateOf" 0 input.DuplicateOf
    let! related = reportRefs "relatedReportIds" 0 input.RelatedReports
    let groups = [ Set.ofList reportIds; Set.ofList duplicateOf; Set.ofList related ]

    if List.sumBy Set.count groups <> (Set.unionMany groups).Count then
        return! Error(InvalidInput "reportIds, duplicateOf and relatedReportIds must not share a report")

    let! classification = parseClassification input.Classification
    let! rootCause = backlogText "rootCause" 2000 input.RootCause
    let! finding = backlogText "relevanceFinding" 2000 input.RelevanceFinding
    let! evidence = backlogList "evidence" 1 50 false (backlogText "evidence entry" 2000) input.Evidence
    let! priority = parsePriority input.Priority
    let! dependencies =
        backlogList "dependencies" 0 50 true (backlogLine "dependency" 200) input.Dependencies
    if input.Proposals.Length > 20 then
        return! Error(InvalidInput "proposals allows at most 20 entries")
    let! proposals = input.Proposals |> List.map buildProposal |> collectResults
    return
        ({
            Id = id
            ReportIds = reportIds
            DuplicateOf = duplicateOf
            RelatedReports = related
            Classification = classification
            RootCause = rootCause
            CurrentlyRelevant = input.CurrentlyRelevant
            RelevanceFinding = finding
            Evidence = evidence
            Priority = priority
            Dependencies = dependencies
            Proposals = proposals
            ReviewedAt = reviewedAt
        }
        : BacklogReview)
}

let backlogReportNode (report: BacklogReport) : JsonNode =
    let node = JsonObject()
    node["id"] <- projectionNode report.Id
    report.TaskId |> Option.iter (fun id -> node["taskId"] <- projectionNode id)
    node["component"] <- projectionNode report.Component
    node["expected"] <- projectionNode report.Expected
    node["observed"] <- projectionNode report.Observed
    node["evidence"] <- jsonStrings report.Evidence
    node["occurredAt"] <- projectionNode (backlogTimestampText report.OccurredAt)
    node["blocking"] <- projectionNode report.Blocking
    report.Workaround |> Option.iter (fun text -> node["workaround"] <- projectionNode text)
    node :> JsonNode

let private proposalNode (proposal: WorkItemProposal) : JsonNode =
    let node = JsonObject()

    match proposal.Action with
    | ProposalAction.Create -> node["action"] <- projectionNode "create"
    | ProposalAction.Update reference ->
        node["action"] <- projectionNode "update"
        node["workItemRef"] <- projectionNode reference

    node["title"] <- projectionNode proposal.Title
    node["summary"] <- projectionNode proposal.Summary
    node :> JsonNode

let backlogReviewNode (review: BacklogReview) : JsonNode =
    let node = JsonObject()
    node["id"] <- projectionNode review.Id
    node["reportIds"] <- jsonStrings review.ReportIds
    node["duplicateOf"] <- jsonStrings review.DuplicateOf
    node["relatedReportIds"] <- jsonStrings review.RelatedReports
    node["classification"] <- projectionNode (classificationName review.Classification)
    node["rootCause"] <- projectionNode review.RootCause
    node["currentlyRelevant"] <- projectionNode review.CurrentlyRelevant
    node["relevanceFinding"] <- projectionNode review.RelevanceFinding
    node["evidence"] <- jsonStrings review.Evidence
    node["priority"] <- projectionNode (priorityName review.Priority)
    node["dependencies"] <- jsonStrings review.Dependencies
    node["proposals"] <- JsonArray(review.Proposals |> List.map proposalNode |> List.toArray)
    node["reviewedAt"] <- projectionNode (backlogTimestampText review.ReviewedAt)
    node :> JsonNode

let backlogSuspensionNode (suspension: BacklogSuspension) : JsonNode =
    let node = JsonObject()

    match suspension with
    | Suspended revision ->
        node["outcome"] <- projectionNode "suspended"
        node["stateRevision"] <- projectionNode revision
    | AlreadySuspended reportId ->
        node["outcome"] <- projectionNode "alreadySuspended"
        node["reportId"] <- projectionNode reportId
    | NotSuspended(reason, detail) ->
        node["outcome"] <- projectionNode "notSuspended"
        node["reason"] <- projectionNode reason
        detail |> Option.iter (fun text -> node["detail"] <- projectionNode text)

    node :> JsonNode

let private backlogWriteOptions = JsonSerializerOptions(WriteIndented = true)

let private backlogToJson (document: BacklogDocument) =
    let root = JsonObject()
    root["reports"] <- JsonArray(document.Reports |> List.map backlogReportNode |> List.toArray)
    root["reviews"] <- JsonArray(document.Reviews |> List.map backlogReviewNode |> List.toArray)
    root.ToJsonString backlogWriteOptions

let private backlogObject label (allowed: string list) (required: string list) (element: JsonElement) : Result<Map<string, JsonElement>, RuntimeError> =
    if element.ValueKind <> JsonValueKind.Object then
        Error(InvalidInput $"{label} must be an object")
    else
        let members = element.EnumerateObject() |> Seq.map (fun item -> item.Name, item.Value) |> Map.ofSeq

        match members |> Map.toList |> List.tryFind (fun (name, _) -> not (List.contains name allowed)) with
        | Some(name, _) -> Error(InvalidInput $"{label} contains unknown property '{name}'")
        | None ->
            match required |> List.tryFind (fun name -> not (members.ContainsKey name)) with
            | Some name -> Error(InvalidInput $"{label} is missing property '{name}'")
            | None -> Ok members

let private backlogString label name (members: Map<string, JsonElement>) : Result<string, RuntimeError> =
    match Map.tryFind name members with
    | Some value when value.ValueKind = JsonValueKind.String -> Ok(value.GetString())
    | _ -> Error(InvalidInput $"{label} property '{name}' must be a string")

let private backlogOptionalString label name (members: Map<string, JsonElement>) : Result<string option, RuntimeError> =
    match Map.tryFind name members with
    | None -> Ok None
    | Some _ -> backlogString label name members |> Result.map Some

let private backlogBool label name (members: Map<string, JsonElement>) : Result<bool, RuntimeError> =
    match Map.tryFind name members with
    | Some value when value.ValueKind = JsonValueKind.True -> Ok true
    | Some value when value.ValueKind = JsonValueKind.False -> Ok false
    | _ -> Error(InvalidInput $"{label} property '{name}' must be a boolean")

let private backlogElements label name (members: Map<string, JsonElement>) : Result<JsonElement list, RuntimeError> =
    match Map.tryFind name members with
    | Some value when value.ValueKind = JsonValueKind.Array -> Ok(value.EnumerateArray() |> Seq.toList)
    | _ -> Error(InvalidInput $"{label} property '{name}' must be an array")

let private backlogStringList label name (members: Map<string, JsonElement>) : Result<string list, RuntimeError> =
    backlogElements label name members
    |> Result.bind (fun values ->
        values
        |> List.map (fun value ->
            if value.ValueKind = JsonValueKind.String then
                Ok(value.GetString())
            else
                Error(InvalidInput $"{label} property '{name}' must contain only strings"))
        |> collectResults)

let private parseStoredReport (index: int) (element: JsonElement) : Result<BacklogReport, RuntimeError> = result {
    let label = $"report {index}"
    let fields = [
        "id"
        "taskId"
        "component"
        "expected"
        "observed"
        "evidence"
        "occurredAt"
        "blocking"
        "workaround"
    ]
    let! members =
        backlogObject label fields [ "id"; "component"; "expected"; "observed"; "evidence"; "occurredAt"; "blocking" ] element
    let! id = backlogString label "id" members
    let! linked = backlogOptionalString label "taskId" members
    let! componentName = backlogString label "component" members
    let! expected = backlogString label "expected" members
    let! observed = backlogString label "observed" members
    let! evidence = backlogStringList label "evidence" members
    let! occurredText = backlogString label "occurredAt" members
    let! occurredAt = parseBacklogTimestamp "occurredAt" occurredText
    let! blocking = backlogBool label "blocking" members
    let! workaround = backlogOptionalString label "workaround" members
    let input: BacklogReportInput = {
        TaskId = linked
        Component = componentName
        Expected = expected
        Observed = observed
        Evidence = evidence
        OccurredAt = None
        Blocking = blocking
        Workaround = workaround
    }
    let! report = buildBacklogReport $"R{index}" input occurredAt
    if id <> report.Id then
        return! Error(InvalidInput $"{label} has id '{id}' instead of '{report.Id}'")
    return report
}

let private parseStoredProposal (label: string) (element: JsonElement) : Result<ProposalInput, RuntimeError> = result {
    let! members =
        backlogObject label [ "action"; "workItemRef"; "title"; "summary" ] [ "action"; "title"; "summary" ] element
    let! action = backlogString label "action" members
    let! reference = backlogOptionalString label "workItemRef" members
    let! title = backlogString label "title" members
    let! summary = backlogString label "summary" members
    return { Action = action; WorkItemRef = reference; Title = title; Summary = summary }
}

let private parseStoredReview (reports: BacklogReport list) (index: int) (element: JsonElement) : Result<BacklogReview, RuntimeError> = result {
    let label = $"review {index}"
    let fields = [
        "id"
        "reportIds"
        "duplicateOf"
        "relatedReportIds"
        "classification"
        "rootCause"
        "currentlyRelevant"
        "relevanceFinding"
        "evidence"
        "priority"
        "dependencies"
        "proposals"
        "reviewedAt"
    ]
    let! members = backlogObject label fields fields element
    let! id = backlogString label "id" members
    let! reportIds = backlogStringList label "reportIds" members
    let! duplicateOf = backlogStringList label "duplicateOf" members
    let! related = backlogStringList label "relatedReportIds" members
    let! classification = backlogString label "classification" members
    let! rootCause = backlogString label "rootCause" members
    let! currentlyRelevant = backlogBool label "currentlyRelevant" members
    let! finding = backlogString label "relevanceFinding" members
    let! evidence = backlogStringList label "evidence" members
    let! priority = backlogString label "priority" members
    let! dependencies = backlogStringList label "dependencies" members
    let! proposalElements = backlogElements label "proposals" members
    let! proposals =
        proposalElements
        |> List.mapi (fun position item -> parseStoredProposal $"{label} proposal {position + 1}" item)
        |> collectResults
    let! reviewedText = backlogString label "reviewedAt" members
    let! reviewedAt = parseBacklogTimestamp "reviewedAt" reviewedText
    let input: BacklogReviewInput = {
        ReportIds = reportIds
        DuplicateOf = duplicateOf
        RelatedReports = related
        Classification = classification
        RootCause = rootCause
        CurrentlyRelevant = currentlyRelevant
        RelevanceFinding = finding
        Evidence = evidence
        Priority = priority
        Dependencies = dependencies
        Proposals = proposals
    }
    let! review = buildBacklogReview reports $"V{index}" input reviewedAt
    if id <> review.Id then
        return! Error(InvalidInput $"{label} has id '{id}' instead of '{review.Id}'")
    return review
}

// The strict parse is followed by an exact text comparison with the writer's serialization, so
// reordered keys, whitespace, a BOM or a trailing newline are rejected instead of being rewritten.
let private parseBacklog (text: string) : Result<BacklogDocument, RuntimeError> =
    try
        use document =
            JsonDocument.Parse(
                text,
                JsonDocumentOptions(CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false, AllowDuplicateProperties = false)
            )

        let parsed = result {
            let! members =
                backlogObject "backlog" [ "reports"; "reviews" ] [ "reports"; "reviews" ] document.RootElement
            let! reportElements = backlogElements "backlog" "reports" members
            let! reviewElements = backlogElements "backlog" "reviews" members
            let! reports =
                reportElements
                |> List.mapi (fun position item -> parseStoredReport (position + 1) item)
                |> collectResults
            let! reviews =
                reviewElements
                |> List.mapi (fun position item -> parseStoredReview reports (position + 1) item)
                |> collectResults
            return { Reports = reports; Reviews = reviews }
        }

        match parsed with
        | Error error -> Error error
        | Ok backlog ->
            if String.Equals(text, backlogToJson backlog, StringComparison.Ordinal) then
                Ok backlog
            else
                Error(InvalidInput "records are not in canonical form")
    with :? JsonException as error ->
        Error(InvalidInput $"backlog is not valid JSON: {error.Message}")

let private backlogLocation root : Result<string * string, RuntimeError> =
    let fullRoot = Path.GetFullPath root
    let tasksDirectory = Path.Combine(fullRoot, ".tasks")

    PathSafety.tryResolve fullRoot (Path.Combine(tasksDirectory, BacklogFileName))
    |> Result.map (fun path -> path, tasksDirectory)

// A missing file is the empty backlog; any other unreadable or nonconforming content fails closed and is never overwritten.
let private readBacklog (path: string) : Async<Result<BacklogDocument, RuntimeError>> = async {
    try
        if Directory.Exists path then
            return Error(PersistenceFailure $"backlog path is a directory: {path}")
        elif not (File.Exists path) then
            return Ok emptyBacklog
        elif PathSafety.isReparseLeaf path then
            return Error(PersistenceFailure $"backlog must not be a reparse point: {path}")
        else
            let! bytes = awaitOperational (File.ReadAllBytesAsync path)

            return
                parseBacklog (Encoding.UTF8.GetString bytes)
                |> Result.mapError (fun error -> PersistenceFailure $"backlog is malformed or nonconforming and was not modified: {errorMessage error}")
    with
    | :? OperationCanceledException as error -> return raise error
    | :? IOException as error -> return Error(PersistenceFailure $"could not read backlog: {error.Message}")
    | :? UnauthorizedAccessException as error -> return Error(PersistenceFailure $"could not read backlog: {error.Message}")
}

let private withBacklogLock root (action: string -> Async<Result<'a, RuntimeError>>) : Async<Result<'a, RuntimeError>> =
    match backlogLocation root with
    | Error error -> async { return Error error }
    | Ok(path, tasksDirectory) ->
        let locked () = withLock path (fun () -> action path)

        if OperatingSystem.IsWindows() then
            withWindowsDirectoryBoundaries root tasksDirectory true locked
        else
            async {
                try
                    Directory.CreateDirectory tasksDirectory |> ignore
                    return! locked ()
                with
                | :? OperationCanceledException as error -> return raise error
                | :? IOException as error -> return Error(PersistenceFailure $"could not create backlog directory: {error.Message}")
                | :? UnauthorizedAccessException as error -> return Error(PersistenceFailure $"could not create backlog directory: {error.Message}")
            }

let private singleLine (limit: int) (text: string) =
    let collapsed =
        String.Join(" ", text.Split([| ' '; '\t'; '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries))

    if collapsed.Length > limit then collapsed.Substring(0, limit) else collapsed

let private isArchivedTask root (id: string) =
    let archived = Path.Combine(Path.GetFullPath root, ".tasks", ".archive", id)

    match PathSafety.tryResolve root archived with
    | Ok resolved -> Directory.Exists resolved
    | Error _ -> false

// Runs inside the backlog lock; the task lock is taken here, so the order is always backlog then task.
let private suspendForReport root (report: BacklogReport) : Async<BacklogSuspension> = async {
    match report.TaskId, report.Blocking with
    | _, false -> return NotSuspended("nonBlocking", None)
    | None, true -> return NotSuspended("noTask", None)
    | Some id, true ->
        match sidecarPath root id with
        | Error error -> return NotSuspended("taskUnavailable", Some(errorMessage error))
        | Ok(path, taskDirectory) ->
            if not (File.Exists path) then
                return
                    if isArchivedTask root id then
                        NotSuspended("taskArchived", None)
                    else
                        NotSuspended("taskMissing", None)
            else
                let! outcome =
                    withExistingSidecar root taskDirectory path (fun () -> async {
                        // The empty registry keeps suspension independent of profile resolution, as in the status read.
                        let! loaded = readTaskWithSnapshot root id Map.empty path

                        match loaded with
                        | Error error -> return Ok(NotSuspended("taskUnavailable", Some(errorMessage error)))
                        | Ok(task, _) when not (isTaskOpen task) -> return Ok(NotSuspended("taskComplete", None))
                        | Ok(task, _) when task.Suspension.IsSome -> return Ok(AlreadySuspended task.Suspension.Value.ReportId)
                        | Ok(task, originalBytes) ->
                            let suspension: Suspension = {
                                ReportId = report.Id
                                Reason = singleLine 500 $"blocking report {report.Id} for {report.Component}: {report.Observed}"
                                SuspendedAt = DateTimeOffset.UtcNow
                            }
                            let next = {
                                task with
                                    Suspension = Some suspension
                                    StateRevision = task.StateRevision + 1
                            }
                            let! persisted = persist root id path (Some originalBytes) false next

                            match persisted with
                            | Ok() -> return Ok(Suspended next.StateRevision)
                            | Error error -> return Ok(NotSuspended("taskUnavailable", Some(errorMessage error)))
                    })

                match outcome with
                | Ok suspension -> return suspension
                | Error error -> return NotSuspended("taskUnavailable", Some(errorMessage error))
}

let reportBacklog root (input: BacklogReportInput) : Async<Result<BacklogReportResult, RuntimeError>> =
    let occurredAt =
        match input.OccurredAt with
        | None -> Ok DateTimeOffset.UtcNow
        | Some text -> parseBacklogTimestamp "occurredAt" text

    match occurredAt |> Result.bind (buildBacklogReport "R0" input) with
    | Error error -> async { return Error error }
    | Ok candidate ->
        withBacklogLock root (fun path -> async {
            let! loaded = readBacklog path

            match loaded with
            | Error error -> return Error error
            | Ok backlog ->
                let report = { candidate with Id = $"R{backlog.Reports.Length + 1}" }
                let! written = atomicWrite path (backlogToJson { backlog with Reports = backlog.Reports @ [ report ] })

                match written with
                | Error error -> return Error error
                | Ok() ->
                    let! suspension = suspendForReport root report
                    return Ok { Report = report; TaskSuspension = suspension }
        })

let reviewBacklog root (input: BacklogReviewInput) : Async<Result<BacklogReview, RuntimeError>> =
    withBacklogLock root (fun path -> async {
        let! loaded = readBacklog path

        match loaded with
        | Error error -> return Error error
        | Ok backlog ->
            match buildBacklogReview backlog.Reports $"V{backlog.Reviews.Length + 1}" input DateTimeOffset.UtcNow with
            | Error error -> return Error error
            | Ok review ->
                let! written = atomicWrite path (backlogToJson { backlog with Reviews = backlog.Reviews @ [ review ] })

                match written with
                | Error error -> return Error error
                | Ok() -> return Ok review
    })

let renderError error = errorMessage error
