module WorkflowAdapter

open System.Text.Json.Nodes
open System.Threading
open Workflow

// Task operations remain a typed library boundary over the existing runtime.
type CreateOperation =
    { Root: string
      ProfileId: string option
      Request: CreateRequest }

type GetOperation =
    { Root: string
      TaskId: string }

type ApplyOperation =
    { Root: string
      TaskId: string
      ExpectedStateRevision: int
      Command: TaskCommand }

type ValidateOperation =
    { Root: string
      TaskId: string }

type ProjectionOperation =
    { Root: string
      TaskId: string
      Ready: bool
      Offset: int
      Limit: int }

type CleanRequest =
    { Root: string
      TaskId: string
      Operation: CleanOperation }

type ChangesOperation =
    { Root: string
      TaskId: string
      Scope: string
      ViewAll: bool
      Offset: int
      Limit: int }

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
    getTaskWithChecklistStatus request.Root request.TaskId (Some (WorkflowGit.observer request.Root))

// Limiting prompts to canonical denials avoids changing routine Coordinator applies.
let internal executeApplyWithTrustedConfirmation
    profilesDirectory
    (request: ApplyOperation)
    (nativeConfirmationSupported: bool)
    (confirm: TrustedConfirmationCallback)
    : Async<Result<TaskModel, RuntimeError>> =
    async {
        let! ordinary = applyObserved profilesDirectory request

        match ordinary with
        | Error(AuthorityDenied (metadata, _))
            when metadata.RequiredAuthority = MinimumAuthority.UserAuthority
                 && metadata.Target.IsSome
                 && metadata.DecisionKind.IsSome ->
            if not nativeConfirmationSupported then
                return
                    Error(
                        InvalidTransition
                            "native User confirmation is unsupported: the connected client must negotiate protocol 2025-11-25 and form elicitation"
                    )
            else
                return!
                    applyTrustedTask
                        profilesDirectory
                        request.Root
                        request.TaskId
                        request.ExpectedStateRevision
                        request.Command
                        confirm
        | result -> return result
    }

let executeProjection profilesDirectory (request: ProjectionOperation) =
    projectTask profilesDirectory request.Root request.TaskId request.Ready request.Offset request.Limit

// Unlike apply, the read query follows the caller's cancellation; Git observation also has its own deadline.
let internal executeChanges (request: ChangesOperation) (cancellationToken: CancellationToken) : Async<Result<JsonNode, RuntimeError>> =
    async {
        let query =
            projectChanges request.Root request.TaskId request.Scope request.ViewAll request.Offset request.Limit (WorkflowGit.observer request.Root)

        return! Async.AwaitTask(Async.StartAsTask(query, cancellationToken = cancellationToken))
    }

let executeClean (request: CleanRequest) : Async<Result<CleanResult, RuntimeError>> =
    // Cleanup has an operation-specific result rather than a task snapshot.
    cleanTask request.Root request.TaskId request.Operation
