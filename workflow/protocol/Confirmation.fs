module internal WorkflowConfirmation

open System
open System.Globalization
open System.IO
open DiffPlex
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

let private visible (fragment: string) =
    if String.IsNullOrWhiteSpace fragment || clean fragment <> fragment then
        fragment
        |> Seq.map (fun character ->
            let category = Char.GetUnicodeCategory character

            if Char.IsWhiteSpace character
               || category = UnicodeCategory.Control
               || category = UnicodeCategory.Format
               || category = UnicodeCategory.LineSeparator
               || category = UnicodeCategory.ParagraphSeparator then
                $"\\u{int character:X4}"
            else
                string character)
        |> String.concat ""
    else
        oneLine fragment

let private textDelta (label: string) (current: string) (next: string) : string list =
    let differ = Differ()
    let result = differ.CreateWordDiffs(current, next, false, [| ' '; '\n'; '\t' |])
    let blocks = result.DiffBlocks

    if blocks.Count = 0 then
        [ ""; $"{label}: no textual change" ]
    else
        let removed (block: DiffPlex.Model.DiffBlock) =
            if block.DeleteCountA > 0 then
                Array.init block.DeleteCountA (fun index -> result.PiecesOld[block.DeleteStartA + index])
                |> String.concat ""
            else
                ""

        let added (block: DiffPlex.Model.DiffBlock) =
            if block.InsertCountB > 0 then
                Array.init block.InsertCountB (fun index -> result.PiecesNew[block.InsertStartB + index])
                |> String.concat ""
            else
                ""

        [ ""; $"{label} changes:" ]
        @ (blocks
           |> Seq.collect (fun block ->
               [ if block.DeleteCountA > 0 then $"  - removed: \"{visible (removed block)}\""
                 if block.InsertCountB > 0 then $"  + added: \"{visible (added block)}\"" ])
           |> Seq.toList)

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

let private guardLines (task: TaskModel) (guard: Guard) =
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
            | ChecklistRequired mandate ->
                $"Requires a registered checklist of mandate {oneLine (evidenceKindToString mandate)} before start and current results before completion"

        [ $"Guard: {oneLine guard.Id}"; $"Applies to: {oneLine target}, {checkpoint}"; requires ]

let private guardDetails (task: TaskModel) (id: string) =
    match task.Guards |> List.tryFind (fun guard -> guard.Id = id) with
    | None -> [ $"Guard: {oneLine id}" ]
    | Some guard -> guardLines task guard

let private addedGuardLines (task: TaskModel) (guard: Guard) = guardLines task guard

// Question, task, then the operation-specific body; warnings are separate lines before the closing question.
let private render (root: string) (task: TaskModel) (question: string) (body: string list) =
    let project = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
    [ [ question; $"Project: {oneLine project}"; $"{oneLine task.Id} - {oneLine task.Title}" ]; body; [ ""; "Approve this change?" ] ]
    |> List.concat
    |> String.concat "\n"

let private patchMessage (root: string) (task: TaskModel) (patch: ContractPatch) =
    match patch with
    | ContractPatch.SetObjective text -> render root task "Update task objective?" (textDelta "Objective" task.Objective text)
    | ContractPatch.SetScope text -> render root task "Update task scope?" (textDelta "Scope" task.Scope text)
    | ContractPatch.SetNonGoals text -> render root task "Update task non-goals?" (textDelta "Non-goals" task.NonGoals text)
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
              @ textDelta "Text" (criterionText task id) text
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

        render root task "Update work item title?" ([ $"Work item: {oneLine id}" ] @ textDelta "Title" current title)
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
        let added = dependencies |> List.filter (fun dependency -> not (List.contains dependency current))
        let ordinal = List.sortWith (fun a b -> String.CompareOrdinal(a, b))

        render
            root task
            "Change work item dependencies?"
            ([ $"Work item: {workItemLabel task id |> oneLine}" ]
             @ (if removed.IsEmpty then [] else items "Removed dependencies" (removed |> ordinal))
             @ (if added.IsEmpty then [] else items "Added dependencies" (added |> ordinal))
             @ (if removed.IsEmpty then [] else warning ("removes dependencies: " + (removed |> List.map oneLine |> String.concat ", ") + ".")))
    // These patches never require trusted confirmation.
    | ContractPatch.RemoveGuard _
    | ContractPatch.AddAcceptanceCriterion _
    | ContractPatch.AddGuard _
    | ContractPatch.AddWorkItem _ -> render root task "Apply this contract change?" []

// operation names a command that never requires trusted confirmation; it is only a diagnostic label.
let message (root: string) (operation: string) (task: TaskModel) (guardAdditions: Guard list) (command: TaskCommand) : string =
    match command with
    | RegisterChecklist _
    | RecordChecklistResults _
    | ChecklistRegistered _
    | ChecklistResultsRecorded _ -> operation
    | ApprovePlan _ -> $"Approve the execution plan for {oneLine task.Id}?"
    | ApplyContractPatch (patch, _) -> patchMessage root task patch
    | ReconcileContractDrift ReconciliationPlan.AcceptExternalContract ->
        $"Accept the externally edited contract for {oneLine task.Id}?"
    | ReclassifyTask request ->
        let kind (candidate: Kind) =
            match candidate with
            | Execution -> "execution"
            | Research -> "research"

        render
            root task
            "Reclassify task?"
            ((if request.Kind |> Option.exists ((<>) task.Kind) then change "kind" (kind task.Kind) (request.Kind |> Option.defaultValue task.Kind |> kind) else [])
             @ (if request.Profile |> Option.exists ((<>) task.Profile) then change "profile" task.Profile (request.Profile |> Option.defaultValue task.Profile) else [])
             @ value "Reason" request.Reason
             @ (if guardAdditions.IsEmpty then [] else [ ""; "Guards added:" ] @ (guardAdditions |> List.collect (addedGuardLines task)))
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
    | ReopenTask _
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
