module internal WorkflowConfirmation

open System
open System.Globalization
open System.IO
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

// A blank value takes one line so empty sections do not push the confirmation off screen.
let private value (label: string) (text: string) =
    if String.IsNullOrWhiteSpace(clean text) then [ ""; label + ": (none)" ] else [ ""; label + ":"; indented text ]

let private change (label: string) (current: string) (next: string) =
    value ("Current " + label) current @ value ("New " + label) next

let private items (label: string) (entries: string list) =
    let body = if entries.IsEmpty then [ "  (none)" ] else entries |> List.map (fun entry -> "  - " + oneLine entry)
    "" :: label + ":" :: body

let private warning (text: string) = [ ""; "Warning: " + text ]

let private producerDetails producerRole independent =
    let role =
        match producerRole with
        | Some producerRole -> $", produced by role {oneLine producerRole}"
        | None -> ""

    let independence =
        if independent then ", by a producer independent of the work's owner" else ""

    role + independence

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
                $"Requires: {requirement.MinimumCount} evidence of kind {oneLine (evidenceKindToString requirement.Kind)}{producerDetails requirement.ProducerRole requirement.RequireIndependentProducer}"
            | CoverageRequired requirement ->
                $"Requires: a complete {oneLine (evidenceKindToString requirement.Mandate)} review of the tracked changes{producerDetails requirement.ProducerRole requirement.RequireIndependentProducer}"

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
let private render (root: string) (task: TaskModel) (question: string) (body: string list) =
    let project = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
    [ [ question; $"Project: {oneLine project}"; $"{oneLine task.Id} - {oneLine task.Title}" ]; body; [ ""; "Approve this change?" ] ]
    |> List.concat
    |> String.concat "\n"

let private patchMessage (root: string) (task: TaskModel) (patch: ContractPatch) =
    match patch with
    | ContractPatch.SetObjective text -> render root task "Update task objective?" (change "objective" task.Objective text)
    | ContractPatch.SetScope text -> render root task "Update task scope?" (change "scope" task.Scope text)
    | ContractPatch.SetNonGoals text -> render root task "Update task non-goals?" (change "non-goals" task.NonGoals text)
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
            root task
            "Update acceptance criterion?"
            ([ $"Criterion: {oneLine id}" ]
             @ change "text" (criterionText task id) text
             @ (if verified then warning "the criterion is verified; changing its text returns it to pending." else []))
    | ContractPatch.RemoveAcceptanceCriterion id ->
        render
            root task
            "Remove acceptance criterion?"
            ([ $"Criterion: {oneLine id}" ]
             @ value "Text" (criterionText task id)
             @ warning "the criterion is removed from the task contract and from work item references.")
    | ContractPatch.UpdateWorkItem (id, title) ->
        let current =
            match findWorkItem id task.WorkItems with
            | Some entry -> entry.Title
            | None -> "(not found)"

        render root task "Update work item title?" ([ $"Work item: {oneLine id}" ] @ change "title" current title)
    | ContractPatch.RemoveWorkItem id ->
        render
            root task
            "Remove work item?"
            ([ $"Work item: {workItemLabel task id |> oneLine}" ]
             @ warning "the selected work item is removed.")
    | ContractPatch.SetDependencies (id, dependencies) ->
        let current =
            match findWorkItem id task.WorkItems with
            | Some entry -> entry.DependsOn
            | None -> []

        let removed = current |> List.filter (fun dependency -> not (List.contains dependency dependencies))

        render
            root task
            "Change work item dependencies?"
            ([ $"Work item: {workItemLabel task id |> oneLine}" ]
             @ items "Current dependencies" current
             @ items "New dependencies" dependencies
             @ (if removed.IsEmpty then [] else warning ("removes dependencies: " + (removed |> List.map oneLine |> String.concat ", ") + ".")))
    // Only a task-target independent evidence guard, which can never be satisfied, is removable after baseline.
    | ContractPatch.RemoveGuard id ->
        render
            root task
            "Remove guard?"
            (guardDetails task id
             @ warning "a task target has no owner to prove independence against, so this guard can never be satisfied; it is removed from the task contract.")
    // These patches never require trusted confirmation.
    | ContractPatch.AddAcceptanceCriterion _
    | ContractPatch.AddGuard _
    | ContractPatch.AddWorkItem _ -> render root task "Apply this contract change?" []

