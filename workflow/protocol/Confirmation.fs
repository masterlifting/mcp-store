module internal WorkflowConfirmation

open System
open System.Globalization
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json.Nodes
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
                let piece =
                    if isInvisibleScalar scalar then
                        $"\\U{scalar.Value:X8}"
                    else
                        text.Substring(index, 2)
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
    if text = "" then
        [ ""; label + ": (none)" ]
    else
        [ ""; label + ":"; indented text ]

let private items (label: string) (entries: string list) =
    let body =
        if entries.IsEmpty then
            [ "  (none)" ]
        else
            entries |> List.map (fun entry -> "  - " + oneLine entry)
    "" :: label + ":" :: body

let private warning (text: string) = [ ""; "Warning: " + text ]

let private textChange (label: string) (next: string) = value ("New " + label.ToLowerInvariant()) next

let rec findWorkItem (id: string) (entries: WorkItem list) : WorkItem option =
    entries
    |> List.tryPick (fun (entry: WorkItem) -> if entry.Id = id then Some entry else findWorkItem id entry.Children)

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
                if requirement.RequireIndependentProducer then
                    ", by a producer independent of the work's owner"
                else
                    ""

            $"Requires: {requirement.MinimumCount} evidence of kind {oneLine (evidenceKindToString requirement.Kind)}{role}{independence}"
        | ChecklistRequired mandate ->
            $"Requires a registered checklist of mandate {oneLine (evidenceKindToString mandate)} before start and current results before completion"

    [ $"Guard: {oneLine guard.Id}"; $"Applies to: {oneLine target}, {checkpoint}"; requires ]

let private guardDetails (task: TaskModel) (id: string) =
    match task.Guards |> List.tryFind (fun guard -> guard.Id = id) with
    | None -> [ $"Guard: {oneLine id}" ]
    | Some guard -> guardLines task guard

// Question, task, then the operation-specific body; warnings are separate lines at the end of the body.
let private render (_root: string) (task: TaskModel) (question: string) (body: string list) =
    [ question; $"{oneLine task.Id} — {oneLine task.Title}" ] @ body |> String.concat "\n"

let private stateText (state: WorkItemState) =
    match state with
    | PendingWork -> "pending"
    | ActiveWork -> "active"
    | WaitingWork _ -> "waiting"
    | BlockedWork _ -> "blocked"
    | DoneWork -> "done"
    | SkippedWork _ -> "skipped"

let private guardPolicyLines (task: TaskModel) (guard: Guard) =
    let disposition =
        match guard.Disposition with
        | GuardDisposition.Applicable -> "applicable"
        | GuardDisposition.NotApplicable _ -> "not applicable"
        | GuardDisposition.Waived _ -> "waived"

    guardLines task guard
    @ [
        $"Origin: {guardOriginToString guard.Origin}; applicability: {applicabilityToString guard.Applicability}; waiver: {waiverToString guard.Waiver}"
        $"Disposition: {disposition}"
    ]

let private criterionReset (criterion: Acceptance) text =
    criterion.Text <> text
    && (match criterion.State with
        | Verified _ -> true
        | Pending -> false)

let private removedValues current proposed = current |> List.filter (fun entry -> not (List.contains entry proposed))

let private criterionWorkItems (task: TaskModel) id =
    let rec collect entries =
        entries
        |> List.collect (fun (entry: WorkItem) -> (if List.contains id entry.AcceptanceRefs then [ entry.Id ] else []) @ collect entry.Children)
    collect task.WorkItems

let supported (request: TrustedDecisionRequest) =
    let task = request.Task
    let hasCriterion id = task.AcceptanceCriteria |> List.exists (fun criterion -> criterion.Id = id)
    let hasItem id = findWorkItem id task.WorkItems |> Option.isSome
    let hasGuard id = task.Guards |> List.exists (fun guard -> guard.Id = id)
    match request.Canonical with
    | ApplyContractPatch(patch, _) ->
        match patch with
        | ContractPatch.SetObjective _
        | ContractPatch.SetScope _
        | ContractPatch.SetNonGoals _ -> true
        | ContractPatch.UpdateAcceptanceCriterion(id, _)
        | ContractPatch.RemoveAcceptanceCriterion id -> hasCriterion id
        | ContractPatch.UpdateWorkItem(id, _)
        | ContractPatch.RemoveWorkItem id
        | ContractPatch.SetDependencies(id, _) -> hasItem id
        | _ -> false
    | ApprovePlan exceptions -> exceptions.NotApplicable @ exceptions.Waived |> List.forall (fun entry -> hasGuard entry.GuardId)
    | MarkGuardNotApplicable(id, _)
    | WaiveGuard(id, _) -> hasGuard id
    | ReconcileContractDrift ReconciliationPlan.AcceptExternalContract
    | ReclassifyTask _ -> true
    | ResumeTask _ -> task.Suspension.IsSome
    | _ -> false

