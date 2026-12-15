module internal WorkflowConfirmation

open System
open System.Globalization
open System.IO
open System.Security.Cryptography
open System.Text
open DiffPlex
open Workflow

// Default-ignorable code points outside the control, format and unassigned categories render no glyph.
let private isDefaultIgnorable (value: int) =
    value = 0x034F
    || (value >= 0x115F && value <= 0x1160)
    || (value >= 0x17B4 && value <= 0x17B5)
    || (value >= 0x180B && value <= 0x180F)
    || value = 0x3164
    || (value >= 0xFE00 && value <= 0xFE0F)
    || value = 0xFFA0
    || (value >= 0xE0100 && value <= 0xE01EF)

let private invisibleCategory (category: UnicodeCategory) =
    match category with
    | UnicodeCategory.Control
    | UnicodeCategory.Format
    | UnicodeCategory.LineSeparator
    | UnicodeCategory.ParagraphSeparator
    | UnicodeCategory.SpaceSeparator
    | UnicodeCategory.PrivateUse
    | UnicodeCategory.OtherNotAssigned -> true
    | _ -> false

let private isInvisible (character: char) =
    Char.IsWhiteSpace character
    || Char.IsSurrogate character
    || isDefaultIgnorable (int character)
    || invisibleCategory (Char.GetUnicodeCategory character)

let private isInvisibleScalar (scalar: Rune) =
    Rune.IsWhiteSpace scalar
    || isDefaultIgnorable scalar.Value
    || invisibleCategory (Rune.GetUnicodeCategory scalar)

// Model-authored text keeps every character: the backslash, the line feed and every non-printing or
// default-ignorable character become an escape, and a space stays literal only between two other characters.
// A line feed escape is followed by a cosmetic line break when breakLines is set. Other combining marks stay
// literal; they render with their base. A BMP character or an unpaired surrogate is \uXXXX; a non-printing
// supplementary scalar is \UXXXXXXXX.
let private escape (breakLines: bool) (text: string) =
    let at index = if index < 0 || index >= text.Length then None else Some(text[index])

    let spacing index =
        match at index with
        | None
        | Some ' '
        | Some '\n' -> true
        | Some _ -> false

    let rec scan index (pieces: string list) =
        if index >= text.Length then
            List.rev pieces
        else
            let character = text[index]

            if Char.IsHighSurrogate character && at (index + 1) |> Option.exists Char.IsLowSurrogate then
                let scalar = Rune(character, text[index + 1])
                let piece = if isInvisibleScalar scalar then $"\\U{scalar.Value:X8}" else text.Substring(index, 2)
                scan (index + 2) (piece :: pieces)
            else
                let piece =
                    match character with
                    | '\\' -> "\\\\"
                    | '\n' -> if breakLines then "\\n\n" else "\\n"
                    | ' ' when not (spacing (index - 1) || spacing (index + 1)) -> " "
                    | _ when isInvisible character -> $"\\u{int character:X4}"
                    | _ -> string character

                scan (index + 1) (piece :: pieces)

    scan 0 [] |> String.concat ""

let private oneLine = escape false

// Indentation keeps multi-line model text visibly inside its value block.
let private indented (text: string) =
    (escape true text).Split('\n') |> Array.map (fun line -> "  " + line) |> String.concat "\n"

// A blank value takes one line so empty sections do not push the confirmation off screen.
let private value (label: string) (text: string) =
    if text = "" then [ ""; label + ": (none)" ] else [ ""; label + ":"; indented text ]

let private change (label: string) (current: string) (next: string) =
    value ("Current " + label) current @ value ("New " + label) next

let private items (label: string) (entries: string list) =
    let body = if entries.IsEmpty then [ "  (none)" ] else entries |> List.map (fun entry -> "  - " + oneLine entry)
    "" :: label + ":" :: body

let private warning (text: string) = [ ""; "Warning: " + text ]

