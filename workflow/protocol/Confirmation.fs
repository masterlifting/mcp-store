module internal WorkflowConfirmation

open System
open System.Globalization
open Workflow

// Model-authored text must not forge prompt structure or hide content with control, format or separator characters.
let private clean (text: string) =
    text
    |> Seq.choose (fun c ->
        match c, Char.GetUnicodeCategory c with
        | '\n', _
        | _, UnicodeCategory.LineSeparator
        | _, UnicodeCategory.ParagraphSeparator -> Some '\n'
        | '\t', _ -> Some ' '
        | _, UnicodeCategory.Control
        | _, UnicodeCategory.Format -> None
        | _ -> Some c)
    |> Seq.map string
    |> String.concat ""

let private oneLine (text: string) = (clean text).Replace('\n', ' ')

// Indentation keeps multi-line model text visibly inside its value block.
let private indented (text: string) =
    (clean text).Split('\n') |> Array.map (fun line -> "  " + line) |> String.concat "\n"

let private value (label: string) (text: string) = [ ""; label + ":"; indented text ]

let private change (label: string) (current: string) (next: string) =
    value ("Current " + label) current @ value ("New " + label) next

let private items (label: string) (entries: string list) =
    let body = if entries.IsEmpty then [ "  (none)" ] else entries |> List.map (fun entry -> "  - " + oneLine entry)
    "" :: label + ":" :: body

let private warning (text: string) = [ ""; "Warning: " + text ]

let rec findWorkItem (id: string) (entries: WorkItem list) : WorkItem option =
    entries
    |> List.tryPick (fun (entry: WorkItem) ->
        if entry.Id = id then Some entry else findWorkItem id entry.Children)

let private workItemLabel (task: TaskModel) (id: string) =
    match findWorkItem id task.WorkItems with
    | Some entry -> $"{id} - {entry.Title}"
    | None -> id

let private criterionText (task: TaskModel) (id: string) =
    match task.AcceptanceCriteria |> List.tryFind (fun criterion -> criterion.Id = id) with
    | Some criterion -> criterion.Text
    | None -> "(not found)"

let private guardDetails (task: TaskModel) (id: string) =
    match task.Guards |> List.tryFind (fun guard -> guard.Id = id) with
    | None -> [ $"Guard: {oneLine id}" ]
    | Some guard ->
        let target =
            match guard.Target with
            | GuardTarget.TaskTarget -> "the task"
            | GuardTarget.WorkItemTarget workItem -> $"work item {workItemLabel task workItem}"

        let checkpoint =
            match guard.Checkpoint with
            | BeforeStart -> "before start"
            | BeforeComplete -> "before completion"

        let requires =
            match guard.Requirement with
            | EvidenceRequired requirement ->
                $"Requires: {requirement.MinimumCount} evidence of kind {oneLine (evidenceKindToString requirement.Kind)}"
            | CoverageRequired requirement ->
                let role =
                    match requirement.ProducerRole with
                    | Some producerRole -> $", produced by role {oneLine producerRole}"
                    | None -> ""

                let independence =
                    if requirement.RequireIndependentProducer then
                        ", by a producer independent of the work's owner"
                    else
                        ""

                $"Requires: a complete {oneLine (evidenceKindToString requirement.Mandate)} review of the tracked changes{role}{independence}"

        [ $"Guard: {oneLine id}"; $"Applies to: {oneLine target}, {checkpoint}"; requires ]

let private reopenTarget (task: TaskModel) (target: ReopenTarget) =
    match target with
    | ReopenTarget.AcceptanceCriterionTarget id -> $"acceptance criterion {id}"
    | ReopenTarget.WorkItemTarget id -> $"work item {workItemLabel task id}"
    | ReopenTarget.GuardTarget id -> $"guard {id}"
    | ReopenTarget.TaskTarget -> "the task itself"

let private contractContent (task: TaskModel) =
    value "Objective" task.Objective
    @ value "Scope" task.Scope
    @ value "Non-goals" task.NonGoals
    @ items "Acceptance criteria" (task.AcceptanceCriteria |> List.map (fun c -> $"{c.Id}: {c.Text}"))

// Question, task, then the operation-specific body; warnings are separate lines before the closing question.
let private render (task: TaskModel) (question: string) (body: string list) =
    [ [ question; $"{oneLine task.Id} - {oneLine task.Title}" ]; body; [ ""; "Approve this change?" ] ]
    |> List.concat
    |> String.concat "\n"