let private patchMessage (root: string) (task: TaskModel) (patch: ContractPatch) =
    let render = render root task

    match patch with
    | ContractPatch.SetObjective text -> render "Update task objective?" (textChange "Objective" text)
    | ContractPatch.SetScope text -> render "Update task scope?" (textChange "Scope" text)
    | ContractPatch.SetNonGoals text -> render "Update task non-goals?" (textChange "Non-goals" text)
    | ContractPatch.UpdateAcceptanceCriterion(id, text) ->
        let verified =
            task.AcceptanceCriteria
            |> List.exists (fun criterion -> criterion.Id = id && criterionReset criterion text)

        render
            "Update acceptance criterion?"
            ([ ""; $"Criterion: {oneLine id}" ]
             @ textChange "Text" text
             @ (if verified then
                    warning "the criterion is verified; changing its text returns it to pending."
                else
                    []))
    | ContractPatch.RemoveAcceptanceCriterion id ->
        render
            "Remove acceptance criterion?"
            ([ ""; $"Criterion: {oneLine id}" ]
             @ value "Text" (criterionText task id)
             @ items "Work item references removed" (criterionWorkItems task id)
             @ warning "the criterion is removed from the task contract and from work item references.")
    | ContractPatch.UpdateWorkItem(id, title) -> render "Update work item title?" ([ ""; $"Work item: {oneLine id}" ] @ value "New title" title)
    | ContractPatch.RemoveWorkItem id ->
        render
            "Remove work item?"
            ([ ""; $"Work item: {workItemLabel task id |> oneLine}" ]
             @ warning "the selected work item is removed.")
    | ContractPatch.SetDependencies(id, dependencies) ->
        let current =
            match findWorkItem id task.WorkItems with
            | Some entry -> entry.DependsOn
            | None -> []

        let removed = removedValues current dependencies
        render
            "Change work item dependencies?"
            ([ ""; $"Work item: {workItemLabel task id |> oneLine}" ]
             @ (if removed.IsEmpty then [] else items "Removed dependencies" (List.sort removed))
             @ items "New dependencies" (List.sort dependencies))
    | ContractPatch.RemoveGuard _
    | ContractPatch.AddAcceptanceCriterion _
    | ContractPatch.AddGuard _
    | ContractPatch.AddWorkItem _ -> invalidArg (nameof patch) "unsupported native confirmation patch"