// The changed words come first and both complete values follow, so nothing material is left out.
let private textChange (label: string) (current: string) (next: string) =
    let result = Differ().CreateWordDiffs(current, next, false, [| ' '; '\n'; '\t' |])

    let pieces (source: Collections.Generic.IReadOnlyList<string>) start count =
        Array.init count (fun index -> source[start + index]) |> String.concat "" |> oneLine

    let delta =
        if result.DiffBlocks.Count = 0 then
            [ ""; $"{label}: no textual change" ]
        else
            [ ""; $"{label} changes:" ]
            @ (result.DiffBlocks
               |> Seq.collect (fun block ->
                   [ if block.DeleteCountA > 0 then
                         $"  - removed: \"{pieces result.PiecesOld block.DeleteStartA block.DeleteCountA}\""
                     if block.InsertCountB > 0 then
                         $"  + added: \"{pieces result.PiecesNew block.InsertStartB block.InsertCountB}\"" ])
               |> Seq.toList)

    delta @ change (label.ToLowerInvariant()) current next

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
            let role =
                requirement.ProducerRole
                |> Option.map (fun producerRole -> $", produced by role {oneLine producerRole}")
                |> Option.defaultValue ""

            let independence =
                if requirement.RequireIndependentProducer then ", by a producer independent of the work's owner" else ""

            $"Requires: {requirement.MinimumCount} evidence of kind {oneLine (evidenceKindToString requirement.Kind)}{role}{independence}"
        | ChecklistRequired mandate ->
            $"Requires a registered checklist of mandate {oneLine (evidenceKindToString mandate)} before start and current results before completion"

    [ $"Guard: {oneLine guard.Id}"; $"Applies to: {oneLine target}, {checkpoint}"; requires ]

let private guardDetails (task: TaskModel) (id: string) =
    match task.Guards |> List.tryFind (fun guard -> guard.Id = id) with
    | None -> [ $"Guard: {oneLine id}" ]
    | Some guard -> guardLines task guard

// Question, task, then the operation-specific body; warnings are separate lines at the end of the body.
let private render (root: string) (task: TaskModel) (question: string) (body: string list) =
    let project = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))

    [ question; $"Project: {oneLine project}"; $"{oneLine task.Id} - {oneLine task.Title}" ] @ body
    |> String.concat "\n"

let private contractLines (task: TaskModel) =
    let criteria =
        task.AcceptanceCriteria |> List.map (fun criterion -> $"{criterion.Id}: {criterion.Text}")

    value "Objective" task.Objective
    @ value "Scope" task.Scope
    @ value "Non-goals" task.NonGoals
    @ items "Acceptance criteria" criteria

let private stateText (state: WorkItemState) =
    match state with
    | PendingWork -> "pending"
    | ActiveWork -> "active"
    | WaitingWork _ -> "waiting"
    | BlockedWork _ -> "blocked"
    | DoneWork -> "done"
    | SkippedWork _ -> "skipped"

let rec private workItemTree (depth: int) (entries: WorkItem list) : string list =
    entries
    |> List.collect (fun entry ->
        let dependencies =
            if entry.DependsOn.IsEmpty then
                ""
            else
                ", depends on " + (entry.DependsOn |> List.map oneLine |> String.concat ", ")

        let line =
            String.replicate (depth + 1) "  "
            + $"- {oneLine entry.Id} - {oneLine entry.Title} [{stateText entry.State}{dependencies}]"

        line :: workItemTree (depth + 1) entry.Children)

let private guardPolicyLines (task: TaskModel) (guard: Guard) =
    let disposition =
        match guard.Disposition with
        | GuardDisposition.Applicable -> "applicable"
        | GuardDisposition.NotApplicable _ -> "not applicable"
        | GuardDisposition.Waived _ -> "waived"

    guardLines task guard
    @ [ $"Origin: {guardOriginToString guard.Origin}; applicability: {applicabilityToString guard.Applicability}; waiver: {waiverToString guard.Waiver}"
        $"Disposition: {disposition}" ]

let private guardBlock (task: TaskModel) (guard: Guard) =
    guardPolicyLines task guard
    |> List.mapi (fun index line -> (if index = 0 then "  - " else "    ") + line)

// The reason and the consequence of each named guard exception are part of what the User approves.
let private exceptionBlock (task: TaskModel) (heading: string) (consequence: string) (entries: PlanException list) =
    let body =
        entries
        |> List.collect (fun entry ->
            guardDetails task entry.GuardId @ [ $"Reason: {oneLine entry.Reason}"; $"Consequence: {consequence}" ]
            |> List.mapi (fun index line -> (if index = 0 then "  - " else "    ") + line))

    "" :: heading :: (if entries.IsEmpty then [ "  (none)" ] else body)

let private planMessage (root: string) (task: TaskModel) (exceptions: PlanExceptions) =
    render
        root
        task
        $"Approve the execution plan for {oneLine task.Id}?"
        (contractLines task
         @ [ ""; "Work items:" ]
         @ (if task.WorkItems.IsEmpty then [ "  (none)" ] else workItemTree 0 task.WorkItems)
         @ [ ""; "Effective guards:" ]
         @ (if task.Guards.IsEmpty then [ "  (none)" ] else task.Guards |> List.collect (guardBlock task))
         @ exceptionBlock task "Guards marked not applicable:" "the guard will no longer be required for this task." exceptions.NotApplicable
         @ exceptionBlock task "Guards waived:" "the guard's requirement will be waived." exceptions.Waived
         @ warning "approval records a User decision, baselines a draft contract and applies the guard exceptions above.")

