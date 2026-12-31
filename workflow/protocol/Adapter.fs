module WorkflowAdapter

open System.Text.Json.Nodes
open System.Threading
open Workflow

// Task operations remain a typed library boundary over the existing runtime.
type CreateOperation = { Root: string; ProfileId: string option; Request: CreateRequest }

type GetOperation = { Root: string; TaskId: string }

type ApplyOperation = {
    Root: string
    TaskId: string
    ExpectedStateRevision: int
    Command: TaskCommand
    // A supplied fingerprint is applied only as a User-authority decision.
    PreviewFingerprint: string option
}

// The deterministic content and binding of one prepared User-authority operation; nothing is stored.
type TrustedPreview = {
    Operation: string
    Kind: DecisionKind
    Target: DecisionTarget
    Facts: JsonNode
    Fingerprint: string
}

type ReviewOperation = {
    Root: string
    TaskId: string
    ExpectedStateRevision: int
    Submission: ReviewSubmission
}

type ValidateOperation = { Root: string; TaskId: string }

type ProjectionOperation = { Root: string; TaskId: string; Ready: bool; Offset: int; Limit: int }

type CleanRequest = { Root: string; TaskId: string; Operation: CleanOperation }

type ChangesOperation = {
    Root: string
    TaskId: string
    Repository: string
    Scope: string
    ViewAll: bool
    Offset: int
    Limit: int
}

type InspectOperation = {
    Root: string
    TaskId: string
    Repository: string
    Scope: string
    Snapshot: string
    Path: string
    ReviewBase: string
    ContentId: string
}

type Operation =
    | CreateTask of CreateOperation
    | GetTask of GetOperation
    | ApplyTask of ApplyOperation
    | ValidateTask of ValidateOperation

let private applyObserved profilesDirectory (request: ApplyOperation) =
    applyObservedTask profilesDirectory request.Root request.TaskId request.ExpectedStateRevision request.Command (WorkflowGit.observer request.Root)

// Effectful dispatch is asynchronous end-to-end; the transport host is the only
// place that bridges this to its native Task-based loop.
let execute profilesDirectory operation : Async<Result<TaskModel, RuntimeError>> =
    match operation with
    | CreateTask request -> createTaskWithProfile profilesDirectory request.Root request.ProfileId request.Request
    | GetTask request -> getTask request.Root request.TaskId
    | ApplyTask request -> applyObserved profilesDirectory request
    | ValidateTask request -> validateTask profilesDirectory request.Root request.TaskId

let executeGet (request: GetOperation) =
    getTaskWithChecklistStatus request.Root request.TaskId (Some(WorkflowGit.observer request.Root))

// The caller token reaches only this post-persistence read, never the apply.
let internal executeReviewInventory (request: ApplyOperation) (task: TaskModel) (cancellationToken: CancellationToken) = async {
    let scope, selected =
        match request.Command with
        | AddEvidence evidence when isReviewScope evidence.Kind -> Some evidence.Kind, task.ChangeTracking
        | _ -> None, []

    match selected, scope with
    | _ :: _, Some kind ->
        try
            let scopes = reviewScopes task kind
            let rec observe entries items = async {
                match entries with
                | [] ->
                    let result = System.Text.Json.Nodes.JsonObject()
                    result["repositories"] <- System.Text.Json.Nodes.JsonArray(List.rev items |> List.toArray)
                    return Ok(result :> JsonNode)
                | (tracking: ChangeTracking) :: rest ->
                    match taskClonePath request.Root request.TaskId tracking.Name with
                    | Error error -> return Error error
                    | Ok path ->
                        let operation = (WorkflowGit.observer request.Root).ObserveChanges path tracking.Baseline
                        let! observed = Async.AwaitTask(Async.StartAsTask(operation, cancellationToken = cancellationToken))
                        match observed with
                        | Error error -> return Error error
                        | Ok value -> return! observe rest (reviewInventoryProjection tracking scopes value :: items)
            }
            let! result = observe selected []
            return Some result
        with ex when not (ex :? System.OperationCanceledException) ->
            return Some(Error(InternalFailure "review inventory observation failed"))
    | _ -> return None
}

let internal executeReview profilesDirectory (request: ReviewOperation) : Async<Result<TaskModel, RuntimeError>> =
    applyObservedTask
        profilesDirectory
        request.Root
        request.TaskId
        request.ExpectedStateRevision
        (RecordReview request.Submission)
        (WorkflowGit.observer request.Root)

// The caller token reaches only this post-persistence read, never the registration.
let internal executeReviewCoverage (request: ReviewOperation) (task: TaskModel) (cancellationToken: CancellationToken) : Async<Result<JsonNode, RuntimeError>> =
    async {
        let submission = request.Submission

        match task.ChangeTracking |> List.tryFind (fun entry -> entry.Name = submission.Repository) with
        | None -> return Error(InternalFailure "review coverage observation failed")
        | Some tracking ->
            try
                match taskClonePath request.Root request.TaskId tracking.Name with
                | Error error -> return Error error
                | Ok path ->
                    let operation = (WorkflowGit.observer request.Root).ObserveChanges path tracking.Baseline
                    let! observed = Async.AwaitTask(Async.StartAsTask(operation, cancellationToken = cancellationToken))
                    return observed |> Result.map (reviewCoverageProjection tracking submission.ReviewScope)
            with ex when not (ex :? System.OperationCanceledException) ->
                return Error(InternalFailure "review coverage observation failed")
    }

