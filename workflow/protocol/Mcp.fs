module WorkflowMcp

// Native MCP transport for the Workflow producer. The host owns only the
// JSON-RPC/DTO boundary; all task semantics, CAS, persistence, and path safety
// remain in Workflow.

open System
open System.IO
open System.Security.Cryptography
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open System.Collections.Concurrent
open System.Threading
open System.Threading.Tasks
open Common.CE
open Workflow
open WorkflowAdapter

[<Literal>]
let ProtocolVersion = "2024-11-05"

[<Literal>]
let AcceptedClientProtocolVersion = "2025-11-25"

let private invalid message : Result<'a, string> = Error message

let private objectProperties label (element: JsonElement) allowed required =
    if element.ValueKind <> JsonValueKind.Object then
        invalid $"{label} must be an object"
    else
        let properties = element.EnumerateObject() |> Seq.toList
        let names = properties |> List.map _.Name
        let duplicates = names |> List.groupBy id |> List.tryFind (fun (_, values) -> values.Length > 1)

        match duplicates with
        | Some (name, _) -> invalid $"{label} contains duplicate property '{name}'"
        | None ->
            match names |> List.tryFind (fun name -> not (List.contains name allowed)) with
            | Some name -> invalid $"{label} contains unknown property '{name}'"
            | None ->
                match required |> List.tryFind (fun name -> not (List.contains name names)) with
                | Some name -> invalid $"{label} is missing property '{name}'"
                | None -> Ok element

let private property name (element: JsonElement) =
    match element.EnumerateObject() |> Seq.tryFind (fun item -> item.Name = name) with
    | Some item -> Some item.Value
    | None -> None

let private requiredString label name element =
    match property name element with
    | None -> invalid $"{label} is missing property '{name}'"
    | Some value when value.ValueKind <> JsonValueKind.String -> invalid $"property '{name}' must be a string"
    | Some value ->
        let text = value.GetString()
        if isNull text then invalid $"property '{name}' must be a string" else Ok text

let private optionalString label name element =
    match property name element with
    | None -> Ok None
    | Some value when value.ValueKind <> JsonValueKind.String -> invalid $"property '{name}' must be a string"
    | Some value ->
        let text = value.GetString()
        if isNull text then invalid $"property '{name}' must be a string" else Ok(Some text)

let private requiredInteger label name element =
    match property name element with
    | None -> invalid $"{label} is missing property '{name}'"
    | Some value when value.ValueKind <> JsonValueKind.Number -> invalid $"property '{name}' must be an integer"
    | Some value ->
        match value.TryGetInt32() with
        | true, number -> Ok number
        | false, _ -> invalid $"property '{name}' must be a 32-bit integer"

let private optionalInteger name element defaultValue =
    match property name element with
    | None -> Ok defaultValue
    | Some value when value.ValueKind <> JsonValueKind.Number -> invalid $"property '{name}' must be an integer"
    | Some value ->
        match value.TryGetInt32() with
        | true, number -> Ok number
        | false, _ -> invalid $"property '{name}' must be a 32-bit integer"

let private optionalBoolean name element defaultValue =
    match property name element with
    | None -> Ok defaultValue
    | Some value when value.ValueKind = JsonValueKind.True -> Ok true
    | Some value when value.ValueKind = JsonValueKind.False -> Ok false
    | Some _ -> invalid $"property '{name}' must be a boolean"

let private requiredArray label name element =
    match property name element with
    | None -> invalid $"{label} is missing property '{name}'"
    | Some value when value.ValueKind <> JsonValueKind.Array -> invalid $"property '{name}' must be an array"
    | Some value -> Ok(value.EnumerateArray() |> Seq.toList)

let private optionalArray name element =
    match property name element with
    | None -> Ok []
    | Some value when value.ValueKind <> JsonValueKind.Array -> invalid $"property '{name}' must be an array"
    | Some value -> Ok(value.EnumerateArray() |> Seq.toList)

let private pathComparison =
    if OperatingSystem.IsWindows() then StringComparison.OrdinalIgnoreCase else StringComparison.Ordinal

let private normalizePath (path: string) =
    let fullPath = Path.GetFullPath path
    let root = Path.GetPathRoot fullPath

    if fullPath.Length > root.Length then
        fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
    else
        fullPath

let private pathIsWithin (root: string) (candidate: string) =
    let prefix =
        if root.EndsWith(string Path.DirectorySeparatorChar, StringComparison.Ordinal)
           || root.EndsWith(string Path.AltDirectorySeparatorChar, StringComparison.Ordinal) then
            root
        else
            root + string Path.DirectorySeparatorChar

    candidate.Equals(root, pathComparison)
    || candidate.StartsWith(prefix, pathComparison)

let private isReparsePoint (path: string) =
    (File.Exists path || Directory.Exists path)
    && (File.GetAttributes path).HasFlag FileAttributes.ReparsePoint

// runtime.json declares workingDirectory=repository, so the process directory
// is the trusted workspace anchor; projectRoot remains model-controlled input.
let private trustedWorkspaceRoot = normalizePath Environment.CurrentDirectory

let private validateProjectRoot (root: string) : Result<string, string> =
    if String.IsNullOrWhiteSpace root then
        invalid "projectRoot must be a non-empty path"
    else
        try
            let candidate = normalizePath root

            if not (Directory.Exists candidate) then
                invalid $"project root does not exist: {candidate}"
            elif not (pathIsWithin trustedWorkspaceRoot candidate) then
                invalid $"project root is outside the trusted workspace: {candidate}"
            elif isReparsePoint trustedWorkspaceRoot then
                invalid "trusted workspace must not be a reparse point"
            else
                let mutable directory = DirectoryInfo candidate
                let mutable reparse = None

                while not (isNull directory)
                      && not ((normalizePath directory.FullName).Equals(trustedWorkspaceRoot, pathComparison)) do
                    if directory.Exists && directory.Attributes.HasFlag FileAttributes.ReparsePoint then
                        reparse <- Some directory.FullName

                    directory <- directory.Parent

                if isNull directory then
                    invalid $"project root is outside the trusted workspace: {candidate}"
                elif reparse.IsSome then
                    invalid $"project root must not traverse a reparse point: {reparse.Value}"
                else
                    Ok candidate
        with
        | :? IOException -> invalid "projectRoot is not a valid path"
        | :? UnauthorizedAccessException -> invalid "projectRoot is not a valid path"
        | :? ArgumentException -> invalid "projectRoot is not a valid path"
        | :? NotSupportedException -> invalid "projectRoot is not a valid path"

let private strings label (values: JsonElement list) =
    values
    |> List.map (fun (value: JsonElement) ->
        if value.ValueKind <> JsonValueKind.String then
            invalid $"{label} must contain only strings"
        else
            let text = value.GetString()
            if isNull text then invalid $"{label} must contain only strings" else Ok text)
    |> List.fold
        (fun state item ->
            result {
                let! values = state
                let! value = item
                return values @ [ value ]
            })
        (Ok [])

let private collectResults values =
    values
    |> List.fold
        (fun state item ->
            result {
                let! values = state
                let! value = item
                return values @ [ value ]
            })
        (Ok [])

let private parseKind value =
    match value with
    | "execution" -> Ok Execution
    | "research" -> Ok Research
    | _ -> invalid "kind must be 'execution' or 'research'"

let private parseCreateAcceptance element =
    result {
        let! item = objectProperties "acceptance criterion" element [ "id"; "text" ] [ "id"; "text" ]
        let! id = requiredString "acceptance criterion" "id" item
        let! text = requiredString "acceptance criterion" "text" item
        return id, text
    }

let rec private parseWorkSpec element =
    result {
        let! item = objectProperties "work item" element [ "id"; "title"; "children"; "dependsOn" ] [ "id"; "title"; "children" ]
        let! id = requiredString "work item" "id" item
        let! title = requiredString "work item" "title" item
        let! dependenciesJson = optionalArray "dependsOn" item
        let! dependsOn = strings "dependsOn" dependenciesJson
        let! childrenJson = requiredArray "work item" "children" item
        let! children = childrenJson |> List.map parseWorkSpec |> collectResults
        return { Id = id; Title = title; DependsOn = dependsOn; Children = children }
    }

let private parseCreate element =
    result {
        let! args = objectProperties "task_create arguments" element [ "projectRoot"; "taskId"; "title"; "kind"; "profile"; "acceptanceCriteria"; "workItems" ] [ "projectRoot"; "taskId"; "title"; "kind"; "acceptanceCriteria"; "workItems" ]
        let! rootText = requiredString "task_create arguments" "projectRoot" args
        let! root = validateProjectRoot rootText
        let! id = requiredString "task_create arguments" "taskId" args
        let! title = requiredString "task_create arguments" "title" args
        let! kindText = requiredString "task_create arguments" "kind" args
        let! kind = parseKind kindText
        let! profile = optionalString "task_create arguments" "profile" args
        let! acceptanceJson = requiredArray "task_create arguments" "acceptanceCriteria" args
        let! acceptance = acceptanceJson |> List.map parseCreateAcceptance |> collectResults
        let! workJson = requiredArray "task_create arguments" "workItems" args
        let! work = workJson |> List.map parseWorkSpec |> collectResults
        return CreateTask { Root = root; ProfileId = profile; Request = { Id = id; Title = title; Kind = kind; AcceptanceCriteria = acceptance; WorkItems = work } }
    }

