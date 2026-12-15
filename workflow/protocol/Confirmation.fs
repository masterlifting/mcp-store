module internal WorkflowConfirmation

open System
open System.Globalization
open System.IO
open System.Security.Cryptography
open System.Text
open DiffPlex
open Workflow

// Detailed is the native prompt: model text is stripped of control and format characters.
// Exact is the preview: every character is preserved, invisible ones as escapes.
type private Fidelity =
    | Detailed
    | Exact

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

let private isInvisible (character: char) =
    Char.IsWhiteSpace character
    || isDefaultIgnorable (int character)
    || (match Char.GetUnicodeCategory character with
        | UnicodeCategory.Control
        | UnicodeCategory.Format
        | UnicodeCategory.LineSeparator
        | UnicodeCategory.ParagraphSeparator
        | UnicodeCategory.SpaceSeparator
        | UnicodeCategory.PrivateUse
        | UnicodeCategory.OtherNotAssigned
        | UnicodeCategory.Surrogate -> true
        | _ -> false)

let private isInvisibleScalar (scalar: Rune) =
    Rune.IsWhiteSpace scalar
    || isDefaultIgnorable scalar.Value
    || (match Rune.GetUnicodeCategory scalar with
        | UnicodeCategory.Control
        | UnicodeCategory.Format
        | UnicodeCategory.LineSeparator
        | UnicodeCategory.ParagraphSeparator
        | UnicodeCategory.SpaceSeparator
        | UnicodeCategory.PrivateUse
        | UnicodeCategory.OtherNotAssigned -> true
        | _ -> false)

// The backslash, the line feed and every non-printing or default-ignorable character become an escape, and
// a space stays literal only between two other characters. A line feed escape is followed by a cosmetic
// line break when breakLines is set. Other combining marks stay literal; they render with their base.
// A BMP character or an unpaired surrogate is \uXXXX; a non-printing supplementary scalar is \UXXXXXXXX.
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

let private oneLine (fidelity: Fidelity) (text: string) =
    match fidelity with
    | Detailed -> (clean text).Replace('\n', ' ')
    | Exact -> escape false text

// Indentation keeps multi-line model text visibly inside its value block.
let private indented (fidelity: Fidelity) (text: string) =
    let lines =
        match fidelity with
        | Detailed -> (clean text).Split('\n')
        | Exact -> (escape true text).Split('\n')

    lines |> Array.map (fun line -> "  " + line) |> String.concat "\n"

// A blank value takes one line so empty sections do not push the confirmation off screen.
let private value (fidelity: Fidelity) (label: string) (text: string) =
    let blank =
        match fidelity with
        | Detailed -> String.IsNullOrWhiteSpace(clean text)
        | Exact -> text = ""

    if blank then [ ""; label + ": (none)" ] else [ ""; label + ":"; indented fidelity text ]

let private change (fidelity: Fidelity) (label: string) (current: string) (next: string) =
    value fidelity ("Current " + label) current @ value fidelity ("New " + label) next

let private items (fidelity: Fidelity) (label: string) (entries: string list) =
    let body =
        if entries.IsEmpty then
            [ "  (none)" ]
        else
            entries |> List.map (fun entry -> "  - " + oneLine fidelity entry)

    "" :: label + ":" :: body

let private warning (text: string) = [ ""; "Warning: " + text ]

let private visible (fidelity: Fidelity) (fragment: string) =
    match fidelity with
    | Exact -> escape false fragment
    | Detailed ->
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
            oneLine Detailed fragment

let private textDelta (fidelity: Fidelity) (label: string) (current: string) (next: string) : string list =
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
               [ if block.DeleteCountA > 0 then $"  - removed: \"{visible fidelity (removed block)}\""
                 if block.InsertCountB > 0 then $"  + added: \"{visible fidelity (added block)}\"" ])
           |> Seq.toList)

// The preview adds both complete values to the changed words so nothing material is left out.
let private textChange (fidelity: Fidelity) (label: string) (current: string) (next: string) =
    textDelta fidelity label current next
    @ (match fidelity with
       | Exact -> change fidelity (label.ToLowerInvariant()) current next
       | Detailed -> [])

let private producerDetails fidelity producerRole independent =
    let role =
        match producerRole with
        | Some producerRole -> $", produced by role {oneLine fidelity producerRole}"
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