let private unsupportedShape (trusted: TrustedDecisionRequest) =
    InvalidTransition
        $"native User confirmation cannot describe operation '{trusted.Operation}' or its required target; refresh the task and update the confirmation producer if the problem persists"

// Preview and apply prepare the same request, so the fingerprint binds the request state.
let internal executePreview profilesDirectory (request: ApplyOperation) : Async<Result<TrustedPreview option, RuntimeError>> = async {
    let! classified =
        classifyTask profilesDirectory request.Root request.TaskId request.ExpectedStateRevision request.Command (WorkflowGit.observer request.Root)

    return
        classified
        |> Result.bind (fun classification ->
            match classification with
            | OrdinaryCommand -> Ok None
            | UserAuthorityRequired trusted when not (WorkflowConfirmation.supported trusted) -> Error(unsupportedShape trusted)
            | UserAuthorityRequired trusted ->
                Ok(
                    Some(
                        {
                            Operation = trusted.Operation
                            Kind = trusted.Kind
                            Target = trusted.Target
                            Facts = WorkflowConfirmation.facts trusted
                            Fingerprint = WorkflowConfirmation.fingerprint request.Root trusted
                        }
                        : TrustedPreview
                    )
                ))
}

// A fingerprint binds prepared context, not the consumer's presentation.
let private confirmationMessage (request: ApplyOperation) (trusted: TrustedDecisionRequest) : Result<string, RuntimeError> =
    match request.PreviewFingerprint with
    | _ when not (WorkflowConfirmation.supported trusted) -> Error(unsupportedShape trusted)
    | None -> Ok(WorkflowConfirmation.message request.Root trusted)
    | Some fingerprint when fingerprint = WorkflowConfirmation.fingerprint request.Root trusted -> Ok(WorkflowConfirmation.compact trusted)
    | Some _ -> Error(InvalidTransition "the preview fingerprint does not match the current request; refresh the preview and retry")

let private unsupportedConfirmation =
    InvalidTransition "native User confirmation is unsupported: the connected client must negotiate protocol 2025-11-25 and form elicitation"

// Limiting prompts to canonical denials avoids changing routine Coordinator applies.
let internal executeApplyWithTrustedConfirmation
    profilesDirectory
    (request: ApplyOperation)
    (nativeConfirmationSupported: bool)
    (prompt: string -> Async<string option>)
    : Async<Result<TaskModel, RuntimeError>> =
    // A mismatched fingerprint fails here, before any prompt is shown.
    let confirm (trusted: TrustedDecisionRequest) : Async<Result<string option, RuntimeError>> = async {
        match confirmationMessage request trusted with
        | Error error -> return Error error
        | Ok message ->
            let! reference = prompt message
            return Ok reference
    }

    let trustedApply (callback: TrustedConfirmationCallback) =
        applyTrustedTask profilesDirectory request.Root request.TaskId request.ExpectedStateRevision request.Command callback

    async {
        match request.PreviewFingerprint with
        | Some _ ->
            // The command must still need a new User decision; an ordinary apply never runs first, so a
            // fingerprint cannot be dropped after the task state or profiles changed what the command needs.
            return!
                trustedApply (fun trusted ->
                    if nativeConfirmationSupported then
                        confirm trusted
                    else
                        async { return Error unsupportedConfirmation })
        | None ->
            let! ordinary = applyObserved profilesDirectory request

            match ordinary with
            | Error error when isUserAuthorityDenial error ->
                if nativeConfirmationSupported then
                    return! trustedApply confirm
                else
                    return Error unsupportedConfirmation
            | result -> return result
    }

let executeProjection profilesDirectory (request: ProjectionOperation) =
    projectTask profilesDirectory request.Root request.TaskId request.Ready request.Offset request.Limit

// Unlike apply, the read query follows the caller's cancellation; Git observation also has its own deadline.
let internal executeChanges (request: ChangesOperation) (cancellationToken: CancellationToken) : Async<Result<JsonNode, RuntimeError>> = async {
    let query =
        projectChanges
            request.Root
            request.TaskId
            request.Repository
            request.Scope
            request.ViewAll
            request.Offset
            request.Limit
            (WorkflowGit.observer request.Root)

    return! Async.AwaitTask(Async.StartAsTask(query, cancellationToken = cancellationToken))
}

let internal executeInspect (request: InspectOperation) (cancellationToken: CancellationToken) : Async<Result<JsonNode, RuntimeError>> = async {
    let inspection: ReviewInspectionRequest = {
        TaskId = request.TaskId
        Repository = request.Repository
        Scope = request.Scope
        Snapshot = request.Snapshot
        Path = request.Path
        ReviewBase = request.ReviewBase
        ContentId = request.ContentId
    }
    let query = projectInspect request.Root inspection (WorkflowGit.observer request.Root)
    return! Async.AwaitTask(Async.StartAsTask(query, cancellationToken = cancellationToken))
}

let executeClean (request: CleanRequest) : Async<Result<CleanResult, RuntimeError>> =
    // Cleanup has an operation-specific result rather than a task snapshot.
    cleanTask request.Root request.TaskId request.Operation