let private parseDecisionRef name element =
    optionalString "command" name element |> Result.map (Option.map DecisionRef)

let private commandObject commandType element allowed required =
    objectProperties "task_apply command" element ("type" :: allowed) ("type" :: required)
    |> Result.bind (fun command ->
        requiredString "task_apply command" "type" command
        |> Result.bind (fun actual -> if actual = commandType then Ok command else invalid $"task_apply command type must be '{commandType}'"))

// A coverage guard carries its mandate in `kind`; it always requires exactly one complete record.
let private parseGuardRequirement
    (requirementText: string option)
    (kind: EvidenceKind)
    (minimumCount: int)
    (producerRole: string option)
    (independent: bool)
    : Result<GuardRequirement, string> =
    match requirementText with
    | None
    | Some CoverageWire.EvidenceRequired ->
        Ok(EvidenceRequired { Kind = kind; MinimumCount = minimumCount; ProducerRole = producerRole; RequireIndependentProducer = independent })
    | Some CoverageWire.CoverageRequired when minimumCount = 1 ->
        Ok(CoverageRequired { Mandate = kind; ProducerRole = producerRole; RequireIndependentProducer = independent })
    | Some CoverageWire.CoverageRequired -> invalid $"a {CoverageWire.CoverageRequired} guard has a fixed minimumCount of 1"
    | Some other -> invalid $"requirement '{other}' is not supported"

let private parseReceipt element =
    result {
        let label = "coverage receipt"
        let! receipt = objectProperties label element [ CoverageWire.Item; CoverageWire.ContentId; CoverageWire.Disposition; CoverageWire.Reason; CoverageWire.Findings ] [ CoverageWire.Item; CoverageWire.ContentId; CoverageWire.Disposition ]
        let! path = requiredString label CoverageWire.Item receipt
        let! contentId = requiredString label CoverageWire.ContentId receipt
        let! dispositionText = requiredString label CoverageWire.Disposition receipt
        let! reason = optionalString label CoverageWire.Reason receipt
        let! findingsJson = optionalArray CoverageWire.Findings receipt
        let! findings = strings CoverageWire.Findings findingsJson
        let! disposition =
            match dispositionText, reason with
            | CoverageWire.Reviewed, None -> Ok Reviewed
            | CoverageWire.Reviewed, Some _ -> invalid $"a {CoverageWire.Reviewed} receipt cannot carry a reason"
            | CoverageWire.NotApplicable, Some text -> Ok(NotApplicableItem text)
            | CoverageWire.NotApplicable, None -> invalid $"{CoverageCodes.reasonRequired}: {CoverageWire.NotApplicable} receipt '{path}' needs a reason"
            | _ -> invalid $"disposition must be '{CoverageWire.Reviewed}' or '{CoverageWire.NotApplicable}'"
        return ({ Item = path; ContentId = contentId; Disposition = disposition; Findings = findings }: CoverageReceipt)
    }

let private parseContractPatch element =
    result {
        let! typeObject =
            objectProperties
                "contract patch"
                element
                [ "type"; "id"; "text"; "target"; "checkpoint"; "kind"; CoverageWire.Requirement; "minimumCount"; "producerRole"; "independent"; "applicability"; "waiver"; "title"; "parentId"; "dependsOn" ]
                [ "type" ]
        let! patchType = requiredString "contract patch" "type" typeObject
        let! patch =
            match patchType with
            | "addAcceptanceCriterion"
            | "updateAcceptanceCriterion" ->
                objectProperties "contract patch" element [ "type"; "id"; "text" ] [ "type"; "id"; "text" ]
            | "addGuard" ->
                objectProperties
                    "contract patch"
                    element
                    [ "type"; "id"; "target"; "checkpoint"; "kind"; CoverageWire.Requirement; "minimumCount"; "producerRole"; "independent"; "applicability"; "waiver" ]
                    [ "type"; "id"; "target"; "checkpoint"; "kind" ]
            | "removeGuard"
            | "removeAcceptanceCriterion" ->
                objectProperties "contract patch" element [ "type"; "id" ] [ "type"; "id" ]
            | "setObjective"
            | "setScope"
            | "setNonGoals" ->
                objectProperties "contract patch" element [ "type"; "text" ] [ "type"; "text" ]
            | "addWorkItem" ->
                objectProperties "contract patch" element [ "type"; "id"; "title"; "parentId"; "dependsOn" ] [ "type"; "id"; "title" ]
            | "updateWorkItem" ->
                objectProperties "contract patch" element [ "type"; "id"; "title" ] [ "type"; "id"; "title" ]
            | "removeWorkItem" ->
                objectProperties "contract patch" element [ "type"; "id" ] [ "type"; "id" ]
            | "setDependencies" ->
                objectProperties "contract patch" element [ "type"; "id"; "dependsOn" ] [ "type"; "id"; "dependsOn" ]
            | _ -> invalid $"contract patch type '{patchType}' is not supported"

        match patchType with
        | "addAcceptanceCriterion" ->
            let! id = requiredString "contract patch" "id" patch
            let! text = requiredString "contract patch" "text" patch
            return ContractPatch.AddAcceptanceCriterion { Id = id; Text = text }
        | "addGuard" ->
            let! id = requiredString "contract patch" "id" patch
            let! targetText = requiredString "contract patch" "target" patch
            let! checkpointText = requiredString "contract patch" "checkpoint" patch
            let! kindText = requiredString "contract patch" "kind" patch
            let! target = parseGuardTarget targetText |> Result.mapError renderError
            let! checkpoint = parseGuardCheckpoint checkpointText |> Result.mapError renderError
            let! kind = parseEvidenceKind kindText |> Result.mapError renderError
            let! requirementText = optionalString "contract patch" CoverageWire.Requirement patch
            let! minimumCount = optionalInteger "minimumCount" patch 1
            let! producerRole = optionalString "contract patch" "producerRole" patch
            let! independent = optionalBoolean "independent" patch false
            let! requirement = parseGuardRequirement requirementText kind minimumCount producerRole independent
            let! applicabilityText = optionalString "contract patch" "applicability" patch
            let! waiverText = optionalString "contract patch" "waiver" patch
            let! applicability = applicabilityText |> Option.map parseApplicability |> Option.defaultValue (Ok Always) |> Result.mapError renderError
            let! waiver = waiverText |> Option.map parseWaiver |> Option.defaultValue (Ok NotWaivable) |> Result.mapError renderError
            return ContractPatch.AddGuard { Id = id; Target = target; Checkpoint = checkpoint; Requirement = requirement; Applicability = applicability; Waiver = waiver }
        | "removeGuard" ->
            let! id = requiredString "contract patch" "id" patch
            return ContractPatch.RemoveGuard id
        | "updateAcceptanceCriterion" ->
            let! id = requiredString "contract patch" "id" patch
            let! text = requiredString "contract patch" "text" patch
            return ContractPatch.UpdateAcceptanceCriterion(id, text)
        | "removeAcceptanceCriterion" ->
            let! id = requiredString "contract patch" "id" patch
            return ContractPatch.RemoveAcceptanceCriterion id
        | "setObjective" ->
            let! text = requiredString "contract patch" "text" patch
            return ContractPatch.SetObjective text
        | "setScope" ->
            let! text = requiredString "contract patch" "text" patch
            return ContractPatch.SetScope text
        | "setNonGoals" ->
            let! text = requiredString "contract patch" "text" patch
            return ContractPatch.SetNonGoals text
        | "addWorkItem" ->
            let! id = requiredString "contract patch" "id" patch
            let! title = requiredString "contract patch" "title" patch
            let! parentId = optionalString "contract patch" "parentId" patch
            let! dependenciesJson = optionalArray "dependsOn" patch
            let! dependencies = strings "dependsOn" dependenciesJson
            return ContractPatch.AddWorkItem { Id = id; Title = title; ParentId = parentId; DependsOn = dependencies }
        | "updateWorkItem" ->
            let! id = requiredString "contract patch" "id" patch
            let! title = requiredString "contract patch" "title" patch
            return ContractPatch.UpdateWorkItem(id, title)
        | "removeWorkItem" ->
            let! id = requiredString "contract patch" "id" patch
            return ContractPatch.RemoveWorkItem id
        | "setDependencies" ->
            let! id = requiredString "contract patch" "id" patch
            let! dependenciesJson = requiredArray "contract patch" "dependsOn" patch
            let! dependencies = strings "dependsOn" dependenciesJson
            return ContractPatch.SetDependencies(id, dependencies)
        | _ -> return! invalid $"contract patch type '{patchType}' is not supported"
    }

