module WorkflowMcp

// MCP edge for the Workflow producer. The official SDK (through McpAdapter) owns
// the protocol; this host owns only the DTO boundary and native confirmation.
// All task semantics, CAS, persistence, and path safety remain in Workflow.

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open ModelContextProtocol.Protocol
open ModelContextProtocol.Server
open Common.CE
open Workflow
open WorkflowAdapter

let private invalid message : Result<'a, string> = Error message

let private objectProperties label (element: JsonElement) allowed required =
    if element.ValueKind <> JsonValueKind.Object then
        invalid $"{label} must be an object"
    else
        let properties = element.EnumerateObject() |> Seq.toList
        let names = properties |> List.map _.Name
        let duplicates = names |> List.groupBy id |> List.tryFind (fun (_, values) -> values.Length > 1)

        match duplicates with
        | Some(name, _) -> invalid $"{label} contains duplicate property '{name}'"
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
        if isNull text then
            invalid $"property '{name}' must be a string"
        else
            Ok(Some text)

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
    if OperatingSystem.IsWindows() then
        StringComparison.OrdinalIgnoreCase
    else
        StringComparison.Ordinal

let private normalizePath (path: string) =
    let fullPath = Path.GetFullPath path
    let root = Path.GetPathRoot fullPath

    if fullPath.Length > root.Length then
        fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
    else
        fullPath

let private pathIsWithin (root: string) (candidate: string) =
    let prefix =
        if Path.EndsInDirectorySeparator root then
            root
        else
            root + string Path.DirectorySeparatorChar

    candidate.Equals(root, pathComparison) || candidate.StartsWith(prefix, pathComparison)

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
    |> collectResults

let private parseKind value =
    match value with
    | "execution" -> Ok Execution
    | "research" -> Ok Research
    | _ -> invalid "kind must be 'execution' or 'research'"

let private parseCreateAcceptance element = result {
    let! item = objectProperties "acceptance criterion" element [ "id"; "text" ] [ "id"; "text" ]
    let! id = requiredString "acceptance criterion" "id" item
    let! text = requiredString "acceptance criterion" "text" item
    return id, text
}

let rec private parseWorkSpec element = result {
    let! item =
        objectProperties "work item" element [ "id"; "title"; "children"; "dependsOn" ] [ "id"; "title"; "children" ]
    let! id = requiredString "work item" "id" item
    let! title = requiredString "work item" "title" item
    let! dependenciesJson = optionalArray "dependsOn" item
    let! dependsOn = strings "dependsOn" dependenciesJson
    let! childrenJson = requiredArray "work item" "children" item
    let! children = childrenJson |> List.map parseWorkSpec |> collectResults
    return { Id = id; Title = title; DependsOn = dependsOn; Children = children }
}

let private parseCreate element = result {
    let! args =
        objectProperties "task_create arguments" element [ "projectRoot"; "taskId"; "title"; "kind"; "profile"; "acceptanceCriteria"; "workItems" ] [
            "projectRoot"
            "taskId"
            "title"
            "kind"
            "acceptanceCriteria"
            "workItems"
        ]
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
    return
        CreateTask {
            Root = root
            ProfileId = profile
            Request = {
                Id = id
                Title = title
                Kind = kind
                AcceptanceCriteria = acceptance
                WorkItems = work
            }
        }
}

let private parseDecisionRef name element = optionalString "command" name element |> Result.map (Option.map DecisionRef)

let private commandObject commandType element allowed required =
    objectProperties "task_apply command" element ("type" :: allowed) ("type" :: required)
    |> Result.bind (fun command ->
        requiredString "task_apply command" "type" command
        |> Result.bind (fun actual ->
            if actual = commandType then
                Ok command
            else
                invalid $"task_apply command type must be '{commandType}'"))

let private parseGuardRequirement
    (requirementText: string option)
    (kind: EvidenceKind)
    (minimumCount: int)
    (producerRole: string option)
    (independent: bool)
    : Result<GuardRequirement, string> =
    match requirementText with
    | None
    | Some WireKeys.EvidenceRequired ->
        Ok(
            EvidenceRequired {
                Kind = kind
                MinimumCount = minimumCount
                ProducerRole = producerRole
                RequireIndependentProducer = independent
            }
        )
    | Some WireKeys.ChecklistRequired when minimumCount = 1 && producerRole.IsNone && not independent -> Ok(ChecklistRequired kind)
    | Some WireKeys.ChecklistRequired ->
        invalid $"a {WireKeys.ChecklistRequired} guard has a fixed minimumCount of 1 and no producerRole or independent constraint"
    | Some other -> invalid $"requirement '{other}' is not supported"

let private parsePlanException label element = result {
    let! entry = objectProperties label element [ "guardId"; "reason" ] [ "guardId"; "reason" ]
    let! guardId = requiredString label "guardId" entry
    let! reason = requiredString label "reason" entry
    return { GuardId = guardId; Reason = reason }
}

let private parseChecklistCriterion element = result {
    let label = "checklist criterion"
    let! criterion =
        objectProperties label element [ WireKeys.CriterionId; WireKeys.CriterionText; WireKeys.Files ] [ WireKeys.CriterionId; WireKeys.CriterionText ]
    let! id = requiredString label WireKeys.CriterionId criterion
    let! text = requiredString label WireKeys.CriterionText criterion
    let! filesJson = optionalArray WireKeys.Files criterion
    let! files = strings WireKeys.Files filesJson
    return ({ Id = id; Text = text; Files = files }: ChecklistCriterion)
}

let private parseChecklistResult element = result {
    let label = "checklist result"
    let! resultObject =
        objectProperties label element [ WireKeys.CriterionId; WireKeys.Outcome; WireKeys.EvidenceRefs; WireKeys.Reason ] [
            WireKeys.CriterionId
            WireKeys.Outcome
        ]
    let! id = requiredString label WireKeys.CriterionId resultObject
    let! outcomeText = requiredString label WireKeys.Outcome resultObject
    let! refsJson = optionalArray WireKeys.EvidenceRefs resultObject
    let! refs = strings WireKeys.EvidenceRefs refsJson
    let! reason = optionalString label WireKeys.Reason resultObject
    let! outcome =
        match outcomeText, reason, refs with
        | WireKeys.Passed, None, _ -> Ok(Passed refs)
        | WireKeys.Failed, None, _ -> Ok(Failed refs)
        | WireKeys.Passed, Some _, _ -> invalid $"a {WireKeys.Passed} result cannot carry a reason"
        | WireKeys.Failed, Some _, _ -> invalid $"a {WireKeys.Failed} result cannot carry a reason"
        | WireKeys.NotApplicable, Some text, [] -> Ok(NotApplicableCriterion text)
        | WireKeys.NotApplicable, _, _ -> invalid $"{WireKeys.NotApplicable} requires a reason and cannot carry evidence references"
        | _ -> invalid $"outcome must be '{WireKeys.Passed}', '{WireKeys.Failed}' or '{WireKeys.NotApplicable}'"
    return id, outcome
}

let private parseReviewItem element = result {
    let! item = objectProperties "review item" element [ "path"; "contentId" ] [ "path"; "contentId" ]
    let! path = requiredString "review item" "path" item
    let! contentId = requiredString "review item" "contentId" item
    return ({ Path = path; ContentId = contentId }: FileIdentity)
}