// The recorded contract text is not kept, only its fingerprint, so only the current text can be shown.
let private externalContractMessage (root: string) (task: TaskModel) =
    render
        root
        task
        $"Accept the externally edited contract for {oneLine task.Id}?"
        ([ ""
           $"Recorded contract fingerprint: {oneLine task.ContractFingerprint}"
           "The previously recorded contract text is unavailable; only its fingerprint is kept."
           ""
           "Current contract text:" ]
         @ contractLines task
         @ warning "accepting records the current contract text above as the task contract.")

let private patchMessage (root: string) (task: TaskModel) (patch: ContractPatch) =
    let render = render root task

    match patch with
    | ContractPatch.SetObjective text -> render "Update task objective?" (textChange "Objective" task.Objective text)
    | ContractPatch.SetScope text -> render "Update task scope?" (textChange "Scope" task.Scope text)
    | ContractPatch.SetNonGoals text -> render "Update task non-goals?" (textChange "Non-goals" task.NonGoals text)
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
            "Update acceptance criterion?"
            ([ $"Criterion: {oneLine id}" ]
             @ textChange "Text" (criterionText task id) text
             @ (if verified then warning "the criterion is verified; changing its text returns it to pending." else []))
    | ContractPatch.RemoveAcceptanceCriterion id ->
        render
            "Remove acceptance criterion?"
            ([ $"Criterion: {oneLine id}" ]
             @ value "Text" (criterionText task id)
             @ warning "the criterion is removed from the task contract and from work item references.")
    | ContractPatch.UpdateWorkItem (id, title) ->
        let current =
            match findWorkItem id task.WorkItems with
            | Some entry -> entry.Title
            | None -> "(not found)"

        render "Update work item title?" ([ $"Work item: {oneLine id}" ] @ textChange "Title" current title)
    | ContractPatch.RemoveWorkItem id ->
        render
            "Remove work item?"
            ([ $"Work item: {workItemLabel task id |> oneLine}" ] @ warning "the selected work item is removed.")
    | ContractPatch.SetDependencies (id, dependencies) ->
        let current =
            match findWorkItem id task.WorkItems with
            | Some entry -> entry.DependsOn
            | None -> []

        let removed = current |> List.filter (fun dependency -> not (List.contains dependency dependencies))
        let added = dependencies |> List.filter (fun dependency -> not (List.contains dependency current))

        render
            "Change work item dependencies?"
            ([ $"Work item: {workItemLabel task id |> oneLine}" ]
             @ (if removed.IsEmpty then [] else items "Removed dependencies" (List.sort removed))
             @ (if added.IsEmpty then [] else items "Added dependencies" (List.sort added))
             @ items "Current dependencies" (List.sort current)
             @ items "New dependencies" (List.sort dependencies)
             @ (if removed.IsEmpty then [] else warning ("removes dependencies: " + (removed |> List.sort |> List.map oneLine |> String.concat ", ") + ".")))
    // These patches never require trusted confirmation.
    | ContractPatch.RemoveGuard _
    | ContractPatch.AddAcceptanceCriterion _
    | ContractPatch.AddGuard _
    | ContractPatch.AddWorkItem _ -> render "Apply this contract change?" []