let private parseCommand element =
    result {
        let! rawType = requiredString "task_apply command" "type" element
        match rawType with
        | "start" ->
            let! command = commandObject "start" element [ "workItemId" ] [ "workItemId" ]
            let! id = requiredString "task_apply command" "workItemId" command
            return StartWorkItem id
        | "complete-work" ->
            let! command = commandObject "complete-work" element [ "workItemId"; "result"; "evidenceRefs" ] [ "workItemId"; "result" ]
            let! id = requiredString "task_apply command" "workItemId" command
            let! resultText = requiredString "task_apply command" "result" command
            let! evidenceJson = optionalArray "evidenceRefs" command
            let! evidenceRefs = strings "evidenceRefs" evidenceJson
            return CompleteWorkItem(id, { Result = resultText; EvidenceRefs = evidenceRefs })
        | "wait" ->
            let! command = commandObject "wait" element [ "workItemId"; "resumeCondition" ] [ "workItemId"; "resumeCondition" ]
            let! id = requiredString "task_apply command" "workItemId" command
            let! condition = requiredString "task_apply command" "resumeCondition" command
            return WaitWorkItem(id, ResumeCondition condition)
        | "block" ->
            let! command = commandObject "block" element [ "workItemId"; "blocker" ] [ "workItemId"; "blocker" ]
            let! id = requiredString "task_apply command" "workItemId" command
            let! blocker = requiredString "task_apply command" "blocker" command
            return BlockWorkItem(id, Blocker blocker)
        | "resume" ->
            let! command = commandObject "resume" element [ "workItemId"; "observationRef" ] [ "workItemId" ]
            let! id = requiredString "task_apply command" "workItemId" command
            let! observation = optionalString "task_apply command" "observationRef" command
            return ResumeWorkItem(id, observation |> Option.map ObservationRef)
        | "rebind-owner" ->
            let! command = commandObject "rebind-owner" element [ "workItemId"; "role"; "agentId"; "reason" ] [ "workItemId"; "role"; "reason" ]
            let! id = requiredString "task_apply command" "workItemId" command
            let! role = requiredString "task_apply command" "role" command
            let! agentId = optionalString "task_apply command" "agentId" command
            let! reason = requiredString "task_apply command" "reason" command
            return RebindOwner(id, { Role = role; AgentId = agentId }, reason)
        | "add-evidence" ->
            let! command = commandObject "add-evidence" element [ "id"; "kind"; "source"; "summary"; "subject"; "producerRole"; "producerId"; "reference" ] [ "id"; "kind"; "source"; "summary" ]
            let! id = requiredString "task_apply command" "id" command
            let! kindText = requiredString "task_apply command" "kind" command
            let! kind = parseEvidenceKind kindText |> Result.mapError renderError
            let! source = requiredString "task_apply command" "source" command
            let! summary = requiredString "task_apply command" "summary" command
            let! subject = optionalString "task_apply command" "subject" command
            let! producerRole = optionalString "task_apply command" "producerRole" command
            let! producerId = optionalString "task_apply command" "producerId" command
            let! reference = optionalString "task_apply command" "reference" command
            return AddEvidence { Id = id; Kind = kind; Source = EvidenceSource source; Subject = subject; ProducerRole = producerRole; ProducerId = producerId; Reference = reference; Summary = summary }
        | "supersede-evidence" ->
            let! command = commandObject "supersede-evidence" element [ "evidenceId"; "reason" ] [ "evidenceId"; "reason" ]
            let! id = requiredString "task_apply command" "evidenceId" command
            let! reason = requiredString "task_apply command" "reason" command
            return SupersedeEvidence(id, reason)
        | "verify" ->
            let! command = commandObject "verify" element [ "acceptanceId"; "evidenceRefs" ] [ "acceptanceId"; "evidenceRefs" ]
            let! id = requiredString "task_apply command" "acceptanceId" command
            let! refsJson = requiredArray "task_apply command" "evidenceRefs" command
            let! refs = strings "evidenceRefs" refsJson
            return VerifyAcceptanceCriterion(id, refs)
        | "add-guard" ->
            let! command = commandObject "add-guard" element [ "id"; "target"; "checkpoint"; "kind"; CoverageWire.Requirement; "minimumCount"; "producerRole"; "independent"; "applicability"; "waiver" ] [ "id"; "target"; "checkpoint"; "kind" ]
            let! id = requiredString "task_apply command" "id" command
            let! targetText = requiredString "task_apply command" "target" command
            let! checkpointText = requiredString "task_apply command" "checkpoint" command
            let! kindText = requiredString "task_apply command" "kind" command
            let! target = parseGuardTarget targetText |> Result.mapError renderError
            let! checkpoint = parseGuardCheckpoint checkpointText |> Result.mapError renderError
            let! kind = parseEvidenceKind kindText |> Result.mapError renderError
            let! requirementText = optionalString "task_apply command" CoverageWire.Requirement command
            let! minimumCount = optionalInteger "minimumCount" command 1
            let! producerRole = optionalString "task_apply command" "producerRole" command
            let! independent = optionalBoolean "independent" command false
            let! requirement = parseGuardRequirement requirementText kind minimumCount producerRole independent
            let! applicabilityText = optionalString "task_apply command" "applicability" command
            let! waiverText = optionalString "task_apply command" "waiver" command
            let! applicability = applicabilityText |> Option.map parseApplicability |> Option.defaultValue (Ok Always) |> Result.mapError renderError
            let! waiver = waiverText |> Option.map parseWaiver |> Option.defaultValue (Ok NotWaivable) |> Result.mapError renderError
            return AddGuard { Id = id; Target = target; Checkpoint = checkpoint; Requirement = requirement; Applicability = applicability; Waiver = waiver }
        | "track-changes" ->
            let! command = commandObject "track-changes" element [ CoverageWire.BaseRef; CoverageWire.Includes ] []
            let! baseRef = optionalString "task_apply command" CoverageWire.BaseRef command
            let! includesJson = optionalArray CoverageWire.Includes command
            let! includes = strings CoverageWire.Includes includesJson
            return TrackChanges { BaseRef = baseRef; Includes = includes }
        | "record-coverage" ->
            let! command = commandObject "record-coverage" element [ CoverageWire.Mandate; CoverageWire.BindingId; CoverageWire.SnapshotId; CoverageWire.ProducerRole; CoverageWire.ProducerId; CoverageWire.Receipts ] [ CoverageWire.Mandate; CoverageWire.BindingId; CoverageWire.SnapshotId; CoverageWire.Receipts ]
            let! mandateText = requiredString "task_apply command" CoverageWire.Mandate command
            let! mandate = parseEvidenceKind mandateText |> Result.mapError renderError
            let! bindingId = requiredString "task_apply command" CoverageWire.BindingId command
            let! snapshotId = requiredString "task_apply command" CoverageWire.SnapshotId command
            let! producerRole = optionalString "task_apply command" CoverageWire.ProducerRole command
            let! producerId = optionalString "task_apply command" CoverageWire.ProducerId command
            let! receiptsJson = requiredArray "task_apply command" CoverageWire.Receipts command
            let! receipts = receiptsJson |> List.map parseReceipt |> collectResults
            return RecordCoverage { Mandate = mandate; BindingId = bindingId; SnapshotId = snapshotId; ProducerRole = producerRole; ProducerId = producerId; Receipts = receipts }
        | "mark-not-applicable" ->
            let! command = commandObject "mark-not-applicable" element [ "guardId"; "decisionRef" ] [ "guardId" ]
            let! id = requiredString "task_apply command" "guardId" command
            let! reference = parseDecisionRef "decisionRef" command
            return MarkGuardNotApplicable(id, reference)
        | "waive-guard" ->
            let! command = commandObject "waive-guard" element [ "guardId"; "decisionRef" ] [ "guardId" ]
            let! id = requiredString "task_apply command" "guardId" command
            let! reference = parseDecisionRef "decisionRef" command
            return WaiveGuard(id, reference)
        | "add-decision" ->
            let! command = commandObject "add-decision" element [ "kind"; "targets"; "rationale" ] [ "kind"; "targets"; "rationale" ]
            let! kindText = requiredString "task_apply command" "kind" command
            let! kind = parseDecisionKind kindText |> Result.mapError renderError
            let! targetsJson = requiredArray "task_apply command" "targets" command
            let! targetsText = strings "targets" targetsJson
            let! targets = targetsText |> List.map parseDecisionTarget |> List.map (Result.mapError renderError) |> collectResults
            let! rationale = requiredString "task_apply command" "rationale" command
            return AddDecision { Kind = kind; Targets = targets; Rationale = rationale }
        | "add-question" ->
            let! command = commandObject "add-question" element [ "id"; "text"; "impact" ] [ "id"; "text"; "impact" ]
            let! id = requiredString "task_apply command" "id" command
            let! text = requiredString "task_apply command" "text" command
            let! impactText = requiredString "task_apply command" "impact" command
            let! impact = parseQuestionImpact impactText |> Result.mapError renderError
            return AddQuestion { Id = id; Text = text; Impact = impact }
        | "resolve-question" ->
            let! command = commandObject "resolve-question" element [ "questionId"; "decisionRef" ] [ "questionId"; "decisionRef" ]
            let! id = requiredString "task_apply command" "questionId" command
            let! reference = requiredString "task_apply command" "decisionRef" command
            return ResolveQuestion(id, DecisionRef reference)
        | "reopen" ->
            let! command = commandObject "reopen" element [ "reason"; "targets"; "decisionRef" ] [ "reason"; "targets" ]
            let! reason = requiredString "task_apply command" "reason" command
            let! targetsJson = requiredArray "task_apply command" "targets" command
            let! targetsText = strings "targets" targetsJson
            let! targets = targetsText |> List.map parseReopenTarget |> List.map (Result.mapError renderError) |> collectResults
            let! decisionRef = parseDecisionRef "decisionRef" command
            return ReopenTask { Reason = reason; DecisionRef = decisionRef; Targets = targets }
        | "apply-contract-patch" ->
            let! command = commandObject "apply-contract-patch" element [ "patch"; "decisionRef" ] [ "patch" ]
            let! patchJson = match property "patch" command with Some value -> Ok value | None -> invalid "task_apply command is missing property 'patch'"
            let! patch = parseContractPatch patchJson
            let! decisionRef = parseDecisionRef "decisionRef" command
            return ApplyContractPatch(patch, decisionRef)
        | "reconcile-contract-drift" ->
            let! command = commandObject "reconcile-contract-drift" element [ "plan" ] [ "plan" ]
            let! planJson = match property "plan" command with Some value -> Ok value | None -> invalid "task_apply command is missing property 'plan'"
            let! typeObject =
                objectProperties
                    "reconciliation plan"
                    planJson
                    [ "type"; "objective"; "scope"; "nonGoals"; "acceptanceCriteria" ]
                    [ "type" ]
            let! planType = requiredString "reconciliation plan" "type" typeObject
            let! planObject =
                match planType with
                | "acceptExternalContract" ->
                    objectProperties "reconciliation plan" planJson [ "type" ] [ "type" ]
                | "restoreCanonicalContract" ->
                    objectProperties
                        "reconciliation plan"
                        planJson
                        [ "type"; "objective"; "scope"; "nonGoals"; "acceptanceCriteria" ]
                        [ "type"; "objective"; "scope"; "nonGoals"; "acceptanceCriteria" ]
                | _ -> invalid $"reconciliation plan type '{planType}' is not supported"
            let! plan =
                if planType = "acceptExternalContract" then
                    Ok ReconciliationPlan.AcceptExternalContract
                elif planType = "restoreCanonicalContract" then
                    result {
                        let! objective = requiredString "reconciliation plan" "objective" planObject
                        let! scope = requiredString "reconciliation plan" "scope" planObject
                        let! nonGoals = requiredString "reconciliation plan" "nonGoals" planObject
                        let! criteriaJson = requiredArray "reconciliation plan" "acceptanceCriteria" planObject
                        let! criteria = criteriaJson |> List.map parseCreateAcceptance |> collectResults
                        return ReconciliationPlan.RestoreCanonicalContract { Objective = objective; Scope = scope; NonGoals = nonGoals; AcceptanceCriteria = criteria }
                    }
                else
                    invalid $"reconciliation plan type '{planType}' is not supported"
            return ReconcileContractDrift plan
        | "reclassify-task" ->
            let! command = commandObject "reclassify-task" element [ "kind"; "profile"; "reason" ] [ "reason" ]
            let! kindText = optionalString "task_apply command" "kind" command
            let! kind =
                match kindText with
                | None -> Ok None
                | Some value -> parseKind value |> Result.map Some
            let! profile = optionalString "task_apply command" "profile" command
            let! reason = requiredString "task_apply command" "reason" command
            return ReclassifyTask { Kind = kind; Profile = profile; Reason = reason }
        | "reconcile-profile-drift" ->
            let! _ = commandObject "reconcile-profile-drift" element [] []
            return ReconcileProfileDrift
        | "complete-task" ->
            let! command = commandObject "complete-task" element [ "state"; "evidenceSummary"; "next" ] [ "state"; "evidenceSummary"; "next" ]
            let! state = requiredString "task_apply command" "state" command
            let! evidenceSummary = requiredString "task_apply command" "evidenceSummary" command
            let! next = requiredString "task_apply command" "next" command
            return CompleteTask { State = state; EvidenceSummary = evidenceSummary; Next = next }
        | _ -> return! invalid $"task_apply command type '{rawType}' is not supported"
    }