let private guardLines (fidelity: Fidelity) (task: TaskModel) (guard: Guard) =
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
            $"Requires: {requirement.MinimumCount} evidence of kind {oneLine fidelity (evidenceKindToString requirement.Kind)}{producerDetails fidelity requirement.ProducerRole requirement.RequireIndependentProducer}"
        | ChecklistRequired mandate ->
            $"Requires a registered checklist of mandate {oneLine fidelity (evidenceKindToString mandate)} before start and current results before completion"

    [ $"Guard: {oneLine fidelity guard.Id}"; $"Applies to: {oneLine fidelity target}, {checkpoint}"; requires ]

let private guardDetails (fidelity: Fidelity) (task: TaskModel) (id: string) =
    match task.Guards |> List.tryFind (fun guard -> guard.Id = id) with
    | None -> [ $"Guard: {oneLine fidelity id}" ]
    | Some guard -> guardLines fidelity task guard

// Question, task, then the operation-specific body; warnings are separate lines before the closing question.
let private render (fidelity: Fidelity) (root: string) (task: TaskModel) (question: string) (body: string list) =
    let project = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))

    let closing =
        match fidelity with
        | Detailed -> [ ""; "Approve this change?" ]
        | Exact -> []

    [ [ question; $"Project: {oneLine fidelity project}"; $"{oneLine fidelity task.Id} - {oneLine fidelity task.Title}" ]
      body
      closing ]
    |> List.concat
    |> String.concat "\n"

let private contractLines (task: TaskModel) =
    let criteria =
        task.AcceptanceCriteria |> List.map (fun criterion -> $"{criterion.Id}: {criterion.Text}")

    value Exact "Objective" task.Objective
    @ value Exact "Scope" task.Scope
    @ value Exact "Non-goals" task.NonGoals
    @ items Exact "Acceptance criteria" criteria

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
                ", depends on " + (entry.DependsOn |> List.map (oneLine Exact) |> String.concat ", ")

        let line =
            String.replicate (depth + 1) "  "
            + $"- {oneLine Exact entry.Id} - {oneLine Exact entry.Title} [{stateText entry.State}{dependencies}]"

        line :: workItemTree (depth + 1) entry.Children)

let private guardPolicyLines (task: TaskModel) (guard: Guard) =
    let disposition =
        match guard.Disposition with
        | GuardDisposition.Applicable -> "applicable"
        | GuardDisposition.NotApplicable _ -> "not applicable"
        | GuardDisposition.Waived _ -> "waived"

    guardLines Exact task guard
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
            guardDetails Exact task entry.GuardId
            @ [ $"Reason: {oneLine Exact entry.Reason}"; $"Consequence: {consequence}" ]
            |> List.mapi (fun index line -> (if index = 0 then "  - " else "    ") + line))

    "" :: heading :: (if entries.IsEmpty then [ "  (none)" ] else body)

let private planMessage (root: string) (task: TaskModel) (exceptions: PlanExceptions) =
    render
        Exact
        root
        task
        $"Approve the execution plan for {oneLine Exact task.Id}?"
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
        Exact
        root
        task
        $"Accept the externally edited contract for {oneLine Exact task.Id}?"
        ([ ""
           $"Recorded contract fingerprint: {oneLine Exact task.ContractFingerprint}"
           "The previously recorded contract text is unavailable; only its fingerprint is kept."
           ""
           "Current contract text:" ]
         @ contractLines task
         @ warning "accepting records the current contract text above as the task contract.")