let private parseContractPatch element = result {
    let! typeObject =
        objectProperties "contract patch" element [
            "type"
            "id"
            "text"
            "target"
            "checkpoint"
            "kind"
            WireKeys.Requirement
            "minimumCount"
            "producerRole"
            "independent"
            "applicability"
            "waiver"
            "title"
            "parentId"
            "dependsOn"
        ] [ "type" ]
    let! patchType = requiredString "contract patch" "type" typeObject
    let! patch =
        match patchType with
        | "addAcceptanceCriterion"
        | "updateAcceptanceCriterion" -> objectProperties "contract patch" element [ "type"; "id"; "text" ] [ "type"; "id"; "text" ]
        | "addGuard" ->
            objectProperties "contract patch" element [
                "type"
                "id"
                "target"
                "checkpoint"
                "kind"
                WireKeys.Requirement
                "minimumCount"
                "producerRole"
                "independent"
                "applicability"
                "waiver"
            ] [ "type"; "id"; "target"; "checkpoint"; "kind" ]
        | "removeGuard"
        | "removeAcceptanceCriterion" -> objectProperties "contract patch" element [ "type"; "id" ] [ "type"; "id" ]
        | "setObjective"
        | "setScope"
        | "setNonGoals" -> objectProperties "contract patch" element [ "type"; "text" ] [ "type"; "text" ]
        | "addWorkItem" -> objectProperties "contract patch" element [ "type"; "id"; "title"; "parentId"; "dependsOn" ] [ "type"; "id"; "title" ]
        | "updateWorkItem" -> objectProperties "contract patch" element [ "type"; "id"; "title" ] [ "type"; "id"; "title" ]
        | "removeWorkItem" -> objectProperties "contract patch" element [ "type"; "id" ] [ "type"; "id" ]
        | "setDependencies" -> objectProperties "contract patch" element [ "type"; "id"; "dependsOn" ] [ "type"; "id"; "dependsOn" ]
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
        let! requirementText = optionalString "contract patch" WireKeys.Requirement patch
        let! minimumCount = optionalInteger "minimumCount" patch 1
        let! producerRole = optionalString "contract patch" "producerRole" patch
        let! independent = optionalBoolean "independent" patch false
        let! requirement = parseGuardRequirement requirementText kind minimumCount producerRole independent
        let! applicabilityText = optionalString "contract patch" "applicability" patch
        let! waiverText = optionalString "contract patch" "waiver" patch
        let! applicability =
            applicabilityText
            |> Option.map parseApplicability
            |> Option.defaultValue (Ok Always)
            |> Result.mapError renderError
        let! waiver =
            waiverText
            |> Option.map parseWaiver
            |> Option.defaultValue (Ok NotWaivable)
            |> Result.mapError renderError
        return
            ContractPatch.AddGuard {
                Id = id
                Target = target
                Checkpoint = checkpoint
                Requirement = requirement
                Applicability = applicability
                Waiver = waiver
            }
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

let private parseCommand element = result {
    let! rawType = requiredString "task_apply command" "type" element
    match rawType with
    | "start" ->
        let! command = commandObject "start" element [ "workItemId" ] [ "workItemId" ]
        let! id = requiredString "task_apply command" "workItemId" command
        return StartWorkItem id
    | "complete-work" ->
        let! command =
            commandObject "complete-work" element [ "workItemId"; "result"; "evidenceRefs" ] [ "workItemId"; "result" ]
        let! id = requiredString "task_apply command" "workItemId" command
        let! resultText = requiredString "task_apply command" "result" command
        let! evidenceJson = optionalArray "evidenceRefs" command
        let! evidenceRefs = strings "evidenceRefs" evidenceJson
        return CompleteWorkItem(id, { Result = resultText; EvidenceRefs = evidenceRefs })
    | "wait" ->
        let! command =
            commandObject "wait" element [ "workItemId"; "resumeCondition" ] [ "workItemId"; "resumeCondition" ]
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
        let! command =
            commandObject "rebind-owner" element [ "workItemId"; "role"; "agentId"; "reason" ] [ "workItemId"; "role"; "reason" ]
        let! id = requiredString "task_apply command" "workItemId" command
        let! role = requiredString "task_apply command" "role" command
        let! agentId = optionalString "task_apply command" "agentId" command
        let! reason = requiredString "task_apply command" "reason" command
        return RebindOwner(id, { Role = role; AgentId = agentId }, reason)
    | "add-evidence" ->
        let! command =
            commandObject "add-evidence" element [ "id"; "kind"; "source"; "summary"; "subject"; "producerRole"; "producerId"; "reference" ] [
                "id"
                "kind"
                "source"
                "summary"
            ]
        let! id = requiredString "task_apply command" "id" command
        let! kindText = requiredString "task_apply command" "kind" command
        let! kind = parseEvidenceKind kindText |> Result.mapError renderError
        let! source = requiredString "task_apply command" "source" command
        let! summary = requiredString "task_apply command" "summary" command
        let! subject = optionalString "task_apply command" "subject" command
        let! producerRole = optionalString "task_apply command" "producerRole" command
        let! producerId = optionalString "task_apply command" "producerId" command
        let! reference = optionalString "task_apply command" "reference" command
        return
            AddEvidence {
                Id = id
                Kind = kind
                Source = EvidenceSource source
                Subject = subject
                ProducerRole = producerRole
                ProducerId = producerId
                Reference = reference
                Summary = summary
            }
    | "supersede-evidence" ->
        let! command =
            commandObject "supersede-evidence" element [ "evidenceId"; "reason" ] [ "evidenceId"; "reason" ]
        let! id = requiredString "task_apply command" "evidenceId" command
        let! reason = requiredString "task_apply command" "reason" command
        return SupersedeEvidence(id, reason)
    | "verify" ->
        let! command =
            commandObject "verify" element [ "acceptanceId"; "evidenceRefs" ] [ "acceptanceId"; "evidenceRefs" ]
        let! id = requiredString "task_apply command" "acceptanceId" command
        let! refsJson = requiredArray "task_apply command" "evidenceRefs" command
        let! refs = strings "evidenceRefs" refsJson
        return VerifyAcceptanceCriterion(id, refs)
    | "add-guard" ->
        let! command =
            commandObject "add-guard" element [
                "id"
                "target"
                "checkpoint"
                "kind"
                WireKeys.Requirement
                "minimumCount"
                "producerRole"
                "independent"
                "applicability"
                "waiver"
            ] [ "id"; "target"; "checkpoint"; "kind" ]
        let! id = requiredString "task_apply command" "id" command
        let! targetText = requiredString "task_apply command" "target" command
        let! checkpointText = requiredString "task_apply command" "checkpoint" command
        let! kindText = requiredString "task_apply command" "kind" command
        let! target = parseGuardTarget targetText |> Result.mapError renderError
        let! checkpoint = parseGuardCheckpoint checkpointText |> Result.mapError renderError
        let! kind = parseEvidenceKind kindText |> Result.mapError renderError
        let! requirementText = optionalString "task_apply command" WireKeys.Requirement command
        let! minimumCount = optionalInteger "minimumCount" command 1
        let! producerRole = optionalString "task_apply command" "producerRole" command
        let! independent = optionalBoolean "independent" command false
        let! requirement = parseGuardRequirement requirementText kind minimumCount producerRole independent
        let! applicabilityText = optionalString "task_apply command" "applicability" command
        let! waiverText = optionalString "task_apply command" "waiver" command
        let! applicability =
            applicabilityText
            |> Option.map parseApplicability
            |> Option.defaultValue (Ok Always)
            |> Result.mapError renderError
        let! waiver =
            waiverText
            |> Option.map parseWaiver
            |> Option.defaultValue (Ok NotWaivable)
            |> Result.mapError renderError
        return
            AddGuard {
                Id = id
                Target = target
                Checkpoint = checkpoint
                Requirement = requirement
                Applicability = applicability
                Waiver = waiver
            }
    | "register-checklist" ->
        let! command =
            commandObject "register-checklist" element [ WireKeys.WorkItemId; WireKeys.Mandate; WireKeys.Criteria ] [
                WireKeys.WorkItemId
                WireKeys.Mandate
                WireKeys.Criteria
            ]
        let! workItemId = requiredString "task_apply command" WireKeys.WorkItemId command
        let! mandateText = requiredString "task_apply command" WireKeys.Mandate command
        let! mandate = parseEvidenceKind mandateText |> Result.mapError renderError
        let! criteriaJson = requiredArray "task_apply command" WireKeys.Criteria command
        let! criteria = criteriaJson |> List.map parseChecklistCriterion |> collectResults
        return RegisterChecklist { WorkItemId = workItemId; Mandate = mandate; Criteria = criteria }
    | "record-checklist-results" ->
        let! command =
            commandObject "record-checklist-results" element [
                WireKeys.WorkItemId
                WireKeys.Mandate
                WireKeys.ProducerRole
                WireKeys.ProducerId
                WireKeys.Results
            ] [ WireKeys.WorkItemId; WireKeys.Mandate; WireKeys.Results ]
        let! workItemId = requiredString "task_apply command" WireKeys.WorkItemId command
        let! mandateText = requiredString "task_apply command" WireKeys.Mandate command
        let! mandate = parseEvidenceKind mandateText |> Result.mapError renderError
        let! producerRole = optionalString "task_apply command" WireKeys.ProducerRole command
        let! producerId = optionalString "task_apply command" WireKeys.ProducerId command
        let! resultsJson = requiredArray "task_apply command" WireKeys.Results command
        let! results = resultsJson |> List.map parseChecklistResult |> collectResults
        return
            RecordChecklistResults {
                WorkItemId = workItemId
                Mandate = mandate
                ProducerRole = producerRole
                ProducerId = producerId
                Results = results
            }
    | "establish-change-baseline" ->
        let! command =
            commandObject "establish-change-baseline" element [ "repository"; "baseBranch" ] [ "repository" ]
        let! repository = requiredString "task_apply command" "repository" command
        let! baseBranch = optionalString "task_apply command" "baseBranch" command
        do!
            if repository.Length < 1 || repository.Length > 2048 then
                invalid "repository must have 1 to 2048 characters"
            else
                Ok()
        do!
            match baseBranch with
            | Some value when value.Length < 1 || value.Length > 256 -> invalid "baseBranch must have 1 to 256 characters"
            | _ -> Ok()
        return EstablishChangeBaseline({ Repository = repository; BaseBranch = baseBranch }: ChangeBaselineRequest)
    | "approve-plan" ->
        let! command = commandObject "approve-plan" element [ "notApplicable"; "waive" ] []
        let! notApplicableJson = optionalArray "notApplicable" command
        let! notApplicable = notApplicableJson |> List.map (parsePlanException "notApplicable") |> collectResults
        let! waiveJson = optionalArray "waive" command
        let! waive = waiveJson |> List.map (parsePlanException "waive") |> collectResults
        return ApprovePlan { NotApplicable = notApplicable; Waived = waive }
    | "resume-task" ->
        let! command = commandObject "resume-task" element [ "resolution" ] [ "resolution" ]
        let! resolution = requiredString "task_apply command" "resolution" command
        return ResumeTask resolution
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
        let! command =
            commandObject "add-decision" element [ "kind"; "targets"; "rationale" ] [ "kind"; "targets"; "rationale" ]
        let! kindText = requiredString "task_apply command" "kind" command
        let! kind = parseDecisionKind kindText |> Result.mapError renderError
        let! targetsJson = requiredArray "task_apply command" "targets" command
        let! targetsText = strings "targets" targetsJson
        let! targets =
            targetsText
            |> List.map parseDecisionTarget
            |> List.map (Result.mapError renderError)
            |> collectResults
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
        let! command =
            commandObject "resolve-question" element [ "questionId"; "decisionRef" ] [ "questionId"; "decisionRef" ]
        let! id = requiredString "task_apply command" "questionId" command
        let! reference = requiredString "task_apply command" "decisionRef" command
        return ResolveQuestion(id, DecisionRef reference)
    | "reopen" ->
        let! command =
            commandObject "reopen" element [ "reason"; "targets"; "decisionRef" ] [ "reason"; "targets" ]
        let! reason = requiredString "task_apply command" "reason" command
        let! targetsJson = requiredArray "task_apply command" "targets" command
        let! targetsText = strings "targets" targetsJson
        let! targets =
            targetsText
            |> List.map parseReopenTarget
            |> List.map (Result.mapError renderError)
            |> collectResults
        let! decisionRef = parseDecisionRef "decisionRef" command
        return ReopenTask { Reason = reason; DecisionRef = decisionRef; Targets = targets }
    | "apply-contract-patch" ->
        let! command = commandObject "apply-contract-patch" element [ "patch"; "decisionRef" ] [ "patch" ]
        let! patchJson =
            match property "patch" command with
            | Some value -> Ok value
            | None -> invalid "task_apply command is missing property 'patch'"
        let! patch = parseContractPatch patchJson
        let! decisionRef = parseDecisionRef "decisionRef" command
        return ApplyContractPatch(patch, decisionRef)
    | "reconcile-contract-drift" ->
        let! command = commandObject "reconcile-contract-drift" element [ "plan" ] [ "plan" ]
        let! planJson =
            match property "plan" command with
            | Some value -> Ok value
            | None -> invalid "task_apply command is missing property 'plan'"
        let! typeObject =
            objectProperties "reconciliation plan" planJson [ "type"; "objective"; "scope"; "nonGoals"; "acceptanceCriteria" ] [ "type" ]
        let! planType = requiredString "reconciliation plan" "type" typeObject
        let! planObject =
            match planType with
            | "acceptExternalContract" -> objectProperties "reconciliation plan" planJson [ "type" ] [ "type" ]
            | "restoreCanonicalContract" ->
                objectProperties "reconciliation plan" planJson [ "type"; "objective"; "scope"; "nonGoals"; "acceptanceCriteria" ] [
                    "type"
                    "objective"
                    "scope"
                    "nonGoals"
                    "acceptanceCriteria"
                ]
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
                    return
                        ReconciliationPlan.RestoreCanonicalContract {
                            Objective = objective
                            Scope = scope
                            NonGoals = nonGoals
                            AcceptanceCriteria = criteria
                        }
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
        let! command =
            commandObject "complete-task" element [ "state"; "evidenceSummary"; "next" ] [ "state"; "evidenceSummary"; "next" ]
        let! state = requiredString "task_apply command" "state" command
        let! evidenceSummary = requiredString "task_apply command" "evidenceSummary" command
        let! next = requiredString "task_apply command" "next" command
        return CompleteTask { State = state; EvidenceSummary = evidenceSummary; Next = next }
    | _ -> return! invalid $"task_apply command type '{rawType}' is not supported"
}

let private isFingerprint (text: string) =
    text.Length = 64 && text |> Seq.forall (fun c -> Char.IsAsciiDigit c || (c >= 'a' && c <= 'f'))

// task_apply and task_preview take the same command; only task_apply may carry a preview fingerprint.
let private parseCommandRequest name (arguments: JsonElement) = result {
    let label = $"{name} arguments"
    let required = [ "projectRoot"; "taskId"; "expectedStateRevision"; "command" ]
    let allowed = if name = "task_apply" then required @ [ "previewFingerprint" ] else required
    let! args = objectProperties label arguments allowed required
    let! rootText = requiredString label "projectRoot" args
    let! root = validateProjectRoot rootText
    let! id = requiredString label "taskId" args
    let! revision = requiredInteger label "expectedStateRevision" args
    if revision < 0 then
        return! invalid "property 'expectedStateRevision' must be non-negative"
    let! commandJson =
        match property "command" args with
        | Some value -> Ok value
        | None -> invalid $"{label} is missing property 'command'"
    let! command = parseCommand commandJson
    let! fingerprint = optionalString label "previewFingerprint" args
    if fingerprint |> Option.exists (isFingerprint >> not) then
        return! invalid "property 'previewFingerprint' must be a 64-character lowercase hexadecimal string"
    return {
        Root = root
        TaskId = id
        ExpectedStateRevision = revision
        Command = command
        PreviewFingerprint = fingerprint
    }
}

let private parseInspect (arguments: JsonElement) = result {
    let label = "task_inspect arguments"
    let required = [ "projectRoot"; "taskId"; "repository"; "scope"; "snapshot"; "path"; "reviewBase"; "contentId" ]
    let! args = objectProperties label arguments required required
    let! rootText = requiredString label "projectRoot" args
    let! root = validateProjectRoot rootText
    let! id = requiredString label "taskId" args
    if not (System.Text.RegularExpressions.Regex.IsMatch(id, "^[A-Za-z]+-[0-9]+$")) then
        return! invalid "property 'taskId' must match the task-id pattern"
    let! repository = requiredString label "repository" args
    if repository.Length < 1 || repository.Length > 255 then
        return! invalid "repository must have 1 to 255 characters"
    let! scope = requiredString label "scope" args
    let! _ = parseEvidenceKind scope |> Result.mapError renderError
    let! snapshot = requiredString label "snapshot" args
    if snapshot.Length < 1 || snapshot.Length > 512 then
        return! invalid "snapshot must have 1 to 512 characters"
    let! path = requiredString label "path" args
    if path.Length < 1 || path.Length > 4096 then
        return! invalid "path must have 1 to 4096 characters"
    let! reviewBase = requiredString label "reviewBase" args
    if reviewBase.Length < 1 || reviewBase.Length > 512 then
        return! invalid "reviewBase must have 1 to 512 characters"
    let! contentId = requiredString label "contentId" args
    if contentId.Length < 1 || contentId.Length > 80 then
        return! invalid "contentId must have 1 to 80 characters"
    return
        ({
            Root = root
            TaskId = id
            Repository = repository
            Scope = scope
            Snapshot = snapshot
            Path = path
            ReviewBase = reviewBase
            ContentId = contentId
        }
        : InspectOperation)
}

type private ParsedOperation =
    | TaskOperation of Operation
    | Inspect of InspectOperation

let private parseOperation name (arguments: JsonElement) =
    match name with
    | "task_create" -> parseCreate arguments |> Result.map TaskOperation
    | "task_get" -> result {
        let! args =
            objectProperties "task_get arguments" arguments [ "projectRoot"; "taskId" ] [ "projectRoot"; "taskId" ]
        let! rootText = requiredString "task_get arguments" "projectRoot" args
        let! root = validateProjectRoot rootText
        let! id = requiredString "task_get arguments" "taskId" args
        return TaskOperation(GetTask { Root = root; TaskId = id })
      }
    | "task_validate" -> result {
        let! args =
            objectProperties "task_validate arguments" arguments [ "projectRoot"; "taskId" ] [ "projectRoot"; "taskId" ]
        let! rootText = requiredString "task_validate arguments" "projectRoot" args
        let! root = validateProjectRoot rootText
        let! id = requiredString "task_validate arguments" "taskId" args
        return TaskOperation(ValidateTask { Root = root; TaskId = id })
      }
    | "task_apply" -> parseCommandRequest "task_apply" arguments |> Result.map (ApplyTask >> TaskOperation)
    | "task_inspect" -> parseInspect arguments |> Result.map Inspect
    | _ -> invalid $"tool '{name}' is not registered"

let private parseProjection name (arguments: JsonElement) = result {
    let pagination = if name = "task_ready" then [ "offset"; "limit" ] else []
    let! args =
        objectProperties $"{name} arguments" arguments ([ "projectRoot"; "taskId" ] @ pagination) [ "projectRoot"; "taskId" ]
    let! rootText = requiredString $"{name} arguments" "projectRoot" args
    let! root = validateProjectRoot rootText
    let! id = requiredString $"{name} arguments" "taskId" args
    let! offset = optionalInteger "offset" args 0
    let! limit = optionalInteger "limit" args 25
    if offset < 0 then
        return! invalid "property 'offset' must be non-negative"
    if limit < 1 || limit > 100 then
        return! invalid "property 'limit' must be between 1 and 100"
    return {
        Root = root
        TaskId = id
        Ready = name = "task_ready"
        Offset = offset
        Limit = limit
    }
}

let private parseChanges (arguments: JsonElement) = result {
    let label = "task_changes arguments"
    let! args =
        objectProperties label arguments [ "projectRoot"; "taskId"; "repository"; "scope"; "view"; "offset"; "limit" ] [
            "projectRoot"
            "taskId"
            "repository"
            "scope"
        ]
    let! rootText = requiredString label "projectRoot" args
    let! root = validateProjectRoot rootText
    let! id = requiredString label "taskId" args
    let! repository = requiredString label "repository" args
    do!
        if repository.Length < 1 || repository.Length > 255 then
            invalid "repository must have 1 to 255 characters"
        else
            Ok()
    let! scope = requiredString label "scope" args
    let! _ = parseEvidenceKind scope |> Result.mapError renderError
    let! viewText = optionalString label "view" args
    let! viewAll =
        match viewText with
        | None
        | Some "remaining" -> Ok false
        | Some "all" -> Ok true
        | Some _ -> invalid "view must be 'remaining' or 'all'"
    let! offset = optionalInteger "offset" args 0
    let! limit = optionalInteger "limit" args 25
    if offset < 0 then
        return! invalid "property 'offset' must be non-negative"
    if limit < 1 || limit > 100 then
        return! invalid "property 'limit' must be between 1 and 100"
    return
        ({
            Root = root
            TaskId = id
            Repository = repository
            Scope = scope
            ViewAll = viewAll
            Offset = offset
            Limit = limit
        }
        : ChangesOperation)
}

let private parseReview (arguments: JsonElement) = result {
    let label = "task_review arguments"
    let required = [ "projectRoot"; "taskId"; "expectedStateRevision"; "repository"; "scope"; "snapshot"; "items" ]
    let! args = objectProperties label arguments required required
    let! rootText = requiredString label "projectRoot" args
    let! root = validateProjectRoot rootText
    let! id = requiredString label "taskId" args
    let! revision = requiredInteger label "expectedStateRevision" args
    if revision < 0 then
        return! invalid "property 'expectedStateRevision' must be non-negative"
    let! repository = requiredString label "repository" args
    if repository.Length < 1 || repository.Length > 255 then
        return! invalid "repository must have 1 to 255 characters"
    let! scopeText = requiredString label "scope" args
    let! scope = parseEvidenceKind scopeText |> Result.mapError renderError
    let! snapshot = requiredString label "snapshot" args
    let! itemsJson = requiredArray label "items" args
    let! items = itemsJson |> List.map parseReviewItem |> collectResults
    return
        ({
            Root = root
            TaskId = id
            ExpectedStateRevision = revision
            Submission = {
                Repository = repository
                ReviewScope = scope
                Snapshot = snapshot
                Items = items
            }
        }
        : ReviewOperation)
}

let private parseProfileQuery name (arguments: JsonElement) = result {
    let fields = if name = "profile_get" then [ "projectRoot"; "profile" ] else [ "projectRoot" ]
    let! args = objectProperties $"{name} arguments" arguments fields fields
    let! rootText = requiredString $"{name} arguments" "projectRoot" args
    let! root = validateProjectRoot rootText
    let! profileId =
        if name = "profile_get" then
            requiredString $"{name} arguments" "profile" args |> Result.map Some
        else
            Ok None
    return root, profileId
}

let private parseClean (arguments: JsonElement) = result {
    let! args =
        objectProperties "task_clean arguments" arguments [ "projectRoot"; "taskId"; "operation" ] [ "projectRoot"; "taskId"; "operation" ]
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

let private parseReport (arguments: JsonElement) = result {
    let label = "report arguments"
    let required = [ "projectRoot"; "component"; "expected"; "observed"; "evidence"; "blocking" ]
    let! args =
        objectProperties label arguments (required @ [ "taskId"; "occurredAt"; "workaround" ]) required
    let! rootText = requiredString label "projectRoot" args
    let! root = validateProjectRoot rootText
    let! taskId = optionalString label "taskId" args
    let! componentName = requiredString label "component" args
    let! expected = requiredString label "expected" args
    let! observed = requiredString label "observed" args
    let! evidenceItems = requiredArray label "evidence" args
    let! evidence = strings "evidence" evidenceItems
    let! occurredAt = optionalString label "occurredAt" args
    let! blocking = optionalBoolean "blocking" args false
    let! workaround = optionalString label "workaround" args
    return
        root,
        ({
            TaskId = taskId
            Component = componentName
            Expected = expected
            Observed = observed
            Evidence = evidence
            OccurredAt = occurredAt
            Blocking = blocking
            Workaround = workaround
        }
        : BacklogReportInput)
}

let private parseProposal (element: JsonElement) = result {
    let label = "proposal"
    let! args =
        objectProperties label element [ "action"; "workItemRef"; "title"; "summary" ] [ "action"; "title"; "summary" ]
    let! action = requiredString label "action" args
    let! reference = optionalString label "workItemRef" args
    let! title = requiredString label "title" args
    let! summary = requiredString label "summary" args
    return ({ Action = action; WorkItemRef = reference; Title = title; Summary = summary }: ProposalInput)
}

let private parseBacklogReview (arguments: JsonElement) = result {
    let label = "backlog_review arguments"
    let required = [
        "projectRoot"
        "reportIds"
        "classification"
        "rootCause"
        "currentlyRelevant"
        "relevanceFinding"
        "evidence"
        "priority"
    ]
    let! args =
        objectProperties label arguments (required @ [ "duplicateOf"; "relatedReportIds"; "dependencies"; "proposals" ]) required
    let! rootText = requiredString label "projectRoot" args
    let! root = validateProjectRoot rootText
    let! reportItems = requiredArray label "reportIds" args
    let! reportIds = strings "reportIds" reportItems
    let! duplicateItems = optionalArray "duplicateOf" args
    let! duplicateOf = strings "duplicateOf" duplicateItems
    let! relatedItems = optionalArray "relatedReportIds" args
    let! related = strings "relatedReportIds" relatedItems
    let! classification = requiredString label "classification" args
    let! rootCause = requiredString label "rootCause" args
    let! currentlyRelevant = optionalBoolean "currentlyRelevant" args false
    let! finding = requiredString label "relevanceFinding" args
    let! evidenceItems = requiredArray label "evidence" args
    let! evidence = strings "evidence" evidenceItems
    let! priority = requiredString label "priority" args
    let! dependencyItems = optionalArray "dependencies" args
    let! dependencies = strings "dependencies" dependencyItems
    let! proposalItems = optionalArray "proposals" args
    let! proposals = proposalItems |> List.map parseProposal |> collectResults
    return
        root,
        ({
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
        : BacklogReviewInput)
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

let private succeed (field: string) (value: JsonNode) =
    let payload = JsonObject()
    payload["ok"] <- node true
    payload[field] <- value
    McpAdapter.result false payload

let private cleanResult (cleaned: CleanResult) =
    let result = JsonObject()
    result["taskId"] <- node cleaned.TaskId
    result["operation"] <- node (if cleaned.Operation = CleanOperation.Cleanup then "cleanup" else "archive")
    result["stateRevision"] <- node cleaned.StateRevision
    result["archivePath"] <-
        match cleaned.ArchivePath with
        | Some path -> node path
        | None -> null
    result

let private previewResult (request: ApplyOperation) (preview: TrustedPreview option) =
    let result = JsonObject()
    result["taskId"] <- node request.TaskId
    result["stateRevision"] <- node request.ExpectedStateRevision
    result["requiresUserAuthority"] <- node preview.IsSome

    match preview with
    | Some trusted ->
        result["operation"] <- node trusted.Operation
        result["decisionKind"] <- node (decisionKindToString trusted.Kind)
        result["target"] <- node (decisionTargetToString trusted.Target)
        result["facts"] <- trusted.Facts
        result["previewFingerprint"] <- node trusted.Fingerprint
    | None -> ()

    result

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
    McpAdapter.result true payload

// Inline schemas keep MCP clients aligned with the accepted tool argument grammar.
let private toolCatalog =
    """[{"name":"profile_list","description":"List effective Workflow profile summaries for a project without detailed guidance.","inputSchema":{"type":"object","additionalProperties":false,"required":["projectRoot"],"properties":{"projectRoot":{"type":"string","minLength":1}}}},{"name":"profile_get","description":"Read the selected effective Workflow profile, including capabilities, policy and semantic guidance.","inputSchema":{"type":"object","additionalProperties":false,"required":["projectRoot","profile"],"properties":{"projectRoot":{"type":"string","minLength":1},"profile":{"type":"string","minLength":1}}}},{"name":"task_create","description":"Create a Workflow task using the strict DTO boundary.","inputSchema":{"type":"object","additionalProperties":false,"required":["projectRoot","taskId","title","kind","acceptanceCriteria","workItems"],"properties":{"projectRoot":{"type":"string","minLength":1},"taskId":{"type":"string","pattern":"^[A-Za-z]+-[0-9]+$"},"title":{"type":"string","minLength":1},"kind":{"type":"string","enum":["execution","research"]},"profile":{"type":"string","minLength":1},"acceptanceCriteria":{"type":"array","minItems":1,"items":{"type":"object","additionalProperties":false,"required":["id","text"],"properties":{"id":{"type":"string","pattern":"^AC[0-9]+$"},"text":{"type":"string","minLength":1}}}},"workItems":{"type":"array","minItems":1,"items":{"type":"object","additionalProperties":false,"required":["id","title","children"],"properties":{"id":{"type":"string","pattern":"^W[0-9]+(\\.[0-9]+)*$"},"title":{"type":"string","minLength":1},"dependsOn":{"type":"array","items":{"type":"string","pattern":"^W[0-9]+(\\.[0-9]+)*$"}},"children":{"type":"array","items":{"$ref":"#/$defs/workItem"}}}}}},"$defs":{"workItem":{"type":"object","additionalProperties":false,"required":["id","title","children"],"properties":{"id":{"type":"string","pattern":"^W[0-9]+(\\.[0-9]+)*$"},"title":{"type":"string","minLength":1},"dependsOn":{"type":"array","items":{"type":"string","pattern":"^W[0-9]+(\\.[0-9]+)*$"}},"children":{"type":"array","items":{"$ref":"#/$defs/workItem"}}}}}}},{"name":"task_status","description":"Read a compact lenient Workflow status projection without changing state.","inputSchema":{"type":"object","additionalProperties":false,"required":["projectRoot","taskId"],"properties":{"projectRoot":{"type":"string","minLength":1},"taskId":{"type":"string","pattern":"^[A-Za-z]+-[0-9]+$"}}}},{"name":"task_ready","description":"Read a compact registry-validated start-readiness projection without changing state.","inputSchema":{"type":"object","additionalProperties":false,"required":["projectRoot","taskId"],"properties":{"projectRoot":{"type":"string","minLength":1},"taskId":{"type":"string","pattern":"^[A-Za-z]+-[0-9]+$"},"offset":{"type":"integer","minimum":0},"limit":{"type":"integer","minimum":1,"maximum":100}}}},{"name":"task_get","description":"Read a Workflow task without changing state.","inputSchema":{"type":"object","additionalProperties":false,"required":["projectRoot","taskId"],"properties":{"projectRoot":{"type":"string","minLength":1},"taskId":{"type":"string","pattern":"^[A-Za-z]+-[0-9]+$"}}}},{"name":"task_apply","description":"Apply one Workflow command with expectedStateRevision CAS. User-authority operations fail closed with structured authority remediation. A matching task_preview fingerprint selects a compact native prompt; the consumer is responsible for presenting the proposal and material effects to the User.","inputSchema":{"type":"object","additionalProperties":false,"required":["projectRoot","taskId","expectedStateRevision","command"],"properties":{"projectRoot":{"type":"string","minLength":1},"taskId":{"type":"string","pattern":"^[A-Za-z]+-[0-9]+$"},"expectedStateRevision":{"type":"integer","minimum":0},"previewFingerprint":{"type":"string","pattern":"^[0-9a-f]{64}$"},"command":{"oneOf":[{"type":"object","additionalProperties":false,"required":["type","workItemId"],"properties":{"type":{"const":"start"},"workItemId":{"type":"string"}}},{"type":"object","additionalProperties":false,"required":["type","workItemId","result"],"properties":{"type":{"const":"complete-work"},"workItemId":{"type":"string"},"result":{"type":"string","minLength":1},"evidenceRefs":{"type":"array","items":{"type":"string"}}}},{"type":"object","additionalProperties":false,"required":["type","workItemId","resumeCondition"],"properties":{"type":{"const":"wait"},"workItemId":{"type":"string"},"resumeCondition":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type","workItemId","blocker"],"properties":{"type":{"const":"block"},"workItemId":{"type":"string"},"blocker":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type","workItemId"],"properties":{"type":{"const":"resume"},"workItemId":{"type":"string"},"observationRef":{"type":"string"}}},{"type":"object","additionalProperties":false,"required":["type","workItemId","role","reason"],"properties":{"type":{"const":"rebind-owner"},"workItemId":{"type":"string"},"role":{"type":"string","minLength":1},"agentId":{"type":"string"},"reason":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type","id","kind","source","summary"],"properties":{"type":{"const":"add-evidence"},"id":{"type":"string","pattern":"^E[0-9]+$"},"kind":{"type":"string","minLength":1,"maxLength":64,"pattern":"^[a-z][a-z0-9]*(?:-[a-z0-9]+)*(?![\\s\\S])"},"source":{"type":"string","minLength":1},"summary":{"type":"string","minLength":1},"subject":{"type":"string"},"producerRole":{"type":"string"},"producerId":{"type":"string"},"reference":{"type":"string"}}},{"type":"object","additionalProperties":false,"required":["type","evidenceId","reason"],"properties":{"type":{"const":"supersede-evidence"},"evidenceId":{"type":"string","pattern":"^E[0-9]+$"},"reason":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type","acceptanceId","evidenceRefs"],"properties":{"type":{"const":"verify"},"acceptanceId":{"type":"string","pattern":"^AC[0-9]+$"},"evidenceRefs":{"type":"array","minItems":1,"items":{"type":"string","minLength":1}}}},{"type":"object","additionalProperties":false,"required":["type","id","target","checkpoint","kind"],"properties":{"type":{"const":"add-guard"},"id":{"type":"string","pattern":"^G[0-9]+$"},"target":{"oneOf":[{"const":"task"},{"type":"string","pattern":"^workItem:W[0-9]+(\\.[0-9]+)*$"}]},"checkpoint":{"type":"string","enum":["beforeStart","beforeComplete"]},"kind":{"type":"string","minLength":1,"maxLength":64,"pattern":"^[a-z][a-z0-9]*(?:-[a-z0-9]+)*(?![\\s\\S])"},"requirement":{"type":"string","enum":["evidenceRequired","checklistRequired"]},"minimumCount":{"type":"integer","minimum":1},"producerRole":{"type":"string"},"independent":{"type":"boolean"},"applicability":{"oneOf":[{"const":"always"},{"type":"string","pattern":"^explicitDecision:(coordinator|user)$"}]},"waiver":{"oneOf":[{"const":"notWaivable"},{"type":"string","pattern":"^waivableBy:(coordinator|user)$"}]}}},{"type":"object","additionalProperties":false,"required":["type"],"properties":{"type":{"const":"approve-plan"},"notApplicable":{"type":"array","items":{"type":"object","additionalProperties":false,"required":["guardId","reason"],"properties":{"guardId":{"type":"string","pattern":"^G[0-9]+$"},"reason":{"type":"string","minLength":1}}}},"waive":{"type":"array","items":{"type":"object","additionalProperties":false,"required":["guardId","reason"],"properties":{"guardId":{"type":"string","pattern":"^G[0-9]+$"},"reason":{"type":"string","minLength":1}}}}}},{"type":"object","additionalProperties":false,"required":["type","resolution"],"properties":{"type":{"const":"resume-task"},"resolution":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type","guardId"],"properties":{"type":{"const":"mark-not-applicable"},"guardId":{"type":"string","pattern":"^G[0-9]+$"},"decisionRef":{"type":"string","pattern":"^D[0-9]+$"}}},{"type":"object","additionalProperties":false,"required":["type","guardId"],"properties":{"type":{"const":"waive-guard"},"guardId":{"type":"string","pattern":"^G[0-9]+$"},"decisionRef":{"type":"string","pattern":"^D[0-9]+$"}}},{"type":"object","additionalProperties":false,"required":["type","kind","targets","rationale"],"properties":{"type":{"const":"add-decision"},"kind":{"type":"string","enum":["userDecision","designDecision","assumption","policyApplication","contractRevision","applicabilityDecision","waiverDecision"]},"targets":{"type":"array","minItems":1,"items":{"oneOf":[{"type":"string","pattern":"^waiveAcceptance:AC[0-9]+$"},{"type":"string","pattern":"^guardDisposition:G[0-9]+$"},{"type":"string","pattern":"^skipWorkItem:W[0-9]+(\\.[0-9]+)*$"},{"type":"string","pattern":"^requirementChange:W[0-9]+(\\.[0-9]+)*$"},{"type":"string","pattern":"^contractPatch:.+$"},{"type":"string","pattern":"^reopenTask:[A-Za-z]+-[0-9]+[|](task|(acceptance:AC[0-9]+|workItem:W[0-9]+(\\.[0-9]+)*|guard:G[0-9]+)(;(acceptance:AC[0-9]+|workItem:W[0-9]+(\\.[0-9]+)*|guard:G[0-9]+))*)$"},{"type":"string","pattern":"^questionResolution:Q[0-9]+$"},{"type":"string","pattern":"^reclassify:.+$"},{"type":"string","pattern":"^other:.+$"}]}},"rationale":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type","id","text","impact"],"properties":{"type":{"const":"add-question"},"id":{"type":"string","pattern":"^Q[0-9]+$"},"text":{"type":"string","minLength":1},"impact":{"oneOf":[{"const":"taskWide"},{"type":"string","pattern":"^workItems:W[0-9]+(\\.[0-9]+)*(,W[0-9]+(\\.[0-9]+)*)*$"}]}}},{"type":"object","additionalProperties":false,"required":["type","questionId","decisionRef"],"properties":{"type":{"const":"resolve-question"},"questionId":{"type":"string","pattern":"^Q[0-9]+$"},"decisionRef":{"type":"string","pattern":"^D[0-9]+$"}}},{"type":"object","additionalProperties":false,"required":["type","reason","targets"],"properties":{"type":{"const":"reopen"},"reason":{"type":"string","minLength":1},"targets":{"type":"array","minItems":1,"items":{"oneOf":[{"const":"task"},{"type":"string","pattern":"^acceptance:AC[0-9]+$"},{"type":"string","pattern":"^workItem:W[0-9]+(\\.[0-9]+)*$"},{"type":"string","pattern":"^guard:G[0-9]+$"}]}},"decisionRef":{"type":"string","pattern":"^D[0-9]+$"}}},{"type":"object","additionalProperties":false,"required":["type","patch"],"properties":{"type":{"const":"apply-contract-patch"},"patch":{"oneOf":[{"type":"object","additionalProperties":false,"required":["type","id","text"],"properties":{"type":{"const":"addAcceptanceCriterion"},"id":{"type":"string","pattern":"^AC[0-9]+$"},"text":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type","id","text"],"properties":{"type":{"const":"updateAcceptanceCriterion"},"id":{"type":"string","pattern":"^AC[0-9]+$"},"text":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type","id","target","checkpoint","kind"],"properties":{"type":{"const":"addGuard"},"id":{"type":"string","pattern":"^G[0-9]+$"},"target":{"oneOf":[{"const":"task"},{"type":"string","pattern":"^workItem:W[0-9]+(\\.[0-9]+)*$"}]},"checkpoint":{"type":"string","enum":["beforeStart","beforeComplete"]},"kind":{"type":"string","minLength":1,"maxLength":64,"pattern":"^[a-z][a-z0-9]*(?:-[a-z0-9]+)*(?![\\s\\S])"},"requirement":{"type":"string","enum":["evidenceRequired","checklistRequired"]},"minimumCount":{"type":"integer","minimum":1},"producerRole":{"type":"string"},"independent":{"type":"boolean"},"applicability":{"oneOf":[{"const":"always"},{"type":"string","pattern":"^explicitDecision:(coordinator|user)$"}]},"waiver":{"oneOf":[{"const":"notWaivable"},{"type":"string","pattern":"^waivableBy:(coordinator|user)$"}]}}},{"type":"object","additionalProperties":false,"required":["type","id"],"properties":{"type":{"const":"removeGuard"},"id":{"type":"string","pattern":"^G[0-9]+$"}}},{"type":"object","additionalProperties":false,"required":["type","id"],"properties":{"type":{"const":"removeAcceptanceCriterion"},"id":{"type":"string","pattern":"^AC[0-9]+$"}}},{"type":"object","additionalProperties":false,"required":["type","text"],"properties":{"type":{"const":"setObjective"},"text":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type","text"],"properties":{"type":{"const":"setScope"},"text":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type","text"],"properties":{"type":{"const":"setNonGoals"},"text":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type","id","title"],"properties":{"type":{"const":"addWorkItem"},"id":{"type":"string","pattern":"^W[0-9]+(\\.[0-9]+)*$"},"title":{"type":"string","minLength":1},"parentId":{"type":"string","pattern":"^W[0-9]+(\\.[0-9]+)*$"},"dependsOn":{"type":"array","items":{"type":"string","pattern":"^W[0-9]+(\\.[0-9]+)*$"}}}},{"type":"object","additionalProperties":false,"required":["type","id","title"],"properties":{"type":{"const":"updateWorkItem"},"id":{"type":"string","pattern":"^W[0-9]+(\\.[0-9]+)*$"},"title":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type","id"],"properties":{"type":{"const":"removeWorkItem"},"id":{"type":"string","pattern":"^W[0-9]+(\\.[0-9]+)*$"}}},{"type":"object","additionalProperties":false,"required":["type","id","dependsOn"],"properties":{"type":{"const":"setDependencies"},"id":{"type":"string","pattern":"^W[0-9]+(\\.[0-9]+)*$"},"dependsOn":{"type":"array","items":{"type":"string","pattern":"^W[0-9]+(\\.[0-9]+)*$"}}}}]},"decisionRef":{"type":"string","pattern":"^D[0-9]+$"}}},{"type":"object","additionalProperties":false,"required":["type","plan"],"properties":{"type":{"const":"reconcile-contract-drift"},"plan":{"oneOf":[{"type":"object","additionalProperties":false,"required":["type"],"properties":{"type":{"const":"acceptExternalContract"}}},{"type":"object","additionalProperties":false,"required":["type","objective","scope","nonGoals","acceptanceCriteria"],"properties":{"type":{"const":"restoreCanonicalContract"},"objective":{"type":"string"},"scope":{"type":"string"},"nonGoals":{"type":"string"},"acceptanceCriteria":{"type":"array","items":{"type":"object","additionalProperties":false,"required":["id","text"],"properties":{"id":{"type":"string","pattern":"^AC[0-9]+$"},"text":{"type":"string","minLength":1}}}}}}]}}},{"type":"object","additionalProperties":false,"required":["type","reason"],"properties":{"type":{"const":"reclassify-task"},"kind":{"type":"string","enum":["execution","research"]},"profile":{"type":"string","minLength":1},"reason":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type"],"properties":{"type":{"const":"reconcile-profile-drift"}}},{"type":"object","additionalProperties":false,"required":["type","state","evidenceSummary","next"],"properties":{"type":{"const":"complete-task"},"state":{"type":"string","minLength":1},"evidenceSummary":{"type":"string","minLength":1},"next":{"type":"string","minLength":1}}},{"type":"object","additionalProperties":false,"required":["type","workItemId","mandate","criteria"],"properties":{"type":{"const":"register-checklist"},"workItemId":{"type":"string","pattern":"^W[0-9]+([.][0-9]+)*$"},"mandate":{"type":"string","minLength":1,"maxLength":64,"pattern":"^[a-z][a-z0-9]*(?:-[a-z0-9]+)*(?![\\s\\S])"},"criteria":{"type":"array","minItems":1,"maxItems":100,"items":{"type":"object","additionalProperties":false,"required":["id","text"],"properties":{"id":{"type":"string","pattern":"^C[0-9]+$"},"text":{"type":"string","minLength":1,"maxLength":1000},"files":{"type":"array","maxItems":32,"items":{"type":"string","minLength":1,"maxLength":512}}}}}}},{"type":"object","additionalProperties":false,"required":["type","workItemId","mandate","results"],"properties":{"type":{"const":"record-checklist-results"},"workItemId":{"type":"string","pattern":"^W[0-9]+([.][0-9]+)*$"},"mandate":{"type":"string","minLength":1,"maxLength":64,"pattern":"^[a-z][a-z0-9]*(?:-[a-z0-9]+)*(?![\\s\\S])"},"producerRole":{"type":"string"},"producerId":{"type":"string"},"results":{"type":"array","minItems":1,"maxItems":100,"items":{"type":"object","additionalProperties":false,"required":["id","outcome"],"properties":{"id":{"type":"string","pattern":"^C[0-9]+$"},"outcome":{"type":"string","enum":["passed","failed","notApplicable"]},"evidenceRefs":{"type":"array","minItems":1,"maxItems":16,"items":{"type":"string","pattern":"^E[0-9]+$"}},"reason":{"type":"string","minLength":1,"maxLength":1000}}}}}},{"type":"object","additionalProperties":false,"required":["type","repository"],"properties":{"type":{"const":"establish-change-baseline"},"repository":{"type":"string","minLength":1,"maxLength":2048},"baseBranch":{"type":"string","minLength":1,"maxLength":256}}}]}}}},{"name":"task_review","description":"Record inspected review identities for one repository and evidence scope with expectedStateRevision CAS, returning the new revision and that scope's coverage counts without task state or other scopes.","inputSchema":{"type":"object","additionalProperties":false,"required":["projectRoot","taskId","expectedStateRevision","repository","scope","snapshot","items"],"properties":{"projectRoot":{"type":"string","minLength":1},"taskId":{"type":"string","pattern":"^[A-Za-z]+-[0-9]+$"},"expectedStateRevision":{"type":"integer","minimum":0},"repository":{"type":"string","minLength":1,"maxLength":255},"scope":{"type":"string","minLength":1,"maxLength":64,"pattern":"^[a-z][a-z0-9]*(?:-[a-z0-9]+)*(?![\\s\\S])"},"snapshot":{"type":"string","minLength":1,"maxLength":85},"items":{"type":"array","minItems":1,"maxItems":200,"items":{"type":"object","additionalProperties":false,"required":["path","contentId"],"properties":{"path":{"type":"string","minLength":1},"contentId":{"type":"string","minLength":1,"maxLength":71}}}}}}},{"name":"task_preview","description":"Read deterministic operation-specific facts and a state-bound previewFingerprint for a task_apply command requiring User authority. Read-only: never prompts or changes state. Ordinary commands report requiresUserAuthority false; invalid commands fail as task_apply would.","inputSchema":{"type":"object","additionalProperties":false,"required":["projectRoot","taskId","expectedStateRevision","command"],"properties":{"projectRoot":{"type":"string","minLength":1},"taskId":{"type":"string","pattern":"^[A-Za-z]+-[0-9]+$"},"expectedStateRevision":{"type":"integer","minimum":0}}}},{"name":"task_changes","description":"Read the incremental review inventory of Git changes since the task's change baseline, with the review state (reviewed, new, changed, removed) for one tracked repository and one evidence-kind scope, and the immutable Git snapshot ref of the observed content. Each item carries its reviewBase, the Git ref to diff the item against: the baseline commit before the scope reviewed the path, otherwise the snapshot last recorded for it. Never changes task state; restart at offset 0 when inventoryFingerprint or stateRevision changes.","inputSchema":{"type":"object","additionalProperties":false,"required":["projectRoot","taskId","repository","scope"],"properties":{"projectRoot":{"type":"string","minLength":1},"taskId":{"type":"string","pattern":"^[A-Za-z]+-[0-9]+$"},"repository":{"type":"string","minLength":1,"maxLength":255},"scope":{"type":"string","minLength":1,"maxLength":64,"pattern":"^[a-z][a-z0-9]*(?:-[a-z0-9]+)*(?![\\s\\S])"},"view":{"type":"string","enum":["remaining","all"]},"offset":{"type":"integer","minimum":0},"limit":{"type":"integer","minimum":1,"maximum":100}}}},{"name":"task_clean","description":"Remove disposable temp content or archive an eligible Workflow task without changing task state.","inputSchema":{"type":"object","additionalProperties":false,"required":["projectRoot","taskId","operation"],"properties":{"projectRoot":{"type":"string","minLength":1},"taskId":{"type":"string","pattern":"^[A-Za-z]+-[0-9]+$"},"operation":{"type":"string","enum":["cleanup","archive"]}}}},{"name":"report","description":"Append an immutable defect report to the shared project backlog at .tasks/backlog.json. A blocking report that names an open active task also suspends that task until a User-authorized resume-task decision; other reports never change task state.","inputSchema":{"type":"object","additionalProperties":false,"required":["projectRoot","component","expected","observed","evidence","blocking"],"properties":{"projectRoot":{"type":"string","minLength":1},"taskId":{"type":"string","pattern":"^[A-Za-z]+-[0-9]+$"},"component":{"type":"string","minLength":1,"maxLength":200},"expected":{"type":"string","minLength":1,"maxLength":4000},"observed":{"type":"string","minLength":1,"maxLength":4000},"evidence":{"type":"array","minItems":1,"maxItems":50,"items":{"type":"string","minLength":1,"maxLength":2000}},"occurredAt":{"type":"string","description":"ISO-8601 UTC timestamp ending in Z; defaults to the server time."},"blocking":{"type":"boolean"},"workaround":{"type":"string","minLength":1,"maxLength":4000}}}},{"name":"backlog_review","description":"Append an immutable review of existing backlog reports to .tasks/backlog.json with duplicate and related links, classification, root cause, relevance, priority, dependencies and provider-neutral work-item proposals. Never modifies reports or creates work items.","inputSchema":{"type":"object","additionalProperties":false,"required":["projectRoot","reportIds","classification","rootCause","currentlyRelevant","relevanceFinding","evidence","priority"],"properties":{"projectRoot":{"type":"string","minLength":1},"reportIds":{"type":"array","minItems":1,"maxItems":100,"items":{"type":"string","pattern":"^R[0-9]+$"}},"duplicateOf":{"type":"array","maxItems":100,"items":{"type":"string","pattern":"^R[0-9]+$"}},"relatedReportIds":{"type":"array","maxItems":100,"items":{"type":"string","pattern":"^R[0-9]+$"}},"classification":{"type":"string","enum":["systemic","isolatedAgentMistake"]},"rootCause":{"type":"string","minLength":1,"maxLength":2000},"currentlyRelevant":{"type":"boolean"},"relevanceFinding":{"type":"string","minLength":1,"maxLength":2000},"evidence":{"type":"array","minItems":1,"maxItems":50,"items":{"type":"string","minLength":1,"maxLength":2000}},"priority":{"type":"string","enum":["low","medium","high","critical"]},"dependencies":{"type":"array","maxItems":50,"items":{"type":"string","minLength":1,"maxLength":200}},"proposals":{"type":"array","maxItems":20,"items":{"type":"object","additionalProperties":false,"required":["action","title","summary"],"properties":{"action":{"type":"string","enum":["create","update"]},"workItemRef":{"type":"string","minLength":1,"maxLength":200},"title":{"type":"string","minLength":1,"maxLength":200},"summary":{"type":"string","minLength":1,"maxLength":2000}}}}}}},{"name":"task_validate","description":"Validate a persisted Workflow task and report contract/profile drift.","inputSchema":{"type":"object","additionalProperties":false,"required":["projectRoot","taskId"],"properties":{"projectRoot":{"type":"string","minLength":1},"taskId":{"type":"string","pattern":"^[A-Za-z]+-[0-9]+$"}}}}]"""

let private supportsConfirmation (server: McpServer) =
    not (isNull server.ClientCapabilities)
    && not (isNull server.ClientCapabilities.Elicitation)
    && not (isNull server.ClientCapabilities.Elicitation.Form)

// Only an accept whose content is exactly { "confirm": true } approves.
let private isConfirmed (response: ElicitResult) =
    response.Action = "accept"
    && not (isNull response.Content)
    && response.Content.Count = 1
    && (match response.Content.TryGetValue "confirm" with
        | true, value -> value.ValueKind = JsonValueKind.True
        | false, _ -> false)

// Host-only: tool arguments never reach this path, so a model cannot supply confirmation.
// Any failure before approval (decline, cancellation, transport loss, malformed answer) denies.
let private confirm (server: McpServer) (cancellationToken: CancellationToken) (message: string) : Async<string option> =
    task {
        try
            let schema = ElicitRequestParams.RequestSchema()
            schema.Properties["confirm"] <- ElicitRequestParams.BooleanSchema()
            schema.Required <- [| "confirm" |]
            let! response =
                server.ElicitAsync(ElicitRequestParams(Message = message, RequestedSchema = schema), cancellationToken)
            // The answer can arrive after the call was cancelled or stdin closed; that also denies.
            cancellationToken.ThrowIfCancellationRequested()
            return
                if isConfirmed response then
                    Some("workflow-server:" + Guid.NewGuid().ToString("N"))
                else
                    None
        with _ ->
            return None
    }
    |> Async.AwaitTask

let private invokeTool profilesDirectory (request: RequestContext<CallToolRequestParams>) (cancellationToken: CancellationToken) name : Async<CallToolResult> =
    async {
        try
            let arguments =
                match request.Params.Arguments with
                | null -> JsonDocument.Parse("{}").RootElement
                | values -> JsonSerializer.SerializeToElement values

            // Cleanup returns CleanResult, so it cannot share TaskModel dispatch.
            if name = "profile_list" || name = "profile_get" then
                match parseProfileQuery name arguments with
                | Error message -> return failure (InvalidInput message)
                | Ok(root, profileId) ->
                    let! resolved = resolveProfiles profilesDirectory root
                    match resolved with
                    | Error error -> return failure error
                    | Ok profiles ->
                        match profileId with
                        | None ->
                            let summaries = profiles |> Map.toList |> List.map (snd >> profileSummary)
                            return succeed "profiles" (JsonSerializer.SerializeToNode summaries)
                        | Some id ->
                            match Map.tryFind id profiles with
                            | None -> return failure (InvalidInput $"unknown profile '{id}'")
                            | Some profile -> return succeed "profile" (JsonSerializer.SerializeToNode(profileDetails profile))
            elif name = "task_clean" then
                match parseClean arguments with
                | Error message -> return failure (InvalidInput message)
                | Ok parsed ->
                    let! result = executeClean parsed
                    match result with
                    | Ok cleaned -> return succeed "result" (cleanResult cleaned)
                    | Error error -> return failure error
            elif name = "report" then
                match parseReport arguments with
                | Error message -> return failure (InvalidInput message)
                | Ok(root, input) ->
                    let! reported = reportBacklog root input
                    match reported with
                    | Error error -> return failure error
                    | Ok recorded ->
                        let payload = JsonObject()
                        payload["ok"] <- node true
                        payload["report"] <- backlogReportNode recorded.Report
                        payload["taskSuspension"] <- backlogSuspensionNode recorded.TaskSuspension
                        return McpAdapter.result false payload
            elif name = "backlog_review" then
                match parseBacklogReview arguments with
                | Error message -> return failure (InvalidInput message)
                | Ok(root, input) ->
                    let! reviewed = reviewBacklog root input
                    match reviewed with
                    | Ok review -> return succeed "review" (backlogReviewNode review)
                    | Error error -> return failure error
            elif name = "task_changes" then
                match parseChanges arguments with
                | Error message -> return failure (InvalidInput message)
                | Ok parsed ->
                    let! changes = executeChanges parsed cancellationToken
                    match changes with
                    | Ok value -> return succeed "changes" value
                    | Error error -> return failure error
            elif name = "task_inspect" then
                match parseOperation name arguments with
                | Error message -> return failure (InvalidInput message)
                | Ok(Inspect parsed) ->
                    let! inspection = executeInspect parsed cancellationToken
                    match inspection with
                    | Ok value -> return succeed "inspection" value
                    | Error error -> return failure error
                | Ok _ -> return failure (InternalFailure "invalid task_inspect operation")
            elif name = "task_review" then
                match parseReview arguments with
                | Error message -> return failure (InvalidInput message)
                | Ok parsed ->
                    let! reviewed = executeReview profilesDirectory parsed
                    match reviewed with
                    | Error error -> return failure error
                    | Ok task ->
                        let! coverage = executeReviewCoverage parsed task cancellationToken
                        let coverageNode =
                            match coverage with
                            | Ok value -> value
                            | Error error ->
                                let failed = JsonObject()
                                failed["code"] <- node (errorCode error)
                                failed["message"] <- node (renderError error)
                                let value = JsonObject()
                                value["error"] <- failed
                                value :> JsonNode
                        let review = JsonObject()
                        review["taskId"] <- node task.Id
                        review["stateRevision"] <- node task.StateRevision
                        review["contractRevision"] <- node task.ContractRevision
                        review["repository"] <- node parsed.Submission.Repository
                        review["scope"] <- node (evidenceKindToString parsed.Submission.ReviewScope)
                        review["submitted"] <- node parsed.Submission.Items.Length
                        review["coverage"] <- coverageNode
                        return succeed "review" review
            elif name = "task_preview" then
                match parseCommandRequest name arguments with
                | Error message -> return failure (InvalidInput message)
                | Ok parsed ->
                    let! previewed = executePreview profilesDirectory parsed
                    match previewed with
                    | Error error -> return failure error
                    | Ok preview -> return succeed "preview" (previewResult parsed preview)
            elif name = "task_status" || name = "task_ready" then
                match parseProjection name arguments with
                | Error message -> return failure (InvalidInput message)
                | Ok parsed ->
                    let! projected = executeProjection profilesDirectory parsed
                    match projected with
                    | Ok value -> return succeed "projection" value
                    | Error error -> return failure error
            elif name = "task_get" then
                match parseOperation name arguments with
                | Error message -> return failure (InvalidInput message)
                | Ok(TaskOperation(GetTask parsed)) ->
                    let! result = executeGet parsed
                    match result with
                    | Error error -> return failure error
                    | Ok(task, statuses) ->
                        let payload = JsonObject()
                        payload["ok"] <- node true
                        payload["task"] <- JsonNode.Parse(serialize task)
                        if not statuses.IsEmpty then
                            payload["checklistStatus"] <-
                                JsonSerializer.SerializeToNode(
                                    statuses
                                    |> List.map (fun status -> {|
                                        workItemId = status.WorkItemId
                                        mandate = evidenceKindToString status.Mandate
                                        completeness =
                                            if status.Assessed = 0 then "none"
                                            elif status.Missing.IsEmpty && status.Stale.IsEmpty then "complete"
                                            else "partial"
                                        outcome =
                                            if not status.Failed.IsEmpty then
                                                "defects"
                                            elif status.Assessed > 0 && status.Missing.IsEmpty && status.Stale.IsEmpty then
                                                "noDefects"
                                            else
                                                "notAssessed"
                                        missing = status.Missing
                                        stale = status.Stale
                                    |})
                                )
                        return McpAdapter.result false payload
                | Ok _ -> return failure (InternalFailure "invalid task_get operation")
            else
                match parseOperation name arguments with
                | Error message -> return failure (InvalidInput message)
                | Ok(TaskOperation operation) ->
                    let! result =
                        match operation with
                        | ApplyTask(apply: ApplyOperation) ->
                            executeApplyWithTrustedConfirmation
                                profilesDirectory
                                apply
                                (supportsConfirmation request.Server)
                                (confirm request.Server cancellationToken)
                        | _ -> execute profilesDirectory operation

                    match result with
                    | Ok task ->
                        match operation with
                        | ApplyTask apply ->
                            let! inventory = executeReviewInventory apply task cancellationToken
                            match inventory with
                            | None -> return succeed "task" (JsonNode.Parse(serialize task))
                            | Some projected ->
                                let payload = JsonObject()
                                payload["ok"] <- node true
                                payload["task"] <- JsonNode.Parse(serialize task)
                                match projected with
                                | Ok value -> payload["reviewInventory"] <- value
                                | Error error ->
                                    let detail = JsonObject()
                                    detail["code"] <- node (errorCode error)
                                    detail["message"] <- node (renderError error)
                                    let value = JsonObject()
                                    value["error"] <- detail
                                    payload["reviewInventory"] <- value
                                return McpAdapter.result false payload
                        | _ -> return succeed "task" (JsonNode.Parse(serialize task))
                    | Error error -> return failure error
                | Ok(Inspect _) -> return failure (InternalFailure "invalid task operation")
        with
        | :? OperationCanceledException as error -> return raise error
        | _ ->
            // Terminal host safety boundary: unexpected faults become a bounded,
            // non-sensitive internal failure rather than normal control flow.
            return failure (InternalFailure "runtime operation failed")
    }

// The tool token reaches the confirmation wait and the post-persistence review inventory read; an approved apply is never interrupted.
let private tools profilesDirectory =
    let entries = JsonNode.Parse(toolCatalog).AsArray()
    entries.Add(
        JsonNode.Parse(
            """{"name":"task_inspect","description":"Read one path's immutable review snapshot diff as bounded read-only text for an assigned reviewer. Never changes task state or snapshots; the patch is capped at 64 KiB and errors are structured.","inputSchema":{"type":"object","additionalProperties":false,"required":["projectRoot","taskId","repository","scope","snapshot","path","reviewBase","contentId"],"properties":{"projectRoot":{"type":"string","minLength":1},"taskId":{"type":"string","pattern":"^[A-Za-z]+-[0-9]+$"},"repository":{"type":"string","minLength":1,"maxLength":255},"scope":{"type":"string","minLength":1,"maxLength":64,"pattern":"^[a-z][a-z0-9]*(?:-[a-z0-9]+)*(?![\\s\\S])"},"snapshot":{"type":"string","minLength":1,"maxLength":512},"path":{"type":"string","minLength":1,"maxLength":4096},"reviewBase":{"type":"string","minLength":1,"maxLength":512},"contentId":{"type":"string","minLength":1,"maxLength":80}}}}"""
        )
    )
    let properties (name: string) =
        let entry = entries |> Seq.find (fun candidate -> candidate["name"].GetValue<string>() = name)
        let schema = entry["inputSchema"]
        schema["properties"].AsObject()

    // task_preview takes exactly the task_apply command, so it shares that one schema node.
    let applyCommand = (properties "task_apply")["command"]
    let previewProperties = properties "task_preview"
    previewProperties["command"] <- applyCommand.DeepClone()

    entries
    |> Seq.map (fun entry ->
        let name = entry["name"].GetValue<string>()

        McpAdapter.requestTool name (entry["description"].GetValue<string>()) (entry["inputSchema"].ToJsonString()) (fun request cancellationToken ->
            Async.StartAsTask(invokeTool profilesDirectory request cancellationToken name)))
    |> Seq.toList

[<EntryPoint>]
let main args =
    let profilesDirectory =
        match args with
        | [||] -> Ok None
        | [| "--profiles-directory"; path |] when Path.IsPathFullyQualified path && Directory.Exists path -> Ok(Some(Path.GetFullPath path))
        | _ -> Error "expected no arguments or --profiles-directory <existing absolute directory>"

    match profilesDirectory with
    | Error message ->
        Console.Error.WriteLine("workflow startup failed: " + message)
        1
    | Ok directory ->
        // Keep the qualified server-to-client elicitation protocol.
        McpAdapter.runStdio "mcp-store-workflow" "1" (Some "2025-11-25") (tools directory)
        |> Async.AwaitTask
        |> Async.RunSynchronously
        0