let private parseOperation name (arguments: JsonElement) =
    match name with
    | "task_create" -> parseCreate arguments
    | "task_get" ->
        result {
            let! args = objectProperties "task_get arguments" arguments [ "projectRoot"; "taskId" ] [ "projectRoot"; "taskId" ]
            let! rootText = requiredString "task_get arguments" "projectRoot" args
            let! root = validateProjectRoot rootText
            let! id = requiredString "task_get arguments" "taskId" args
            return GetTask { Root = root; TaskId = id }
        }
    | "task_validate" ->
        result {
            let! args = objectProperties "task_validate arguments" arguments [ "projectRoot"; "taskId" ] [ "projectRoot"; "taskId" ]
            let! rootText = requiredString "task_validate arguments" "projectRoot" args
            let! root = validateProjectRoot rootText
            let! id = requiredString "task_validate arguments" "taskId" args
            return ValidateTask { Root = root; TaskId = id }
        }
    | "task_apply" ->
        result {
            let! args = objectProperties "task_apply arguments" arguments [ "projectRoot"; "taskId"; "expectedStateRevision"; "command" ] [ "projectRoot"; "taskId"; "expectedStateRevision"; "command" ]
            let! rootText = requiredString "task_apply arguments" "projectRoot" args
            let! root = validateProjectRoot rootText
            let! id = requiredString "task_apply arguments" "taskId" args
            let! revision = requiredInteger "task_apply arguments" "expectedStateRevision" args
            if revision < 0 then
                return! invalid "property 'expectedStateRevision' must be non-negative"
            let! commandJson =
                match property "command" args with
                | Some value -> Ok value
                | None -> invalid "task_apply arguments is missing property 'command'"
            let! command = parseCommand commandJson
            return ApplyTask { Root = root; TaskId = id; ExpectedStateRevision = revision; Command = command }
        }
    | _ -> invalid $"tool '{name}' is not registered"

let private parseProjection name (arguments: JsonElement) =
    result {
        let pagination = if name = "task_ready" then [ "offset"; "limit" ] else []
        let! args = objectProperties $"{name} arguments" arguments ([ "projectRoot"; "taskId" ] @ pagination) [ "projectRoot"; "taskId" ]
        let! rootText = requiredString $"{name} arguments" "projectRoot" args
        let! root = validateProjectRoot rootText
        let! id = requiredString $"{name} arguments" "taskId" args
        let! offset = optionalInteger "offset" args 0
        let! limit = optionalInteger "limit" args 25
        if offset < 0 then return! invalid "property 'offset' must be non-negative"
        if limit < 1 || limit > 100 then return! invalid "property 'limit' must be between 1 and 100"
        return { Root = root; TaskId = id; Ready = name = "task_ready"; Offset = offset; Limit = limit }
    }

let private parseCoverage (arguments: JsonElement) =
    result {
        let! args = objectProperties "task_coverage arguments" arguments [ "projectRoot"; "taskId"; CoverageWire.Mandate; "view"; "offset"; "limit" ] [ "projectRoot"; "taskId" ]
        let! rootText = requiredString "task_coverage arguments" "projectRoot" args
        let! root = validateProjectRoot rootText
        let! id = requiredString "task_coverage arguments" "taskId" args
        let! mandate = optionalString "task_coverage arguments" CoverageWire.Mandate args
        let! viewText = optionalString "task_coverage arguments" "view" args
        let! listing =
            match viewText with
            | None
            | Some CoverageWire.Remaining -> Ok CoverageListing.Remaining
            | Some CoverageWire.All -> Ok CoverageListing.All
            | Some _ -> invalid $"view must be '{CoverageWire.Remaining}' or '{CoverageWire.All}'"
        let! offset = optionalInteger "offset" args 0
        let! limit = optionalInteger "limit" args CoverageRules.defaultPage
        if offset < 0 then return! invalid "property 'offset' must be non-negative"
        if limit < 1 || limit > CoverageRules.maxPage then return! invalid $"property 'limit' must be between 1 and {CoverageRules.maxPage}"
        return { Root = root; TaskId = id; Mandate = mandate; Listing = listing; Offset = offset; Limit = limit }
    }

let private parseClean (arguments: JsonElement) =
    result {
        let! args = objectProperties "task_clean arguments" arguments [ "projectRoot"; "taskId"; "operation" ] [ "projectRoot"; "taskId"; "operation" ]
        let! rootText = requiredString "task_clean arguments" "projectRoot" args
        let! root = validateProjectRoot rootText
        let! taskId = requiredString "task_clean arguments" "taskId" args
        let! operationText = requiredString "task_clean arguments" "operation" args
        let! operation =
            match operationText with
            | "cleanup" -> Ok CleanOperation.Cleanup
            | "archive" -> Ok CleanOperation.Archive
            | _ -> invalid "operation must be 'cleanup' or 'archive'"
        return { Root = root; TaskId = taskId; Operation = operation }
    }