let private nativeBody (root: string) (request: TrustedDecisionRequest) : string =
    let task = request.Task

    match request.Canonical with
    | ApplyContractPatch(patch, _) -> patchMessage root task patch
    | ReclassifyTask proposed ->
        let kind (candidate: Kind) =
            match candidate with
            | Execution -> "execution"
            | Research -> "research"

        // The authority check weakens on a kind change or a dropped required capability.
        let capabilityLines =
            match request.Capabilities with
            | None -> [ ""; "Required capabilities: unavailable (the target profile is not resolved)." ]
            | Some resolved ->
                match resolved.CurrentRequired with
                | None ->
                    [ ""; "Current profile: unavailable in the registry, so the change counts as weakening." ]
                    @ items "New profile requires" (List.sort resolved.TargetRequired)
                | Some currentRequired ->
                    let removed = removedValues currentRequired resolved.TargetRequired
                    let gained = removedValues resolved.TargetRequired currentRequired

                    items "New profile requires" (List.sort resolved.TargetRequired)
                    @ items "Required capabilities removed" (List.sort removed)
                    @ items "Required capabilities added" (List.sort gained)

        render
            root
            task
            "Reclassify task?"
            ((if proposed.Kind |> Option.exists ((<>) task.Kind) then
                  value "New kind" (proposed.Kind |> Option.defaultValue task.Kind |> kind)
              else
                  [])
             @ (if proposed.Profile |> Option.exists ((<>) task.Profile) then
                    value "New profile" (proposed.Profile |> Option.defaultValue task.Profile)
                else
                    [])
             @ value "Reason" proposed.Reason
             @ capabilityLines
             @ items "Existing guards retained" (task.Guards |> List.map _.Id)
             @ [ ""; "Guards newly materialized:" ]
             @ (if request.GuardAdditions.IsEmpty then
                    [ "  (none)" ]
                else
                    request.GuardAdditions |> List.collect (guardPolicyLines task))
             @ warning "this reclassification weakens the task's requirements.")
    | MarkGuardNotApplicable(id, _) ->
        render root task "Mark guard not applicable?" ([ "" ] @ guardDetails task id @ warning "the guard will no longer be required for this task.")
    | WaiveGuard(id, _) -> render root task "Waive guard?" ([ "" ] @ guardDetails task id @ warning "the guard's requirement will be waived.")
    | ResumeTask resolution ->
        let blocking =
            task.Suspension
            |> Option.map (fun suspension -> value "Blocking report" suspension.ReportId @ value "Suspension reason" suspension.Reason)
            |> Option.defaultValue []

        let reportId = task.Suspension |> Option.map _.ReportId |> Option.defaultValue ""

        render
            root
            task
            "Confirm blocking report resolved and resume task?"
            (blocking
             @ value "Resolution" resolution
             @ [
                 ""
                 $"Approval records your decision attesting that blocking report {oneLine reportId} is resolved and clears the suspension."
                 "Rejection or cancellation keeps the suspension unchanged."
             ])
    | _ -> invalidArg (nameof request) "unsupported native confirmation operation"