// The canonical command is rendered, so the text shows the values apply stores. operation names a command
// that never requires trusted confirmation; it is only a diagnostic label.
let private body (root: string) (request: TrustedDecisionRequest) : string =
    let task = request.Task

    match request.Canonical with
    | RegisterChecklist _
    | RecordChecklistResults _
    | ChecklistRegistered _
    | ChecklistResultsRecorded _
    | EstablishChangeBaseline _
    | ChangeBaselineEstablished _
    | RecordReview _
    | ReviewRecorded _ -> request.Operation
    | ApprovePlan exceptions -> planMessage root task exceptions
    | ApplyContractPatch (patch, _) -> patchMessage root task patch
    | ReconcileContractDrift ReconciliationPlan.AcceptExternalContract -> externalContractMessage root task
    | ReclassifyTask proposed ->
        let kind (candidate: Kind) =
            match candidate with
            | Execution -> "execution"
            | Research -> "research"

        // The authority check weakens on a kind change or a dropped required capability; the preview names both.
        let capabilityLines =
            match request.Capabilities with
            | None -> [ ""; "Required capabilities: unavailable (the target profile is not resolved)." ]
            | Some resolved ->
                match resolved.CurrentRequired with
                | None ->
                    [ ""; "Current profile: unavailable in the registry, so the change counts as weakening." ]
                    @ items "New profile requires" (List.sort resolved.TargetRequired)
                | Some currentRequired ->
                    let removed = currentRequired |> List.filter (fun name -> not (List.contains name resolved.TargetRequired))
                    let gained = resolved.TargetRequired |> List.filter (fun name -> not (List.contains name currentRequired))

                    items "Current profile requires" (List.sort currentRequired)
                    @ items "New profile requires" (List.sort resolved.TargetRequired)
                    @ items "Required capabilities removed" (List.sort removed)
                    @ items "Required capabilities added" (List.sort gained)

        render
            root
            task
            "Reclassify task?"
            ((if proposed.Kind |> Option.exists ((<>) task.Kind) then
                  change "kind" (kind task.Kind) (proposed.Kind |> Option.defaultValue task.Kind |> kind)
              else
                  [])
             @ (if proposed.Profile |> Option.exists ((<>) task.Profile) then
                    change "profile" task.Profile (proposed.Profile |> Option.defaultValue task.Profile)
                else
                    [])
             @ value "Reason" proposed.Reason
             @ capabilityLines
             @ items "Existing guards retained" (task.Guards |> List.map _.Id)
             @ [ ""; "Guards newly materialized:" ]
             @ (if request.GuardAdditions.IsEmpty then [ "  (none)" ] else request.GuardAdditions |> List.collect (guardPolicyLines task))
             @ warning "this reclassification weakens the task's requirements.")
    | MarkGuardNotApplicable (id, _) ->
        render root task "Mark guard not applicable?" (guardDetails task id @ warning "the guard will no longer be required for this task.")
    | WaiveGuard (id, _) ->
        render root task "Waive guard?" (guardDetails task id @ warning "the guard's requirement will be waived.")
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
    | CompleteTask _ -> render root task $"Apply {oneLine request.Operation}?" []

// The authoritative content a consumer displays before it supplies the fingerprint of what it displayed.
let preview (root: string) (request: TrustedDecisionRequest) : string = body root request

// Names the action only; the displayed preview carries the content.
let compact (request: TrustedDecisionRequest) : string =
    let action =
        match request.Canonical with
        | ApprovePlan _ -> "Approve the execution plan"
        | ApplyContractPatch (patch, _) ->
            match patch with
            | ContractPatch.SetObjective _ -> "Approve the objective change"
            | ContractPatch.SetScope _ -> "Approve the scope change"
            | ContractPatch.SetNonGoals _ -> "Approve the non-goals change"
            | ContractPatch.UpdateAcceptanceCriterion (target, _) -> $"Approve the change of acceptance criterion {oneLine target}"
            | ContractPatch.RemoveAcceptanceCriterion target -> $"Approve the removal of acceptance criterion {oneLine target}"
            | ContractPatch.UpdateWorkItem (target, _) -> $"Approve the title change of work item {oneLine target}"
            | ContractPatch.RemoveWorkItem target -> $"Approve the removal of work item {oneLine target}"
            | ContractPatch.SetDependencies (target, _) -> $"Approve the dependency change of work item {oneLine target}"
            | ContractPatch.AddAcceptanceCriterion _
            | ContractPatch.AddGuard _
            | ContractPatch.RemoveGuard _
            | ContractPatch.AddWorkItem _ -> "Approve the contract change"
        | ReconcileContractDrift _ -> "Accept the externally edited contract"
        | ReclassifyTask _ -> "Approve the reclassification"
        | MarkGuardNotApplicable (target, _) -> $"Approve marking guard {oneLine target} not applicable"
        | WaiveGuard (target, _) -> $"Approve waiving guard {oneLine target}"
        | _ -> $"Approve {oneLine request.Operation}"

    $"{action} for {oneLine request.TaskId}?"

// A prompt without a fingerprint keeps the compact action for operations whose details
// consumers already show in chat; other User-authority commands carry the full content.
let message (root: string) (request: TrustedDecisionRequest) : string =
    match request.Canonical with
    | ApprovePlan _
    | ReconcileContractDrift ReconciliationPlan.AcceptExternalContract -> compact request
    | _ -> preview root request + "\n\nApprove this change?"

// Any change to a bound fact or to the displayed text changes the fingerprint; nothing is stored.
let fingerprint (root: string) (request: TrustedDecisionRequest) : string =
    [ "preview"; request.Binding; preview root request ]
    |> List.map (fun part -> $"{part.Length}:{part}")
    |> String.concat "|"
    |> Encoding.UTF8.GetBytes
    |> SHA256.HashData
    |> Convert.ToHexStringLower