let private errorCode error =
    match error with
    | InvalidInput _ -> "INVALID_INPUT"
    | NotFound _ -> "NOT_FOUND"
    | Conflict _ -> "CONFLICT"
    | InvalidTransition _ -> "INVALID_TRANSITION"
    | PersistenceFailure _ -> "PERSISTENCE_FAILURE"
    | AuthorityDenied _ -> "AUTHORITY_DENIED"
    | InternalFailure _ -> "INTERNAL_FAILURE"

let private node (value: 'T) : JsonNode = JsonValue.Create<'T>(value) :> JsonNode

let private resultEnvelope isError (payload: JsonNode) =
    let content = JsonObject()
    content["type"] <- node "text"
    content["text"] <- node (payload.ToJsonString())
    let contentArray = JsonArray()
    contentArray.Add content
    let envelope = JsonObject()
    envelope["content"] <- contentArray
    envelope["isError"] <- node isError
    envelope["structuredContent"] <- payload
    envelope

let private success (taskJson: string) =
    let payload = JsonObject()
    payload["ok"] <- node true
    payload["task"] <- JsonNode.Parse taskJson
    resultEnvelope false payload

let private cleanSuccess (cleaned: CleanResult) =
    let result = JsonObject()
    result["taskId"] <- node cleaned.TaskId
    result["operation"] <- node (if cleaned.Operation = CleanOperation.Cleanup then "cleanup" else "archive")
    result["stateRevision"] <- node cleaned.StateRevision
    result["archivePath"] <-
        match cleaned.ArchivePath with
        | Some path -> node path
        | None -> null
    let payload = JsonObject()
    payload["ok"] <- node true
    payload["result"] <- result
    resultEnvelope false payload

let private failure error =
    let payload = JsonObject()
    let detail = JsonObject()
    detail["code"] <- node (errorCode error)
    detail["message"] <- node (renderError error)

    // Authority denials additionally carry the structured remediation block
    // rendered by Workflow.renderAuthorityMetadata; every non-authority error
    // envelope stays byte-identical.
    match tryAuthorityMetadata error with
    | Some metadata -> detail["authority"] <- renderAuthorityMetadata metadata
    | None -> ()

    payload["ok"] <- node false
    payload["error"] <- detail
    resultEnvelope true payload

let private response (id: string) result =
    let response = JsonObject()
    response["jsonrpc"] <- node "2.0"
    response["id"] <- JsonNode.Parse id
    response["result"] <- result
    response.ToJsonString()

let private protocolError (id: string) (code: int) (message: string) =
    let error = JsonObject()
    error["code"] <- node code
    error["message"] <- node message
    let response = JsonObject()
    response["jsonrpc"] <- node "2.0"
    response["id"] <- JsonNode.Parse id
    response["error"] <- error
    response.ToJsonString()

let private requestId (request: JsonElement) : Result<string option, string> =
    match property "id" request with
    | None -> Ok None
    | Some value when value.ValueKind = JsonValueKind.String
                  || value.ValueKind = JsonValueKind.Number
                  || value.ValueKind = JsonValueKind.Null -> Ok(Some(value.GetRawText()))
    | Some _ -> invalid "JSON-RPC request id must be a string, number, or null"

let private isReservedServerId (rawId: string) =
    try
        use id = JsonDocument.Parse rawId
        id.RootElement.ValueKind = JsonValueKind.String
        && id.RootElement.GetString().StartsWith("workflow-server:", StringComparison.Ordinal)
    with _ -> false

// Inline schemas keep MCP clients aligned with the accepted tool argument grammar.
let private tools =
    """[{"name":"task_create","description":"Create a Workflow task using the strict DTO boundary.","inputSchema":{"type":"object","additionalProperties":false,"required":["projectRoot","taskId","title","kind","acceptanceCriteria","workItems"],"properties":{"projectRoot":{"type":"string","minLength":1},"taskId":{"type":"string","pattern":"^[A-Za-z]+-[0-9]+$"},"title":{"type":"string","minLength":1},"kind":{"type":"string","enum":["execution","research"]},"profile":{"type":"string","minLength":1},"acceptanceCriteria":{"type":"array","minItems":1,"items":{"type":"object","additionalProperties":false,"required":["id","text"],"properties":{"id":{"type":"string","pattern":"^AC[0-9]+$"},"text":{"type":"string","minLength":1}}}},"workItems":{"type":"array","minItems":1,"items":{"type":"object","additionalProperties":false,"required":["id","title","children"],"properties":{"id":{"type":"string","pattern":"^W[0-9]+(\\.[0-9]+)*$"},"title":{"type":"string","minLength":1},"dependsOn":{"type":"array","items":{"type":"string","pattern":"^W[0-9]+(\\.[0-9]+)*$"}},"children":{"type":"array","items":{"$ref":"#/$defs/workItem"}}}}}},"$defs":{"workItem":{"type":"object","additionalProperties":false,"required":["id","title","children"],"properties":{"id":{"type":"string","pattern":"^W[0-9]+(\\.[0-9]+)*$"},"title":{"type":"string","minLength":1},"dependsOn":{"type":"array","items":{"type":"string","pattern":"^W[0-9]+(\\.[0-9]+)*$"}},"children":{"type":"array","items":{"$ref":"#/$defs/workItem"}}}}}}},{"name":"task_status","description":"Read a compact lenient Workflow status projection without changing state.","inputSchema":{"type":"object","additionalProperties":false,"required":["projectRoot","taskId"],"properties":{"projectRoot":{"type":"string","minLength":1},"taskId":{"type":"string","pattern":"^[A-Za-z]+-[0-9]+$"}}}},{"name":"task_ready","description":"Read a compact registry-validated start-readiness projection without changing state.","inputSchema":{"type":"object","additionalProperties":false,"required":["projectRoot","taskId"],"properties":{"projectRoot":{"type":"string","minLength":1},"taskId":{"type":"string","pattern":"^[A-Za-z]+-[0-9]+$"},"offset":{"type":"integer","minimum":0},"limit":{"type":"integer","minimum":1,"maximum":100}}}},{"name":"task_get","description":"Read a Workflow task without changing state.","inputSchema":{"type":"object","additionalProperties":false,"required":["projectRoot","taskId"],"properties":{"projectRoot":{"type":"string","minLength":1},"taskId":{"type":"string","pattern":"^[A-Za-z]+-[0-9]+$"}}}},{"name":"task_apply","description":"Apply one Workflow command with expectedStateRevision CAS. Operations requiring User authority fail closed with structured remediation data (requiredAuthority, decisionKind, target, decisionRefStatus) under the `error.authority` block. Ordinary Coordinator invocation cannot manufacture User authority.","inputSchema":{"type":"object","additionalProperties":false,"required":["projectRoot","taskId","expectedStateRevision","command"],"properties":{"projectRoot":{"type":"string","minLength":1},"taskId":{"type":"string","pattern":"^[A-Za-z]+-[0-9]+$"},"expectedStateRevision":{"type":"integer","minimum":0},"command":{"oneOf":[{"type":"object","additionalProperties":false,"required":["type","workItemId"],"properties":{"type":{"const":"start"},"workItemId":{"type":"string"}}},{"type":"object","additionalProperties":false,"required":["type","workItemId","result"],"properties":{"type":{"const":"complete-work"},"workItemId":{"type":"string"},"result":{"type":"string","minLength":1},"evidenceRefs":{"type":"array","items":{"type":"string"}}}},{"type":"object","additionalProperties":false,"required":["type","workItemId","resumeCondition"],"properties":{"type":{"const":"wait"},"workItemId":{"type":"string"},"resumeCondition":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type","workItemId","blocker"],"properties":{"type":{"const":"block"},"workItemId":{"type":"string"},"blocker":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type","workItemId"],"properties":{"type":{"const":"resume"},"workItemId":{"type":"string"},"observationRef":{"type":"string"}}},{"type":"object","additionalProperties":false,"required":["type","workItemId","role","reason"],"properties":{"type":{"const":"rebind-owner"},"workItemId":{"type":"string"},"role":{"type":"string","minLength":1},"agentId":{"type":"string"},"reason":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type","id","kind","source","summary"],"properties":{"type":{"const":"add-evidence"},"id":{"type":"string","pattern":"^E[0-9]+$"},"kind":{"type":"string","minLength":1,"maxLength":64,"pattern":"^[a-z][a-z0-9]*(?:-[a-z0-9]+)*(?![\\s\\S])"},"source":{"type":"string","minLength":1},"summary":{"type":"string","minLength":1},"subject":{"type":"string"},"producerRole":{"type":"string"},"producerId":{"type":"string"},"reference":{"type":"string"}}},{"type":"object","additionalProperties":false,"required":["type","evidenceId","reason"],"properties":{"type":{"const":"supersede-evidence"},"evidenceId":{"type":"string","pattern":"^E[0-9]+$"},"reason":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type","acceptanceId","evidenceRefs"],"properties":{"type":{"const":"verify"},"acceptanceId":{"type":"string","pattern":"^AC[0-9]+$"},"evidenceRefs":{"type":"array","minItems":1,"items":{"type":"string","minLength":1}}}},{"type":"object","additionalProperties":false,"required":["type","id","target","checkpoint","kind"],"properties":{"type":{"const":"add-guard"},"id":{"type":"string","pattern":"^G[0-9]+$"},"target":{"oneOf":[{"const":"task"},{"type":"string","pattern":"^workItem:W[0-9]+(\\.[0-9]+)*$"}]},"checkpoint":{"type":"string","enum":["beforeStart","beforeComplete"]},"kind":{"type":"string","minLength":1,"maxLength":64,"pattern":"^[a-z][a-z0-9]*(?:-[a-z0-9]+)*(?![\\s\\S])"},"requirement":{"type":"string","enum":["evidenceRequired","coverageRequired"]},"minimumCount":{"type":"integer","minimum":1},"producerRole":{"type":"string"},"independent":{"type":"boolean"},"applicability":{"oneOf":[{"const":"always"},{"type":"string","pattern":"^explicitDecision:(coordinator|user)$"}]},"waiver":{"oneOf":[{"const":"notWaivable"},{"type":"string","pattern":"^waivableBy:(coordinator|user)$"}]}}},{"type":"object","additionalProperties":false,"required":["type","guardId"],"properties":{"type":{"const":"mark-not-applicable"},"guardId":{"type":"string","pattern":"^G[0-9]+$"},"decisionRef":{"type":"string","pattern":"^D[0-9]+$"}}},{"type":"object","additionalProperties":false,"required":["type","guardId"],"properties":{"type":{"const":"waive-guard"},"guardId":{"type":"string","pattern":"^G[0-9]+$"},"decisionRef":{"type":"string","pattern":"^D[0-9]+$"}}},{"type":"object","additionalProperties":false,"required":["type","kind","targets","rationale"],"properties":{"type":{"const":"add-decision"},"kind":{"type":"string","enum":["userDecision","designDecision","assumption","policyApplication","contractRevision","applicabilityDecision","waiverDecision"]},"targets":{"type":"array","minItems":1,"items":{"oneOf":[{"type":"string","pattern":"^waiveAcceptance:AC[0-9]+$"},{"type":"string","pattern":"^guardDisposition:G[0-9]+$"},{"type":"string","pattern":"^skipWorkItem:W[0-9]+(\\.[0-9]+)*$"},{"type":"string","pattern":"^requirementChange:W[0-9]+(\\.[0-9]+)*$"},{"type":"string","pattern":"^contractPatch:.+$"},{"type":"string","pattern":"^reopenTask:[A-Za-z]+-[0-9]+[|](task|(acceptance:AC[0-9]+|workItem:W[0-9]+(\\.[0-9]+)*|guard:G[0-9]+)(;(acceptance:AC[0-9]+|workItem:W[0-9]+(\\.[0-9]+)*|guard:G[0-9]+))*)$"},{"type":"string","pattern":"^questionResolution:Q[0-9]+$"},{"type":"string","pattern":"^reclassify:.+$"},{"type":"string","pattern":"^other:.+$"}]}},"rationale":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type","id","text","impact"],"properties":{"type":{"const":"add-question"},"id":{"type":"string","pattern":"^Q[0-9]+$"},"text":{"type":"string","minLength":1},"impact":{"oneOf":[{"const":"taskWide"},{"type":"string","pattern":"^workItems:W[0-9]+(\\.[0-9]+)*(,W[0-9]+(\\.[0-9]+)*)*$"}]}}},{"type":"object","additionalProperties":false,"required":["type","questionId","decisionRef"],"properties":{"type":{"const":"resolve-question"},"questionId":{"type":"string","pattern":"^Q[0-9]+$"},"decisionRef":{"type":"string","pattern":"^D[0-9]+$"}}},{"type":"object","additionalProperties":false,"required":["type","reason","targets"],"properties":{"type":{"const":"reopen"},"reason":{"type":"string","minLength":1},"targets":{"type":"array","minItems":1,"items":{"oneOf":[{"const":"task"},{"type":"string","pattern":"^acceptance:AC[0-9]+$"},{"type":"string","pattern":"^workItem:W[0-9]+(\\.[0-9]+)*$"},{"type":"string","pattern":"^guard:G[0-9]+$"}]}},"decisionRef":{"type":"string","pattern":"^D[0-9]+$"}}},{"type":"object","additionalProperties":false,"required":["type","patch"],"properties":{"type":{"const":"apply-contract-patch"},"patch":{"oneOf":[{"type":"object","additionalProperties":false,"required":["type","id","text"],"properties":{"type":{"const":"addAcceptanceCriterion"},"id":{"type":"string","pattern":"^AC[0-9]+$"},"text":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type","id","text"],"properties":{"type":{"const":"updateAcceptanceCriterion"},"id":{"type":"string","pattern":"^AC[0-9]+$"},"text":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type","id","target","checkpoint","kind"],"properties":{"type":{"const":"addGuard"},"id":{"type":"string","pattern":"^G[0-9]+$"},"target":{"oneOf":[{"const":"task"},{"type":"string","pattern":"^workItem:W[0-9]+(\\.[0-9]+)*$"}]},"checkpoint":{"type":"string","enum":["beforeStart","beforeComplete"]},"kind":{"type":"string","minLength":1,"maxLength":64,"pattern":"^[a-z][a-z0-9]*(?:-[a-z0-9]+)*(?![\\s\\S])"},"requirement":{"type":"string","enum":["evidenceRequired","coverageRequired"]},"minimumCount":{"type":"integer","minimum":1},"producerRole":{"type":"string"},"independent":{"type":"boolean"},"applicability":{"oneOf":[{"const":"always"},{"type":"string","pattern":"^explicitDecision:(coordinator|user)$"}]},"waiver":{"oneOf":[{"const":"notWaivable"},{"type":"string","pattern":"^waivableBy:(coordinator|user)$"}]}}},{"type":"object","additionalProperties":false,"required":["type","id"],"properties":{"type":{"const":"removeGuard"},"id":{"type":"string","pattern":"^G[0-9]+$"}}},{"type":"object","additionalProperties":false,"required":["type","id"],"properties":{"type":{"const":"removeAcceptanceCriterion"},"id":{"type":"string","pattern":"^AC[0-9]+$"}}},{"type":"object","additionalProperties":false,"required":["type","text"],"properties":{"type":{"const":"setObjective"},"text":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type","text"],"properties":{"type":{"const":"setScope"},"text":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type","text"],"properties":{"type":{"const":"setNonGoals"},"text":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type","id","title"],"properties":{"type":{"const":"addWorkItem"},"id":{"type":"string","pattern":"^W[0-9]+(\\.[0-9]+)*$"},"title":{"type":"string","minLength":1},"parentId":{"type":"string","pattern":"^W[0-9]+(\\.[0-9]+)*$"},"dependsOn":{"type":"array","items":{"type":"string","pattern":"^W[0-9]+(\\.[0-9]+)*$"}}}},{"type":"object","additionalProperties":false,"required":["type","id","title"],"properties":{"type":{"const":"updateWorkItem"},"id":{"type":"string","pattern":"^W[0-9]+(\\.[0-9]+)*$"},"title":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type","id"],"properties":{"type":{"const":"removeWorkItem"},"id":{"type":"string","pattern":"^W[0-9]+(\\.[0-9]+)*$"}}},{"type":"object","additionalProperties":false,"required":["type","id","dependsOn"],"properties":{"type":{"const":"setDependencies"},"id":{"type":"string","pattern":"^W[0-9]+(\\.[0-9]+)*$"},"dependsOn":{"type":"array","items":{"type":"string","pattern":"^W[0-9]+(\\.[0-9]+)*$"}}}}]},"decisionRef":{"type":"string","pattern":"^D[0-9]+$"}}},{"type":"object","additionalProperties":false,"required":["type","plan"],"properties":{"type":{"const":"reconcile-contract-drift"},"plan":{"oneOf":[{"type":"object","additionalProperties":false,"required":["type"],"properties":{"type":{"const":"acceptExternalContract"}}},{"type":"object","additionalProperties":false,"required":["type","objective","scope","nonGoals","acceptanceCriteria"],"properties":{"type":{"const":"restoreCanonicalContract"},"objective":{"type":"string"},"scope":{"type":"string"},"nonGoals":{"type":"string"},"acceptanceCriteria":{"type":"array","items":{"type":"object","additionalProperties":false,"required":["id","text"],"properties":{"id":{"type":"string","pattern":"^AC[0-9]+$"},"text":{"type":"string","minLength":1}}}}}}]}}},{"type":"object","additionalProperties":false,"required":["type","reason"],"properties":{"type":{"const":"reclassify-task"},"kind":{"type":"string","enum":["execution","research"]},"profile":{"type":"string","minLength":1},"reason":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type"],"properties":{"type":{"const":"reconcile-profile-drift"}}},{"type":"object","additionalProperties":false,"required":["type","state","evidenceSummary","next"],"properties":{"type":{"const":"complete-task"},"state":{"type":"string","minLength":1},"evidenceSummary":{"type":"string","minLength":1},"next":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type"],"properties":{"type":{"const":"track-changes"},"baseRef":{"type":"string","minLength":1},"includes":{"type":"array","maxItems":32,"items":{"type":"string","minLength":1}}}},{"type":"object","additionalProperties":false,"required":["type","mandate","bindingId","snapshotId","receipts"],"properties":{"type":{"const":"record-coverage"},"mandate":{"type":"string","minLength":1,"maxLength":64,"pattern":"^[a-z][a-z0-9]*(?:-[a-z0-9]+)*(?![\\s\\S])"},"bindingId":{"type":"string","pattern":"^[0-9a-f]{64}$"},"snapshotId":{"type":"string","pattern":"^[0-9a-f]{64}$"},"producerRole":{"type":"string"},"producerId":{"type":"string"},"receipts":{"type":"array","maxItems":200,"items":{"type":"object","additionalProperties":false,"required":["item","contentId","disposition"],"properties":{"item":{"type":"string","minLength":1},"contentId":{"type":"string","minLength":1},"disposition":{"type":"string","enum":["reviewed","notApplicable"]},"reason":{"type":"string","minLength":1},"findings":{"type":"array","items":{"type":"string","pattern":"^E[0-9]+$"}}}}}}}]}}}},{"name":"task_clean","description":"Remove disposable temp content or archive an eligible Workflow task without changing task state.","inputSchema":{"type":"object","additionalProperties":false,"required":["projectRoot","taskId","operation"],"properties":{"projectRoot":{"type":"string","minLength":1},"taskId":{"type":"string","pattern":"^[A-Za-z]+-[0-9]+$"},"operation":{"type":"string","enum":["cleanup","archive"]}}}},{"name":"task_validate","description":"Validate a persisted Workflow task and report contract/profile drift.","inputSchema":{"type":"object","additionalProperties":false,"required":["projectRoot","taskId"],"properties":{"projectRoot":{"type":"string","minLength":1},"taskId":{"type":"string","pattern":"^[A-Za-z]+-[0-9]+$"}}}},{"name":"task_coverage","description":"Read an advisory paged change-coverage report (live Git observation against the tracked baseline) without changing state; gates re-check at apply.","inputSchema":{"type":"object","additionalProperties":false,"required":["projectRoot","taskId"],"properties":{"projectRoot":{"type":"string","minLength":1},"taskId":{"type":"string","pattern":"^[A-Za-z]+-[0-9]+$"},"mandate":{"type":"string","minLength":1,"maxLength":64,"pattern":"^[a-z][a-z0-9]*(?:-[a-z0-9]+)*(?![\\s\\S])"},"view":{"type":"string","enum":["remaining","all"]},"offset":{"type":"integer","minimum":0},"limit":{"type":"integer","minimum":1,"maximum":100}}}}]"""

let private initializeResult protocolVersion =
    let result = JsonObject()
    result["protocolVersion"] <- node protocolVersion
    let capabilities = JsonObject()
    let toolsCapability = JsonObject()
    toolsCapability["listChanged"] <- node false
    capabilities["tools"] <- toolsCapability
    result["capabilities"] <- capabilities
    let serverInfo = JsonObject()
    serverInfo["name"] <- node "mcp-store-workflow"
    serverInfo["version"] <- node "1"
    result["serverInfo"] <- serverInfo
    result

type private ClientSession =
    { ProtocolVersion: string
      SupportsFormElicitation: bool }

type private HostState() =
    let pending = ConcurrentDictionary<string, TaskCompletionSource<JsonElement>>(StringComparer.Ordinal)
    let mutable clientSession: ClientSession option = None
    let writeLock = obj ()

    member _.Pending = pending
    member _.ClientSession with get () = clientSession and set value = clientSession <- value
    member _.SupportsTrustedConfirmation =
        match clientSession with
        | Some client ->
            client.ProtocolVersion = AcceptedClientProtocolVersion && client.SupportsFormElicitation
        | None -> false
    member _.WriteLine(value: string) = lock writeLock (fun () -> Console.Out.WriteLine(value))
    member _.FailPending() =
        for KeyValue(key, completion) in pending do
            let mutable removed = Unchecked.defaultof<TaskCompletionSource<JsonElement>>
            if pending.TryRemove(key, &removed) then completion.TrySetCanceled() |> ignore

let private toolsResult () =
    let result = JsonObject()
    result["tools"] <- JsonNode.Parse tools
    result

// Keeping this primitive private prevents model arguments from supplying confirmation.
let private requestConfirmation (state: HostState) (message: string) : Async<string option> =
    async {
        match state.ClientSession with
        | Some client when client.ProtocolVersion = AcceptedClientProtocolVersion && client.SupportsFormElicitation ->
            let id = "workflow-server:" + Guid.NewGuid().ToString("N")
            let idKey = JsonSerializer.Serialize id
            let completion = TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously)
            if not (state.Pending.TryAdd(idKey, completion)) then return None
            else
                try
                    try
                        let parameters = JsonObject()
                        parameters["message"] <- node message
                        let schema = JsonObject()
                        schema["type"] <- node "object"
                        schema["properties"] <- JsonNode.Parse("{\"confirm\":{\"type\":\"boolean\"}}")
                        schema["required"] <- JsonNode.Parse("[\"confirm\"]")
                        schema["additionalProperties"] <- node false
                        parameters["requestedSchema"] <- schema
                        let request = JsonObject()
                        request["jsonrpc"] <- node "2.0"
                        request["id"] <- node id
                        request["method"] <- node "elicitation/create"
                        request["params"] <- parameters
                        state.WriteLine(request.ToJsonString())
                        let! cancellationToken = Async.CancellationToken
                        let! winner = Task.WhenAny(completion.Task, Task.Delay(TimeSpan.FromMinutes 2.0, cancellationToken)) |> Async.AwaitTask
                        if not (obj.ReferenceEquals(winner, completion.Task)) then return None
                        else
                            let! result = completion.Task |> Async.AwaitTask
                            if result.ValueKind <> JsonValueKind.Object then return None
                            else
                                match objectProperties "elicitation result" result [ "action"; "content"; "_meta" ] [ "action" ] with
                                | Error _ -> return None
                                | Ok response ->
                                    match requiredString "elicitation result" "action" response with
                                    | Error _ -> return None
                                    | Ok "accept" ->
                                        match property "content" response with
                                        | Some content ->
                                            match objectProperties "elicitation content" content [ "confirm" ] [ "confirm" ] with
                                            | Ok body ->
                                                match optionalBoolean "confirm" body false with
                                                | Ok true -> return Some id
                                                | _ -> return None
                                            | Error _ -> return None
                                        | None -> return None
                                    | _ -> return None
                    with
                    | :? OperationCanceledException -> return None
                    | _ -> return None
                finally
                    let mutable ignored = Unchecked.defaultof<TaskCompletionSource<JsonElement>>
                    state.Pending.TryRemove(idKey, &ignored) |> ignore
        | _ -> return None
    }