let private factValue (value: 'T) : JsonNode = JsonValue.Create<'T>(value) :> JsonNode

let private factObject (fields: (string * JsonNode) list) =
    let result = JsonObject()
    fields |> List.iter (fun (name, value) -> result[name] <- value)
    result :> JsonNode

let private factArray (items: JsonNode list) =
    let result = JsonArray()
    items |> List.iter (fun item -> result.Add(item))
    result :> JsonNode

let private factStrings values = values |> List.map factValue |> factArray

let private comparison (current: string) (proposed: string) =
    let equal a b = String.Equals(a, b, StringComparison.Ordinal)
    let budget = 2048
    if equal current proposed then
        factObject [ "status", factValue "unchanged" ]
    elif int64 current.Length + int64 proposed.Length > int64 budget then
        factObject [ "status", factValue "notCompared"; "reason", factValue "lengthBudgetExceeded" ]
    else
        let result = Differ().CreateWordDiffs(current, proposed, false, false, [| ' '; '\n'; '\t' |])
        let oldPieces = result.PiecesOld
        let newPieces = result.PiecesNew
        let join (pieces: Collections.Generic.IReadOnlyList<string>) start count = Array.init count (fun index -> pieces[start + index]) |> String.concat ""
        if
            not (equal (join oldPieces 0 oldPieces.Count) current)
            || not (equal (join newPieces 0 newPieces.Count) proposed)
        then
            invalidOp "comparison pieces do not reconstruct the canonical values"
        let mutable oldPosition = 0
        let mutable newPosition = 0
        let runs =
            result.DiffBlocks
            |> Seq.map (fun block ->
                let oldUnchanged = block.DeleteStartA - oldPosition
                let newUnchanged = block.InsertStartB - newPosition
                if
                    oldUnchanged < 0
                    || newUnchanged < 0
                    || block.DeleteCountA < 0
                    || block.InsertCountB < 0
                    || block.DeleteStartA > oldPieces.Count - block.DeleteCountA
                    || block.InsertStartB > newPieces.Count - block.InsertCountB
                    || oldUnchanged <> newUnchanged
                then
                    invalidOp "comparison returned invalid alignment"
                for index in 0 .. oldUnchanged - 1 do
                    if not (equal oldPieces[oldPosition + index] newPieces[newPosition + index]) then
                        invalidOp "comparison returned unequal aligned pieces"
                let removed = join oldPieces block.DeleteStartA block.DeleteCountA
                let added = join newPieces block.InsertStartB block.InsertCountB
                oldPosition <- block.DeleteStartA + block.DeleteCountA
                newPosition <- block.InsertStartB + block.InsertCountB
                factObject [ "removed", factValue removed; "added", factValue added ])
            |> Seq.toList
        let oldTail = oldPieces.Count - oldPosition
        let newTail = newPieces.Count - newPosition
        if oldTail <> newTail then
            invalidOp "comparison returned invalid trailing alignment"
        for index in 0 .. oldTail - 1 do
            if not (equal oldPieces[oldPosition + index] newPieces[newPosition + index]) then
                invalidOp "comparison returned unequal trailing pieces"
        if runs.IsEmpty then
            invalidOp "comparison omitted a canonical change"
        factObject [ "status", factValue "compared"; "runs", factArray runs ]

let private guardFact (guard: Guard) =
    let target =
        match guard.Target with
        | TaskTarget -> "task"
        | WorkItemTarget id -> "workItem:" + id
    let requirement =
        match guard.Requirement with
        | EvidenceRequired evidence ->
            factObject (
                [
                    "type", factValue "evidenceRequired"
                    "kind", factValue (evidenceKindToString evidence.Kind)
                    "minimumCount", factValue evidence.MinimumCount
                    "independent", factValue evidence.RequireIndependentProducer
                ]
                @ (evidence.ProducerRole
                   |> Option.map (fun role -> [ "producerRole", factValue role ])
                   |> Option.defaultValue [])
            )
        | ChecklistRequired mandate -> factObject [ "type", factValue "checklistRequired"; "kind", factValue (evidenceKindToString mandate) ]
    let disposition =
        match guard.Disposition with
        | GuardDisposition.Applicable -> factObject [ "type", factValue "applicable" ]
        | GuardDisposition.NotApplicable reference -> factObject [ "type", factValue "notApplicable"; "decisionRef", factValue reference ]
        | GuardDisposition.Waived reference -> factObject [ "type", factValue "waived"; "decisionRef", factValue reference ]
    factObject [
        "id", factValue guard.Id
        "target", factValue target
        "checkpoint",
        factValue (
            match guard.Checkpoint with
            | BeforeStart -> "beforeStart"
            | BeforeComplete -> "beforeComplete"
        )
        "requirement", requirement
        "origin", factValue (guardOriginToString guard.Origin)
        "applicability", factValue (applicabilityToString guard.Applicability)
        "waiver", factValue (waiverToString guard.Waiver)
        "disposition", disposition
    ]

let rec private workFact (item: WorkItem) =
    factObject (
        [
            "id", factValue item.Id
            "title", factValue item.Title
            "state", factValue (stateText item.State)
            "dependsOn", factStrings item.DependsOn
            "acceptanceRefs", factStrings item.AcceptanceRefs
            "children", item.Children |> List.map workFact |> factArray
        ]
        @ (match item.State with
           | WaitingWork(ResumeCondition condition) -> [ "resumeCondition", factValue condition ]
           | BlockedWork(Blocker blocker) -> [ "blocker", factValue blocker ]
           | SkippedWork disposition -> [
               "skipDisposition",
               factValue (
                   match disposition with
                   | Optional -> "optional"
                   | NotApplicable -> "notApplicable"
                   | Waived -> "waived"
               )
             ]
           | _ -> [])
    )

let private contractFact (task: TaskModel) =
    factObject [
        "objective", factValue task.Objective
        "scope", factValue task.Scope
        "nonGoals", factValue task.NonGoals
        "acceptanceCriteria",
        task.AcceptanceCriteria
        |> List.map (fun criterion -> factObject [ "id", factValue criterion.Id; "text", factValue criterion.Text ])
        |> factArray
    ]

let private factsCore (request: TrustedDecisionRequest) : JsonNode =
    let task = request.Task
    let make kind fields =
        factObject ([ "type", factValue kind; "taskTitle", factValue task.Title ] @ fields)
    let item id = findWorkItem id task.WorkItems
    let itemTitle id = item id |> Option.map _.Title |> Option.defaultValue ""
    let criterion id = task.AcceptanceCriteria |> List.find (fun entry -> entry.Id = id)
    let guard id = task.Guards |> List.find (fun entry -> entry.Id = id)
    let textChange kind current proposed =
        make kind [
            "current", factValue current
            "proposed", factValue proposed
            "comparison", comparison current proposed
        ]
    match request.Canonical with
    | ApplyContractPatch(patch, _) ->
        match patch with
        | ContractPatch.SetObjective text -> textChange "setObjective" task.Objective text
        | ContractPatch.SetScope text -> textChange "setScope" task.Scope text
        | ContractPatch.SetNonGoals text -> textChange "setNonGoals" task.NonGoals text
        | ContractPatch.UpdateAcceptanceCriterion(id, text) ->
            let existing = criterion id
            let reset = criterionReset existing text
            make "updateAcceptanceCriterion" [
                "id", factValue id
                "current", factValue existing.Text
                "proposed", factValue text
                "comparison", comparison existing.Text text
                "resetToPending", factValue reset
            ]
        | ContractPatch.RemoveAcceptanceCriterion id ->
            let refs = criterionWorkItems task id
            make "removeAcceptanceCriterion" [
                "id", factValue id
                "text", factValue (criterion id).Text
                "prunedWorkItemRefs", factStrings refs
            ]
        | ContractPatch.UpdateWorkItem(id, title) ->
            make "updateWorkItem" [
                "id", factValue id
                "current", factValue (itemTitle id)
                "proposed", factValue title
                "comparison", comparison (itemTitle id) title
            ]
        | ContractPatch.RemoveWorkItem id ->
            make "removeWorkItem" [
                "workItem", item id |> Option.map workFact |> Option.defaultValue (factObject [ "id", factValue id ])
            ]
        | ContractPatch.SetDependencies(id, dependencies) ->
            let current = item id |> Option.map _.DependsOn |> Option.defaultValue []
            make "setDependencies" [
                "id", factValue id
                "title", factValue (itemTitle id)
                "current", factStrings current
                "proposed", factStrings dependencies
                "removed", removedValues current dependencies |> factStrings
            ]
        | _ -> make "unsupported" []
    | ApprovePlan exceptions ->
        let exceptionFacts disposition (entries: PlanException list) =
            entries
            |> List.map (fun entry ->
                factObject [
                    "guard", guardFact (guard entry.GuardId)
                    "reason", factValue entry.Reason
                    "disposition", factValue disposition
                ])
            |> factArray
        make "approvePlan" [
            "contract", contractFact task
            "workItems", task.WorkItems |> List.map workFact |> factArray
            "guards", task.Guards |> List.map guardFact |> factArray
            "notApplicable", exceptionFacts "notApplicable" exceptions.NotApplicable
            "waived", exceptionFacts "waived" exceptions.Waived
        ]
    | ReconcileContractDrift ReconciliationPlan.AcceptExternalContract ->
        make "acceptExternalContract" [
            "contract", contractFact task
            "recordedFingerprint", factValue task.ContractFingerprint
            "priorTextAvailable", factValue false
        ]
    | MarkGuardNotApplicable(id, _) -> make "markGuardNotApplicable" [ "guard", guardFact (guard id); "proposedDisposition", factValue "notApplicable" ]
    | WaiveGuard(id, _) -> make "waiveGuard" [ "guard", guardFact (guard id); "proposedDisposition", factValue "waived" ]
    | ResumeTask resolution ->
        make "resumeTask" [
            "blockingReport", factValue (task.Suspension |> Option.map _.ReportId |> Option.defaultValue "")
            "suspensionReason", factValue (task.Suspension |> Option.map _.Reason |> Option.defaultValue "")
            "resolution", factValue resolution
        ]
    | ReclassifyTask proposed ->
        let kind value =
            match value with
            | Execution -> "execution"
            | Research -> "research"
        let capabilities =
            match request.Capabilities with
            | None -> factObject [ "available", factValue false ]
            | Some resolved ->
                factObject (
                    [
                        "available", factValue true
                        "targetRequired", factStrings resolved.TargetRequired
                        "currentAvailable", factValue resolved.CurrentRequired.IsSome
                    ]
                    @ (resolved.CurrentRequired
                       |> Option.map (fun current -> [
                           "currentRequired", factStrings current
                           "removed", removedValues current resolved.TargetRequired |> factStrings
                           "added", removedValues resolved.TargetRequired current |> factStrings
                       ])
                       |> Option.defaultValue [])
                )
        make "reclassifyTask" [
            "currentKind", factValue (kind task.Kind)
            "proposedKind", factValue (kind (Option.defaultValue task.Kind proposed.Kind))
            "currentProfile", factValue task.Profile
            "proposedProfile", factValue (Option.defaultValue task.Profile proposed.Profile)
            "reason", factValue proposed.Reason
            "capabilities", capabilities
            "retainedGuards", task.Guards |> List.map guardFact |> factArray
            "newGuards", request.GuardAdditions |> List.map guardFact |> factArray
        ]
    | _ -> make "unsupported" []

let facts (request: TrustedDecisionRequest) : JsonNode =
    let result = factsCore request
    let rec literals path (node: JsonNode) =
        match node with
        | :? JsonObject as fields ->
            fields
            |> Seq.collect (fun field ->
                let name = field.Key.Replace("~", "~0").Replace("/", "~1")
                literals (path + "/" + name) field.Value)
            |> Seq.toList
        | :? JsonArray as entries ->
            entries
            |> Seq.mapi (fun index entry -> literals (path + "/" + string index) entry)
            |> Seq.collect id
            |> Seq.toList
        | :? JsonValue as value ->
            match value.TryGetValue<string>() with
            | true, text when not (isNull text) ->
                let literal = oneLine text
                if literal = text.Replace("\\", "\\\\") then
                    []
                else
                    [ factObject [ "path", factValue path; "literal", factValue literal ] ]
            | _ -> []
        | _ -> []
    let distinctions = literals "" result
    if not distinctions.IsEmpty then
        (result :?> JsonObject)["literals"] <- factArray distinctions
    result

let compact (request: TrustedDecisionRequest) : string =
    let action =
        match request.Canonical with
        | ApprovePlan _ -> "Approve the execution plan"
        | ApplyContractPatch(patch, _) ->
            match patch with
            | ContractPatch.SetObjective _ -> "Approve the objective change"
            | ContractPatch.SetScope _ -> "Approve the scope change"
            | ContractPatch.SetNonGoals _ -> "Approve the non-goals change"
            | ContractPatch.UpdateAcceptanceCriterion(target, _) -> $"Approve the change of acceptance criterion {oneLine target}"
            | ContractPatch.RemoveAcceptanceCriterion target -> $"Approve the removal of acceptance criterion {oneLine target}"
            | ContractPatch.UpdateWorkItem(target, _) -> $"Approve the title change of work item {oneLine target}"
            | ContractPatch.RemoveWorkItem target -> $"Approve the removal of work item {oneLine target}"
            | ContractPatch.SetDependencies(target, _) -> $"Approve the dependency change of work item {oneLine target}"
            | ContractPatch.AddAcceptanceCriterion _
            | ContractPatch.AddGuard _
            | ContractPatch.RemoveGuard _
            | ContractPatch.AddWorkItem _ -> "Approve the contract change"
        | ReconcileContractDrift _ -> "Accept the externally edited contract"
        | ReclassifyTask _ -> "Approve the reclassification"
        | MarkGuardNotApplicable(target, _) -> $"Approve marking guard {oneLine target} not applicable"
        | WaiveGuard(target, _) -> $"Approve waiving guard {oneLine target}"
        | ResumeTask _ ->
            match request.Task.Suspension with
            | Some suspension -> $"Confirm blocking report {oneLine suspension.ReportId} is resolved and approve resuming the task"
            | None -> "Approve resuming the suspended task"
        | _ -> $"Approve {oneLine request.Operation}"

    $"{action} for {oneLine request.TaskId}?"

let message (root: string) (request: TrustedDecisionRequest) : string =
    match request.Canonical with
    | ApprovePlan _
    | ReconcileContractDrift ReconciliationPlan.AcceptExternalContract -> compact request
    | _ -> nativeBody root request + "\n\nApprove this change?"

// The root distinguishes otherwise identical task state in different workspaces.
let fingerprint (root: string) (request: TrustedDecisionRequest) : string =
    let normalizedRoot =
        Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
    [ "preview"; normalizedRoot; request.Binding ]
    |> List.map (fun part -> $"{part.Length}:{part}")
    |> String.concat "|"
    |> Encoding.UTF8.GetBytes
    |> SHA256.HashData
    |> Convert.ToHexStringLower
