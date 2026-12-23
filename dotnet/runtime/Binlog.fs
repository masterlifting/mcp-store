namespace Mcp.Dotnet

open System
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.RegularExpressions
open System.Threading
open Microsoft.Build.Framework
open Microsoft.Build.Logging.StructuredLogger

module Binlog =
    let private optionalText (value: string) =
        if String.IsNullOrWhiteSpace value then None else Some value

    let private positive value = if value > 0 then Some value else None

    let private realProject (path: string) =
        not (String.IsNullOrWhiteSpace path)
        && not ([ ".sln"; ".slnx"; ".metaproj" ] |> List.exists (fun ext -> path.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))

    let private relativePath root (path: string) =
        if String.IsNullOrWhiteSpace path then path
        else
            try
                let absolute = if Path.IsPathRooted path then Path.GetFullPath path else Path.GetFullPath(path, root)
                let relative = Path.GetRelativePath(root, absolute)
                if Path.IsPathRooted relative || relative = ".." || relative.StartsWith(".." + string Path.DirectorySeparatorChar, StringComparison.Ordinal) then path
                else relative.Replace('\\', '/')
            with
            | :? ArgumentException -> path
            | :? NotSupportedException -> path
            | :? PathTooLongException -> path

    let analyze (workspaceRoot: string) (binlogPath: string) (maxBytes: int64) (cancellationToken: CancellationToken) : AnalysisEvidence =
        let evaluations = Dictionary<int, string option * bool>()
        let expected = HashSet<string * string option>()
        let projects = Dictionary<int, string * string option>()
        let compiled = HashSet<int>()
        let compileTargets = HashSet<int * int>()
        let dispatchContexts = HashSet<int>()
        let identities = HashSet<string>()
        let errors = ResizeArray<AnalysisFinding>()
        let warnings = ResizeArray<AnalysisFinding>()
        let mutable errorCount = 0
        let mutable warningCount = 0
        let mutable budgetExceeded = false
        let mutable finished = false
        let mutable recoverable = false
        let mutable missingEvaluation = false
        let mutable failure: string option = None
        let contextId (context: BuildEventContext) = if isNull context then -1 else context.ProjectContextId
        let pairFor (context: BuildEventContext) =
            match projects.TryGetValue(contextId context) with
            | true, pair -> Some pair
            | _ -> None
        let addFinding severity code file line column endLine endColumn message (context: BuildEventContext) =
            let pair = pairFor context
            let inside = not (isNull context) && compileTargets.Contains(context.ProjectContextId, context.TargetId)
            let checker =
                if not inside then FindingChecker.Build
                elif not (isNull code) && Regex.IsMatch(code, "^(CS|FS|BC)[0-9]+$", RegexOptions.CultureInvariant) then FindingChecker.Compiler
                else FindingChecker.Analyzer
            let finding =
                { Checker = checker
                  Severity = severity
                  Code = optionalText code
                  Project = pair |> Option.map fst
                  TargetFramework = pair |> Option.bind snd
                  File = optionalText file |> Option.map (relativePath workspaceRoot)
                  StartLine = positive line
                  StartColumn = positive column
                  EndLine = positive endLine
                  EndColumn = positive endColumn
                  Message = if isNull message then "" else message
                  MessageTruncated = false }
            let identity = StringBuilder()
            let addText value =
                match value with
                | None -> identity.Append("-1:") |> ignore
                | Some (text: string) -> identity.Append(text.Length).Append(':').Append(text) |> ignore
            let addNumber value = addText (value |> Option.map string)
            addText (Some (string severity))
            addText finding.Code
            addText finding.Project
            addText finding.TargetFramework
            addText finding.File
            addNumber finding.StartLine
            addNumber finding.StartColumn
            addNumber finding.EndLine
            addNumber finding.EndColumn
            addText (Some finding.Message)
            let characters = identity.ToString().ToCharArray()
            let bytes = Array.zeroCreate<byte> (characters.Length * 2)
            Buffer.BlockCopy(characters, 0, bytes, 0, bytes.Length)
            let digest = SHA256.HashData(bytes) |> Convert.ToHexString
            if not (identities.Contains digest) then
                if identities.Count >= Budgets.MaxAnalysisIdentities then budgetExceeded <- true
                else
                    identities.Add digest |> ignore
                    let retained =
                        if severity = ErrorDiagnostic then
                            errorCount <- errorCount + 1
                            errors
                        else
                            warningCount <- warningCount + 1
                            warnings
                    if retained.Count < Budgets.MaxRetainedDiagnostics then
                        let truncated = finding.Message.Length > Budgets.MaxFindingMessageLength
                        retained.Add { finding with Message = (if truncated then finding.Message.Substring(0, Budgets.MaxFindingMessageLength) else finding.Message); MessageTruncated = truncated }
        let reader = BinLogReader()
        reader.add_RecoverableReadError(fun _ -> recoverable <- true)
        reader.AnyEventRaised.Add(fun event ->
            cancellationToken.ThrowIfCancellationRequested()
            match event with
            | _ when budgetExceeded -> ()
            | :? ProjectEvaluationFinishedEventArgs as evaluation ->
                let properties =
                    if isNull evaluation.Properties then Map.empty
                    else
                        evaluation.Properties
                        |> Seq.cast<obj>
                        |> Seq.choose (function
                            | :? KeyValuePair<string, string> as pair -> Some(pair.Key, pair.Value)
                            | _ -> None)
                        |> Map.ofSeq
                let single = properties |> Map.tryFind "TargetFramework" |> Option.bind optionalText
                let multiple =
                    properties
                    |> Map.tryFind "TargetFrameworks"
                    |> Option.defaultValue ""
                    |> fun value -> value.Split(';', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries) |> Array.toList
                if not (isNull evaluation.BuildEventContext) then
                    let id = evaluation.BuildEventContext.EvaluationId
                    if not (evaluations.ContainsKey id) && evaluations.Count >= Budgets.MaxAnalysisEvaluations then budgetExceeded <- true
                    else evaluations[id] <- (single, not (List.isEmpty multiple))
                if realProject evaluation.ProjectFile then
                    let project = relativePath workspaceRoot evaluation.ProjectFile
                    let frameworks = if List.isEmpty multiple then [ single ] else multiple |> List.map Some
                    for framework in frameworks do
                        if not (expected.Contains(project, framework)) && expected.Count >= Budgets.MaxAnalysisPairs then budgetExceeded <- true
                        elif not budgetExceeded then expected.Add(project, framework) |> ignore
            | :? ProjectStartedEventArgs as project when not (isNull project.BuildEventContext) ->
                let evaluation =
                    match evaluations.TryGetValue project.BuildEventContext.EvaluationId with
                    | true, value -> Some value
                    | _ -> None
                let globalFramework =
                    if isNull project.GlobalProperties then None
                    else
                        match project.GlobalProperties.TryGetValue "TargetFramework" with
                        | true, value -> optionalText value
                        | _ -> None
                if realProject project.ProjectFile then
                    let id = contextId project.BuildEventContext
                    if not (projects.ContainsKey id) && projects.Count >= Budgets.MaxAnalysisContexts then budgetExceeded <- true
                    else
                        if evaluation.IsNone then missingEvaluation <- true
                        if evaluation |> Option.exists (fun (_, dispatch) -> dispatch && globalFramework.IsNone) then
                            dispatchContexts.Add id |> ignore
                        else
                            dispatchContexts.Remove id |> ignore
                        let single = evaluation |> Option.bind fst
                        projects[id] <- (relativePath workspaceRoot project.ProjectFile, Option.orElse single globalFramework)
            | :? TargetStartedEventArgs as target when target.TargetName = "CoreCompile" && not (isNull target.BuildEventContext) ->
                if compileTargets.Count >= Budgets.MaxAnalysisContexts && not (compileTargets.Contains(target.BuildEventContext.ProjectContextId, target.BuildEventContext.TargetId)) then budgetExceeded <- true
                else compileTargets.Add(target.BuildEventContext.ProjectContextId, target.BuildEventContext.TargetId) |> ignore
            | :? TargetFinishedEventArgs as target when target.TargetName = "CoreCompile" && not (isNull target.BuildEventContext) ->
                if compiled.Count >= Budgets.MaxAnalysisContexts && not (compiled.Contains(contextId target.BuildEventContext)) then budgetExceeded <- true
                else compiled.Add(contextId target.BuildEventContext) |> ignore
                compileTargets.Remove(target.BuildEventContext.ProjectContextId, target.BuildEventContext.TargetId) |> ignore
            | :? BuildWarningEventArgs as warning ->
                addFinding WarningDiagnostic warning.Code warning.File warning.LineNumber warning.ColumnNumber warning.EndLineNumber warning.EndColumnNumber warning.Message warning.BuildEventContext
            | :? BuildErrorEventArgs as error ->
                addFinding ErrorDiagnostic error.Code error.File error.LineNumber error.ColumnNumber error.EndLineNumber error.EndColumnNumber error.Message error.BuildEventContext
            | :? BuildFinishedEventArgs -> finished <- true
            | _ -> ())
        cancellationToken.ThrowIfCancellationRequested()
        try
            if not (File.Exists binlogPath) then failure <- Some "binlog missing"
            elif FileInfo(binlogPath).Length > maxBytes then failure <- Some "binlog exceeds size limit"
            else
                reader.Replay(binlogPath)
                cancellationToken.ThrowIfCancellationRequested()
        with
        | :? OperationCanceledException -> reraise()
        | _ -> failure <- Some "binlog could not be read"
        let states = Dictionary<string * string option, CoverageState>()
        for project in projects do
            cancellationToken.ThrowIfCancellationRequested()
            let pair = project.Value
            if not (dispatchContexts.Contains project.Key) then
                if not (expected.Contains pair) && expected.Count >= Budgets.MaxAnalysisPairs then budgetExceeded <- true
                else
                    expected.Add pair |> ignore
                    let state = if compiled.Contains project.Key then CoverageState.Observed else CoverageState.Skipped
                    match states.TryGetValue pair with
                    | true, CoverageState.Observed -> ()
                    | _ -> states[pair] <- state
        let entries =
            try
                expected
                |> Seq.map (fun (project, framework) ->
                    cancellationToken.ThrowIfCancellationRequested()
                    let state =
                        match states.TryGetValue((project, framework)) with
                        | true, state -> state
                        | _ -> CoverageState.Unknown
                    { Project = project; TargetFramework = framework; State = state })
                |> Seq.sortWith (fun a b ->
                    cancellationToken.ThrowIfCancellationRequested()
                    compare (a.Project, a.TargetFramework) (b.Project, b.TargetFramework))
                |> Seq.toList
            with :? InvalidOperationException as error when (error.InnerException :? OperationCanceledException) ->
                cancellationToken.ThrowIfCancellationRequested()
                reraise()
        let count state = entries |> List.filter (fun entry -> cancellationToken.ThrowIfCancellationRequested(); entry.State = state) |> List.length
        let coverage =
            { Observed = count CoverageState.Observed
              Skipped = count CoverageState.Skipped
              Unknown = count CoverageState.Unknown
              Entries = entries }
        let verdict =
            match failure with
            | _ when budgetExceeded -> AnalysisVerdict.Inconclusive "analysis budget exceeded; counts are lower bounds"
            | Some reason -> AnalysisVerdict.Inconclusive reason
            | None when recoverable -> AnalysisVerdict.Inconclusive "binlog has recoverable read errors"
            | None when not finished -> AnalysisVerdict.Inconclusive "binlog is incomplete"
            | None when missingEvaluation -> AnalysisVerdict.Inconclusive "project started without evaluation"
            | None when coverage.Skipped > 0 || coverage.Unknown > 0 -> AnalysisVerdict.Inconclusive $"coverage incomplete: {coverage.Skipped} skipped, {coverage.Unknown} unknown"
            | None when coverage.Observed = 0 -> AnalysisVerdict.Inconclusive "no project was compiled"
            | None when identities.Count > 0 -> AnalysisVerdict.Findings
            | None -> AnalysisVerdict.Clean
        let retained =
            Seq.append errors warnings
            |> Seq.map (fun finding -> cancellationToken.ThrowIfCancellationRequested(); finding)
            |> Seq.toList
            |> List.truncate Budgets.MaxRetainedDiagnostics
        cancellationToken.ThrowIfCancellationRequested()
        { Verdict = verdict
          ErrorCount = errorCount
          WarningCount = warningCount
          ObservedFindings = identities.Count
          Findings = retained
          Coverage = coverage }