let private invokeTool
    (nativeConfirmationSupported: bool)
    (confirm: string -> Async<string option>)
    name
    arguments
    : Async<JsonNode> =
    async {
        try
            // Cleanup returns CleanResult, so it cannot share TaskModel dispatch.
            if name = "task_clean" then
                match parseClean arguments with
                | Error message -> return failure (InvalidInput message)
                | Ok request ->
                    let! result = executeClean request
                    match result with
                    | Ok cleaned -> return cleanSuccess cleaned
                    | Error error -> return failure error
            elif name = "task_coverage" then
                match parseCoverage arguments with
                | Error message -> return failure (InvalidInput message)
                | Ok request ->
                    let! reported = executeCoverage request
                    match reported with
                    | Ok value ->
                        let payload = JsonObject()
                        payload["ok"] <- node true
                        payload[CoverageWire.Coverage] <- value
                        return resultEnvelope false payload
                    | Error error -> return failure error
            elif name = "task_status" || name = "task_ready" then
                match parseProjection name arguments with
                | Error message -> return failure (InvalidInput message)
                | Ok request ->
                    let! projected = executeProjection request
                    match projected with
                    | Ok value ->
                        let payload = JsonObject()
                        payload["ok"] <- node true
                        payload["projection"] <- value
                        return resultEnvelope false payload
                    | Error error -> return failure error
            else
                match parseOperation name arguments with
                | Error message ->
                    let detail = InvalidInput message
                    return failure detail
                | Ok operation ->
                    let! result =
                        match operation with
                        | ApplyTask (request: ApplyOperation) ->
                            let callback (trustedRequest: TrustedDecisionRequest) =
                                async {
                                    let commandJson =
                                        match property "command" arguments with
                                        | Some command -> command.GetRawText()
                                        | None -> "{}"

                                    let message =
                                        String.concat
                                            "\n"
                                            [ "Confirm this exact Workflow task operation as the user."
                                              $"Operation: {trustedRequest.Operation}"
                                              $"Decision kind: {trustedRequest.Kind}"
                                              $"Decision target: {trustedRequest.Target}"
                                              $"Project root: {request.Root}"
                                              $"Task: {request.TaskId}"
                                              $"Expected state revision: {request.ExpectedStateRevision}"
                                              "Validated task_apply command (complete):"
                                              commandJson ]

                                    let! confirmationRef = confirm message
                                    return Ok confirmationRef
                                }

                            executeApplyWithTrustedConfirmation request nativeConfirmationSupported callback
                        | _ -> execute operation

                    match result with
                    | Ok task -> return success (serialize task)
                    | Error error -> return failure error
        with
        | :? OperationCanceledException as error -> return raise error
        | _ ->
            // Terminal host safety boundary: unexpected faults become a bounded,
            // non-sensitive internal failure rather than normal control flow.
            return failure (InternalFailure "runtime operation failed")
    }