let private patchMessage (task: TaskModel) (patch: ContractPatch) =
    match patch with
    | ContractPatch.SetObjective text -> render task "Update task objective?" (change "objective" task.Objective text)
    | ContractPatch.SetScope text -> render task "Update task scope?" (change "scope" task.Scope text)
    | ContractPatch.SetNonGoals text -> render task "Update task non-goals?" (change "non-goals" task.NonGoals text)
    | ContractPatch.UpdateAcceptanceCriterion (id, text) ->
        let verified =
            task.AcceptanceCriteria
            |> List.exists (fun criterion ->
                criterion.Id = id
                && criterion.Text <> text
                && (match criterion.State with
                    | Verified _ -> true
                    | Pending -> false))

        render
            task
            "Update acceptance criterion?"
            ([ $"Criterion: {oneLine id}" ]
             @ change "text" (criterionText task id) text
             @ (if verified then warning "the criterion is verified; changing its text returns it to pending." else []))
    | ContractPatch.RemoveAcceptanceCriterion id ->
        render
            task
            "Remove acceptance criterion?"
            ([ $"Criterion: {oneLine id}" ]
             @ value "Text" (criterionText task id)
             @ warning "the criterion is removed from the task contract and from work item references.")
    | ContractPatch.UpdateWorkItem (id, title) ->
        let current =
            match findWorkItem id task.WorkItems with
            | Some entry -> entry.Title
            | None -> "(not found)"

        render task "Update work item title?" ([ $"Work item: {oneLine id}" ] @ change "title" current title)
    | ContractPatch.RemoveWorkItem id ->
        render
            task
            "Remove work item?"
            ([ $"Work item: {workItemLabel task id |> oneLine}" ]
             @ warning "the work item and all of its child work items are removed.")
    | ContractPatch.SetDependencies (id, dependencies) ->
        let current =
            match findWorkItem id task.WorkItems with
            | Some entry -> entry.DependsOn
            | None -> []

        let removed = current |> List.filter (fun dependency -> not (List.contains dependency dependencies))

        render
            task
            "Change work item dependencies?"
            ([ $"Work item: {workItemLabel task id |> oneLine}" ]
             @ items "Current dependencies" current
             @ items "New dependencies" dependencies
             @ (if removed.IsEmpty then [] else warning ("removes dependencies: " + (removed |> List.map oneLine |> String.concat ", ") + ".")))
    // These patches never require trusted confirmation.
    | ContractPatch.AddAcceptanceCriterion _
    | ContractPatch.AddGuard _
    | ContractPatch.RemoveGuard _
    | ContractPatch.AddWorkItem _ -> render task "Apply this contract change?" []

// operation names a command that never requires trusted confirmation; it is only a diagnostic label.
let message (operation: string) (task: TaskModel) (command: TaskCommand) : string =
    match command with
    | ApplyContractPatch (patch, _) -> patchMessage task patch
    | ReopenTask request ->
        render
            task
            "Reopen task?"
            ([ $"Current state: {oneLine task.Lifecycle}" ]
             @ items "Reopen" (request.Targets |> List.map (reopenTarget task))
             @ value "Reason" request.Reason
             @ (if task.Lifecycle = "aborted" then
                    warning "the task was aborted; reopening reverses that terminal decision."
                else
                    []))
    | ReconcileContractDrift ReconciliationPlan.AcceptExternalContract ->
        render
            task
            "Accept externally changed task contract?"
            ([ "The task contract differs from its recorded fingerprint. Current content:" ]
             @ contractContent task
             @ warning "approving makes this content the canonical contract.")
    | ReclassifyTask request ->
        let kind (candidate: Kind) =
            match candidate with
            | Execution -> "execution"
            | Research -> "research"

        render
            task
            "Reclassify task?"
            (change "kind" (kind task.Kind) (request.Kind |> Option.defaultValue task.Kind |> kind)
             @ change "profile" task.Profile (request.Profile |> Option.defaultValue task.Profile)
             @ value "Reason" request.Reason
             @ warning "this reclassification weakens the task's requirements.")
    | MarkGuardNotApplicable (id, _) ->
        render
            task
            "Mark guard not applicable?"
            (guardDetails task id @ warning "the guard will no longer be required for this task.")
    | WaiveGuard (id, _) ->
        render task "Waive guard?" (guardDetails task id @ warning "the guard's required evidence or coverage will be waived.")
    // Commands below never require trusted confirmation.
    | ReconcileContractDrift (ReconciliationPlan.RestoreCanonicalContract _)
    | StartWorkItem _
    | CompleteWorkItem _
    | WaitWorkItem _
    | BlockWorkItem _
    | ResumeWorkItem _
    | RebindOwner _
    | AddEvidence _
    | SupersedeEvidence _
    | VerifyAcceptanceCriterion _
    | AddGuard _
    | GuardAdded _
    | GuardDispositionSet _
    | AddDecision _
    | DecisionAdded _
    | AddQuestion _
    | QuestionOpened _
    | ResolveQuestion _
    | QuestionResolved _
    | OwnerRebound _
    | TaskReopened _
    | ContractBaselined _
    | ContractPatchApplied _
    | ContractDriftReconciled _
    | TaskReclassified _
    | ReconcileProfileDrift
    | ProfileDriftReconciled _
    | ProfileGuardsSynced _
    | TrackChanges _
    | RecordCoverage _
    | TrackingEstablished _
    | TrackingIncluded _
    | CoverageRecorded _
    | EvidenceCertified _
    | VerdictsLapsed _
    | CompleteTask _ -> render task $"Apply {oneLine operation}?" []