let private patchMessage (fidelity: Fidelity) (root: string) (task: TaskModel) (patch: ContractPatch) =
    let render = render fidelity root task

    match patch with
    | ContractPatch.SetObjective text -> render "Update task objective?" (textChange fidelity "Objective" task.Objective text)
    | ContractPatch.SetScope text -> render "Update task scope?" (textChange fidelity "Scope" task.Scope text)
    | ContractPatch.SetNonGoals text -> render "Update task non-goals?" (textChange fidelity "Non-goals" task.NonGoals text)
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
            ([ $"Criterion: {oneLine fidelity id}" ]
             @ textChange fidelity "Text" (criterionText task id) text
             @ (if verified then warning "the criterion is verified; changing its text returns it to pending." else []))
    | ContractPatch.RemoveAcceptanceCriterion id ->
        render
            "Remove acceptance criterion?"
            ([ $"Criterion: {oneLine fidelity id}" ]
             @ value fidelity "Text" (criterionText task id)
             @ warning "the criterion is removed from the task contract and from work item references.")
    | ContractPatch.UpdateWorkItem (id, title) ->
        let current =
            match findWorkItem id task.WorkItems with
            | Some entry -> entry.Title
            | None -> "(not found)"

        render "Update work item title?" ([ $"Work item: {oneLine fidelity id}" ] @ textChange fidelity "Title" current title)
    | ContractPatch.RemoveWorkItem id ->
        render
            "Remove work item?"
            ([ $"Work item: {workItemLabel task id |> oneLine fidelity}" ]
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
            "Change work item dependencies?"
            ([ $"Work item: {workItemLabel task id |> oneLine fidelity}" ]
             @ (if removed.IsEmpty then [] else items fidelity "Removed dependencies" (removed |> ordinal))
             @ (if added.IsEmpty then [] else items fidelity "Added dependencies" (added |> ordinal))
             @ (match fidelity with
                | Exact -> items fidelity "Current dependencies" (current |> ordinal) @ items fidelity "New dependencies" (dependencies |> ordinal)
                | Detailed -> [])
             @ (if removed.IsEmpty then [] else warning ("removes dependencies: " + (removed |> List.map (oneLine fidelity) |> String.concat ", ") + ".")))
    // These patches never require trusted confirmation.
    | ContractPatch.RemoveGuard _
    | ContractPatch.AddAcceptanceCriterion _
    | ContractPatch.AddGuard _
    | ContractPatch.AddWorkItem _ -> render "Apply this contract change?" []

// operation names a command that never requires trusted confirmation; it is only a diagnostic label.
let private body
    (fidelity: Fidelity)
    (root: string)
    (operation: string)
    (task: TaskModel)
    (guardAdditions: Guard list)
    (capabilities: ProfileCapabilities option)
    (command: TaskCommand)
    : string =
    match command with
    | RegisterChecklist _
    | RecordChecklistResults _
    | ChecklistRegistered _
    | ChecklistResultsRecorded _
    | EstablishChangeBaseline _
    | ChangeBaselineEstablished _
    | RecordReview _
    | ReviewRecorded _ -> operation
    | ApprovePlan exceptions ->
        match fidelity with
        | Detailed -> $"Approve the execution plan for {oneLine Detailed task.Id}?"
        | Exact -> planMessage root task exceptions
    | ApplyContractPatch (patch, _) -> patchMessage fidelity root task patch
    | ReconcileContractDrift ReconciliationPlan.AcceptExternalContract ->
        match fidelity with
        | Detailed -> $"Accept the externally edited contract for {oneLine Detailed task.Id}?"
        | Exact -> externalContractMessage root task
    | ReclassifyTask request ->
        let kind (candidate: Kind) =
            match candidate with
            | Execution -> "execution"
            | Research -> "research"

        // Only the preview carries origin, policies and disposition; the detailed prompt is unchanged.
        let added (guard: Guard) =
            match fidelity with
            | Exact -> guardPolicyLines task guard
            | Detailed -> guardLines Detailed task guard

        // The authority check weakens on a kind change or a dropped required capability; the preview names both.
        let capabilityLines =
            match capabilities with
            | None -> [ ""; "Required capabilities: unavailable (the target profile is not resolved)." ]
            | Some resolved ->
                let listed (label: string) (names: string list) = items Exact label (names |> List.sortWith (fun a b -> String.CompareOrdinal(a, b)))

                match resolved.CurrentRequired with
                | None ->
                    [ ""; "Current profile: unavailable in the registry, so the change counts as weakening." ]
                    @ listed "New profile requires" resolved.TargetRequired
                | Some currentRequired ->
                    let removed = currentRequired |> List.filter (fun name -> not (List.contains name resolved.TargetRequired))
                    let gained = resolved.TargetRequired |> List.filter (fun name -> not (List.contains name currentRequired))

                    listed "Current profile requires" currentRequired
                    @ listed "New profile requires" resolved.TargetRequired
                    @ listed "Required capabilities removed" removed
                    @ listed "Required capabilities added" gained

        let guardLinesExact =
            items Exact "Existing guards retained" (task.Guards |> List.map _.Id)
            @ [ ""; "Guards newly materialized:" ]
            @ (if guardAdditions.IsEmpty then [ "  (none)" ] else guardAdditions |> List.collect added)

        render
            fidelity
            root
            task
            "Reclassify task?"
            ((if request.Kind |> Option.exists ((<>) task.Kind) then change fidelity "kind" (kind task.Kind) (request.Kind |> Option.defaultValue task.Kind |> kind) else [])
             @ (if request.Profile |> Option.exists ((<>) task.Profile) then change fidelity "profile" task.Profile (request.Profile |> Option.defaultValue task.Profile) else [])
             @ value fidelity "Reason" request.Reason
             @ (match fidelity with
                | Exact -> capabilityLines @ guardLinesExact
                | Detailed -> if guardAdditions.IsEmpty then [] else [ ""; "Guards added:" ] @ (guardAdditions |> List.collect added))
             @ warning "this reclassification weakens the task's requirements.")
    | MarkGuardNotApplicable (id, _) ->
        render
            fidelity
            root
            task
            "Mark guard not applicable?"
            (guardDetails fidelity task id @ warning "the guard will no longer be required for this task.")
    | WaiveGuard (id, _) ->
        render fidelity root task "Waive guard?" (guardDetails fidelity task id @ warning "the guard's requirement will be waived.")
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
    | CompleteTask _ -> render fidelity root task $"Apply {oneLine fidelity operation}?" []

// The default native prompt carries the details itself.
let message (root: string) (request: TrustedDecisionRequest) : string =
    body Detailed root request.Operation request.Task request.GuardAdditions request.Capabilities request.Command

// The authoritative content a consumer displays before it supplies the fingerprint of what it displayed.
let preview (root: string) (request: TrustedDecisionRequest) : string =
    body Exact root request.Operation request.Task request.GuardAdditions request.Capabilities request.Command

// Any change to a bound fact or to the displayed text changes the fingerprint; nothing is stored.
let fingerprint (root: string) (request: TrustedDecisionRequest) : string =
    [ "preview"; request.Binding; preview root request ]
    |> List.map (fun part -> $"{part.Length}:{part}")
    |> String.concat "|"
    |> Encoding.UTF8.GetBytes
    |> SHA256.HashData
    |> Convert.ToHexStringLower

// Names the action only; the displayed preview carries the content.
let compact (request: TrustedDecisionRequest) : string =
    let plain = oneLine Detailed

    let action =
        match request.Command with
        | ApprovePlan _ -> "Approve the execution plan"
        | ApplyContractPatch (patch, _) ->
            match patch with
            | ContractPatch.SetObjective _ -> "Approve the objective change"
            | ContractPatch.SetScope _ -> "Approve the scope change"
            | ContractPatch.SetNonGoals _ -> "Approve the non-goals change"
            | ContractPatch.UpdateAcceptanceCriterion (target, _) -> $"Approve the change of acceptance criterion {plain target}"
            | ContractPatch.RemoveAcceptanceCriterion target -> $"Approve the removal of acceptance criterion {plain target}"
            | ContractPatch.UpdateWorkItem (target, _) -> $"Approve the title change of work item {plain target}"
            | ContractPatch.RemoveWorkItem target -> $"Approve the removal of work item {plain target}"
            | ContractPatch.SetDependencies (target, _) -> $"Approve the dependency change of work item {plain target}"
            | ContractPatch.AddAcceptanceCriterion _
            | ContractPatch.AddGuard _
            | ContractPatch.RemoveGuard _
            | ContractPatch.AddWorkItem _ -> "Approve the contract change"
        | ReconcileContractDrift _ -> "Accept the externally edited contract"
        | ReclassifyTask _ -> "Approve the reclassification"
        | MarkGuardNotApplicable (target, _) -> $"Approve marking guard {plain target} not applicable"
        | WaiveGuard (target, _) -> $"Approve waiving guard {plain target}"
        | _ -> $"Approve {plain request.Operation}"

    $"{action} for {plain request.TaskId}?"