let private handle (state: HostState) id methodName parameters : Async<string> =
    async {
        match methodName with
        | "ping" -> return response id (JsonObject())
        | "initialize" ->
            match parameters with
            | None -> return protocolError id -32602 "initialize requires params"
            | Some values ->
                match objectProperties "initialize params" values [ "protocolVersion"; "capabilities"; "clientInfo" ] [ "protocolVersion"; "capabilities"; "clientInfo" ] with
                | Error message -> return protocolError id -32602 message
                | Ok values ->
                    match requiredString "initialize params" "protocolVersion" values with
                    | Error message -> return protocolError id -32602 message
                    | Ok version when version <> ProtocolVersion && version <> AcceptedClientProtocolVersion ->
                        return protocolError id -32602 $"unsupported protocol version '{version}'"
                    | Ok version ->
                        match property "capabilities" values with
                        | None -> return protocolError id -32602 "initialize is missing property 'capabilities'"
                        | Some capabilities when capabilities.ValueKind <> JsonValueKind.Object ->
                            return protocolError id -32602 "initialize capabilities must be an object"
                        | Some capabilities ->
                            let elicitation = property "elicitation" capabilities
                            let formSupport =
                                match elicitation with
                                | Some value when value.ValueKind = JsonValueKind.Object ->
                                    if value.EnumerateObject() |> Seq.isEmpty then
                                        true
                                    else
                                        match property "form" value with
                                        | Some form when form.ValueKind = JsonValueKind.Object -> true
                                        | _ -> false
                                | _ -> false
                            let negotiated =
                                if version = AcceptedClientProtocolVersion then AcceptedClientProtocolVersion
                                else ProtocolVersion
                            state.ClientSession <- Some { ProtocolVersion = negotiated; SupportsFormElicitation = formSupport }
                            return response id (initializeResult negotiated)
        | "tools/list" -> return response id (toolsResult ())
        | "tools/call" ->
            match parameters with
            | None -> return protocolError id -32602 "tools/call requires params"
            | Some values ->
                match objectProperties "tools/call params" values [ "name"; "arguments"; "_meta" ] [ "name" ] with
                | Error message -> return protocolError id -32602 message
                | Ok values ->
                    match requiredString "tools/call params" "name" values with
                    | Error message -> return protocolError id -32602 message
                    | Ok name ->
                        match property "arguments" values with
                        | Some arguments when arguments.ValueKind <> JsonValueKind.Object ->
                            return protocolError id -32602 "tools/call arguments must be an object"
                        | Some arguments ->
                            let! result = invokeTool state.SupportsTrustedConfirmation (requestConfirmation state) name arguments
                            return response id result
                        | None ->
                            let! result = invokeTool state.SupportsTrustedConfirmation (requestConfirmation state) name (JsonDocument.Parse("{}").RootElement)
                            return response id result
        | _ -> return protocolError id -32601 $"method '{methodName}' is not supported"
    }