let private stateName (state: WorkItemState) =
    match state with
    | PendingWork -> "pending"
    | ActiveWork -> "active"
    | WaitingWork _ -> "waiting"
    | BlockedWork _ -> "blocked"
    | DoneWork -> "done"
    | SkippedWork _ -> "skipped"

let rec private workItemLines (depth: int) (entries: WorkItem list) =
    entries
    |> List.collect (fun entry ->
        let owner =
            match entry.Owner with
            | Some owner -> $"; owner {oneLine owner.Role}"
            | None -> ""

        let dependencies =
            if entry.DependsOn.IsEmpty then "" else "; after " + (entry.DependsOn |> List.map oneLine |> String.concat ", ")

        let indent = String.replicate depth "  "

        $"{indent}- {oneLine entry.Id} - {oneLine entry.Title} [{stateName entry.State}{dependencies}{owner}]"
        :: workItemLines (depth + 1) entry.Children)

let private planMessage (root: string) (task: TaskModel) (notApplicableExceptions: PlanException list) (waivedExceptions: PlanException list) =
    let entries (exceptions: PlanException list) =
        exceptions |> List.map (fun item -> $"{oneLine item.GuardId} - reason: {oneLine item.Reason}")

    let notApplicable = entries notApplicableExceptions
    let waived = entries waivedExceptions

    let applicable =
        task.Guards
        |> List.filter (fun guard -> guard.Disposition = GuardDisposition.Applicable)
        |> List.collect (fun guard -> guardDetails task guard.Id |> List.map (fun line -> "  " + line))

    // Guards disposed before approval stay visible with their current disposition
    // and the recorded Decision rationale; the approval does not change them.
    let disposed =
        task.Guards
        |> List.collect (fun guard ->
            let shown (state: string) (reference: string) =
                let rationale =
                    match task.Decisions |> List.tryFind (fun decision -> decision.Id = reference) with
                    | Some decision -> $" - reason: {oneLine decision.Rationale}"
                    | None -> ""

                (guardDetails task guard.Id |> List.map (fun line -> "  " + line))
                @ [ $"  Disposition: {state} by {oneLine reference}{rationale}" ]

            match guard.Disposition with
            | GuardDisposition.Applicable -> []
            | GuardDisposition.NotApplicable reference -> shown "not applicable" reference
            | GuardDisposition.Waived reference -> shown "waived" reference)

    render
        root task
        "Approve execution plan?"
        (contractContent task
         @ [ ""; "Work items:" ]
         @ (workItemLines 1 task.WorkItems)
         @ [ ""; "Guards:" ]
         @ (if applicable.IsEmpty then [ "  (none)" ] else applicable)
         @ (if disposed.IsEmpty then [] else [ ""; "Already disposed (not part of this approval):" ] @ disposed)
         @ items "Proposed not applicable" notApplicable
         @ items "Proposed waived" waived
         @ (if notApplicable.IsEmpty && waived.IsEmpty then [] else warning "the proposed guards will no longer be required for this task."))

// operation names a command that never requires trusted confirmation; it is only a diagnostic label.
let message (root: string) (operation: string) (task: TaskModel) (command: TaskCommand) : string =
    match command with
    | ApprovePlan exceptions -> planMessage root task exceptions.NotApplicable exceptions.Waived
    | ApplyContractPatch (patch, _) -> patchMessage root task patch
    | ReopenTask request ->
        render
            root task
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
            root task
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
            root task
            "Reclassify task?"
            (change "kind" (kind task.Kind) (request.Kind |> Option.defaultValue task.Kind |> kind)
             @ change "profile" task.Profile (request.Profile |> Option.defaultValue task.Profile)
             @ value "Reason" request.Reason
             @ warning "this reclassification weakens the task's requirements.")
    | MarkGuardNotApplicable (id, _) ->
        render
            root task
            "Mark guard not applicable?"
            (guardDetails task id @ warning "the guard will no longer be required for this task.")
    | WaiveGuard (id, _) ->
        render root task "Waive guard?" (guardDetails task id @ warning "the guard's required evidence or coverage will be waived.")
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
    | CompleteTask _ -> render root task $"Apply {oneLine operation}?" []