let private parseServerResponse (request: JsonElement) =
    result {
        let! _ = objectProperties "JSON-RPC response" request [ "jsonrpc"; "id"; "result"; "error" ] [ "jsonrpc"; "id" ]
        let! version = requiredString "JSON-RPC response" "jsonrpc" request
        if version <> "2.0" then return! invalid "JSON-RPC response jsonrpc must be exactly '2.0'"
        let! id =
            match property "id" request with
            | Some value when value.ValueKind = JsonValueKind.String || value.ValueKind = JsonValueKind.Number -> Ok(value.GetRawText())
            | _ -> invalid "JSON-RPC response id must be a string or number"
        let resultValue = property "result" request
        let errorValue = property "error" request
        match resultValue, errorValue with
        | Some value, None -> return id, value.Clone()
        | None, Some error ->
            let! _ = objectProperties "JSON-RPC error" error [ "code"; "message"; "data" ] [ "code"; "message" ]
            let! _ = requiredInteger "JSON-RPC error" "code" error
            let! _ = requiredString "JSON-RPC error" "message" error
            return id, error.Clone()
        | _ -> return! invalid "JSON-RPC response must contain exactly one of result or error"
    }

let private completePending (state: HostState) (line: string) =
    try
        use document = JsonDocument.Parse(line, JsonDocumentOptions(CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false))
        match parseServerResponse document.RootElement with
        | Ok(id, payload) ->
            match state.Pending.TryRemove id with
            | true, completion -> completion.TrySetResult payload |> ignore
            | false, _ -> ()
        | Error _ -> ()
    with _ -> ()

let private processLine (state: HostState) (line: string) : Async<string> =
    async {
        try
            use document = JsonDocument.Parse(line, JsonDocumentOptions(CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false))
            let request = document.RootElement

            if request.ValueKind <> JsonValueKind.Object then
                return protocolError "null" -32600 "JSON-RPC message must be an object"
            elif property "method" request |> Option.isNone
                 && (property "result" request |> Option.isSome || property "error" request |> Option.isSome) then
                completePending state line
                return ""
            else
                match objectProperties "JSON-RPC request" request [ "jsonrpc"; "id"; "method"; "params" ] [ "jsonrpc"; "method" ] with
                | Error message -> return protocolError "null" -32600 message
                | Ok request ->
                    match requiredString "JSON-RPC request" "jsonrpc" request with
                    | Error message -> return protocolError "null" -32600 message
                    | Ok version when version <> "2.0" -> return protocolError "null" -32600 "JSON-RPC request jsonrpc must be exactly '2.0'"
                    | Ok _ ->
                        match requestId request with
                        | Error message -> return protocolError "null" -32600 message
                        | Ok id ->
                            let methodName = requiredString "JSON-RPC request" "method" request

                            match methodName, id with
                            | Error message, Some requestId -> return protocolError requestId -32600 message
                            | Error _, None -> return ""
                            | Ok _, None -> return ""
                            | Ok methodName, Some requestId ->
                                let parameters = property "params" request
                                if isReservedServerId requestId || state.Pending.ContainsKey requestId then return ""
                                elif methodName = "notifications/initialized" then return ""
                                else return! handle state requestId methodName parameters
        with
        | :? OperationCanceledException as error -> return raise error
        | :? JsonException as error -> return protocolError "null" -32700 $"invalid JSON: {error.Message}"
        | :? FormatException as error -> return protocolError "null" -32600 $"invalid request: {error.Message}"
        | _ -> return protocolError "null" -32603 "internal MCP error"
    }

let private validateCatalog args =
    match args with
    | [| "--profile-catalog"; path; "--profile-catalog-sha256"; expected |]
        when Path.IsPathFullyQualified path
             && Regex.IsMatch(expected, "^[0-9a-f]{64}$", RegexOptions.CultureInvariant) ->
        try
            if not (File.Exists path) then Error "the canonical profile catalog does not exist"
            elif (File.GetAttributes path).HasFlag FileAttributes.ReparsePoint then Error "the canonical profile catalog must not be a reparse point"
            else
                let actual = SHA256.HashData(File.ReadAllBytes path) |> Convert.ToHexString |> fun value -> value.ToLowerInvariant()
                if actual <> expected then Error "the canonical profile catalog hash does not match"
                else Ok()
        with
        | :? IOException -> Error "the canonical profile catalog could not be validated"
        | :? UnauthorizedAccessException -> Error "the canonical profile catalog could not be validated"
    | _ -> Error "the Workflow requires --profile-catalog <absolute path> --profile-catalog-sha256 <sha256>"

[<EntryPoint>]
let main args =
    match validateCatalog args with
    | Error message ->
        Console.Error.WriteLine($"workflow startup failed: {message}")
        1
    | Ok() ->
        let run () =
            async {
                let state = HostState()
                let mutable continueReading = true
                let pendingDispatches = System.Collections.Generic.List<Task>()

                while continueReading do
                    let! line = Console.In.ReadLineAsync() |> Async.AwaitTask

                    if isNull line then
                        continueReading <- false
                    elif not (String.IsNullOrWhiteSpace line) then
                        pendingDispatches.RemoveAll(fun task -> task.IsCompleted) |> ignore
                        let dispatch =
                            async {
                                let! output = processLine state line
                                if output <> "" then state.WriteLine output
                            }
                        pendingDispatches.Add(Async.StartAsTask dispatch :> Task)

                state.FailPending()
                try
                    do! Task.WhenAll(pendingDispatches) |> Async.AwaitTask
                with _ -> ()

                return 0
            }

        // Standalone entry bridge
        run () |> Async.RunSynchronously
