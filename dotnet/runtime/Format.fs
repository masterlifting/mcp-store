namespace Mcp.Dotnet

open System
open System.Collections.Generic
open System.IO
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading
open Microsoft.Build.Framework
open Microsoft.Build.Logging.StructuredLogger

type CompilerProject = {
    ProjectFile: string
    Compiler: string
    Sources: string list
    OutputAssembly: string option
}

type ProjectScan = {
    Projects: string list
    Compilers: CompilerProject list
    Budget: bool
    Failure: string option
}

type FormatChange = {
    ChangedFile: string
    Line: int
    Column: int
    DiagnosticId: string
    Description: string
}

[<RequireQualifiedAccess>]
type CsOwner =
    | Owned of project: string
    | AppFile
    | Ambiguous

module Format =
    let internal maxReportBytes = 16L * 1024L * 1024L
    let private maxManifestBytes = 1024L * 1024L
    // Windows caps a command line at 32,767 characters; the margin covers the fixed arguments.
    let private maxBatchCharacters = 24000
    let private needsFormatting = Regex(@"^! (.+) needs formatting\.$", RegexOptions.CultureInvariant)

    let stepPaths (paths: ArtifactPaths) index = {
        paths with
            Stdout = Path.Combine(paths.Directory, $"step-{index}.stdout.log")
            Stderr = Path.Combine(paths.Directory, $"step-{index}.stderr.log")
    }

    let stepReport (paths: ArtifactPaths) index = Path.Combine(paths.Directory, $"step-{index}-report.json")

    let owningProject (root: string) (file: string) =
        let atRoot (directory: string) =
            PathAuthorization.comparer.Equals(Path.TrimEndingDirectorySeparator directory, Path.TrimEndingDirectorySeparator root)

        let rec walk (directory: string) =
            let projects =
                try
                    Some(Directory.GetFiles(directory, "*.csproj"))
                with
                | :? IOException
                | :? UnauthorizedAccessException -> None

            match projects with
            | None -> CsOwner.Ambiguous
            | Some [| project |] when PathAuthorization.validateWorkspaceFile root (Path.GetRelativePath(root, project)) -> CsOwner.Owned project
            | Some found when found.Length > 0 -> CsOwner.Ambiguous
            | Some _ ->
                let parent = Path.GetDirectoryName directory
                if atRoot directory || isNull parent then CsOwner.AppFile else walk parent

        walk (Path.GetDirectoryName file)

    // Design-time builds log Csc/Fsc/Vbc inputs even though SkipCompilerExecution is true.
    let scan (root: string) (binlogPath: string) (maxBytes: int64) (token: CancellationToken) : ProjectScan =
        let started = Dictionary<int, string>()
        let projects = ResizeArray<string>()
        let seen = HashSet<string>(PathAuthorization.comparer)
        let tasks = Dictionary<int * int, string * string>()
        let sources = Dictionary<int * int, ResizeArray<string>>()
        let outputs = Dictionary<int * int, string>()
        let mutable count = 0
        let mutable budget = false
        let mutable recoverable = false
        let mutable failure: string option = None
        let reader = BinLogReader()
        reader.add_RecoverableReadError (fun _ -> recoverable <- true)
        reader.AnyEventRaised.Add(fun event ->
            token.ThrowIfCancellationRequested()
            match event with
            | :? ProjectStartedEventArgs as project when not (isNull project.BuildEventContext) && Binlog.realProject project.ProjectFile ->
                started[project.BuildEventContext.ProjectContextId] <- project.ProjectFile
                if seen.Add project.ProjectFile then
                    projects.Add project.ProjectFile
            | :? TaskStartedEventArgs as task when not (isNull task.BuildEventContext) && List.contains task.TaskName [ "Csc"; "Fsc"; "Vbc" ] ->
                match started.TryGetValue task.BuildEventContext.ProjectContextId with
                | true, file -> tasks[(task.BuildEventContext.ProjectContextId, task.BuildEventContext.TaskId)] <- (file, task.TaskName)
                | _ -> ()
            | :? TaskParameterEventArgs as parameter when
                not (isNull parameter.BuildEventContext)
                && parameter.Kind = TaskParameterMessageKind.TaskInput
                && not (isNull parameter.Items)
                ->
                let key = parameter.BuildEventContext.ProjectContextId, parameter.BuildEventContext.TaskId
                match tasks.TryGetValue key with
                | true, (file, _) ->
                    let resolve (item: obj) =
                        let spec =
                            match item with
                            | :? ITaskItem as value -> value.ItemSpec
                            | other -> string other
                        Path.GetFullPath(spec, Path.GetDirectoryName file)
                    if String.Equals(parameter.ItemType, "Sources", StringComparison.Ordinal) then
                        let list =
                            match sources.TryGetValue key with
                            | true, existing -> existing
                            | _ ->
                                let created = ResizeArray<string>()
                                sources[key] <- created
                                created
                        for item in Seq.cast<obj> parameter.Items do
                            if count >= Budgets.MaxAnalysisPairs then
                                budget <- true
                            else
                                count <- count + 1
                                list.Add(resolve item)
                    elif String.Equals(parameter.ItemType, "OutputAssembly", StringComparison.Ordinal) then
                        match Seq.cast<obj> parameter.Items |> Seq.tryHead with
                        | Some item -> outputs[key] <- resolve item
                        | None -> ()
                | _ -> ()
            | _ -> ())
        token.ThrowIfCancellationRequested()
        try
            if not (File.Exists binlogPath) then
                failure <- Some "format binlog missing"
            elif FileInfo(binlogPath).Length > maxBytes then
                failure <- Some "format binlog exceeds size limit"
            else
                reader.Replay binlogPath
                token.ThrowIfCancellationRequested()
                if recoverable then
                    failure <- Some "format binlog could not be read"
        with
        | :? OperationCanceledException -> reraise ()
        | _ -> failure <- Some "format binlog could not be read"
        {
            Projects = projects |> Seq.map (PathAuthorization.relativePath root) |> Seq.toList
            Compilers = [
                for KeyValue(key, (file, name)) in tasks ->
                    {
                        ProjectFile = PathAuthorization.relativePath root file
                        Compiler = name
                        Sources =
                            (match sources.TryGetValue key with
                             | true, list -> List.ofSeq list
                             | _ -> [])
                        OutputAssembly =
                            (match outputs.TryGetValue key with
                             | true, value -> Some value
                             | _ -> None)
                    }
            ]
            Budget = budget
            Failure = failure
        }

    let report (root: string) (path: string) : FormatChange list option =
        let required (value: string) = if isNull value then raise (FormatException()) else value
        try
            if not (File.Exists path) || FileInfo(path).Length > maxReportBytes then
                None
            else
                use document = JsonDocument.Parse(File.ReadAllBytes path)
                [
                    for entry in document.RootElement.EnumerateArray() do
                        let file = PathAuthorization.relativePath root (required (entry.GetProperty("FilePath").GetString()))
                        for change in entry.GetProperty("FileChanges").EnumerateArray() do
                            yield {
                                ChangedFile = file
                                Line = change.GetProperty("LineNumber").GetInt32()
                                Column = change.GetProperty("CharNumber").GetInt32()
                                DiagnosticId = required (change.GetProperty("DiagnosticId").GetString())
                                Description = required (change.GetProperty("FormatDescription").GetString())
                            }
                ]
                |> List.truncate (Budgets.MaxAnalysisIdentities + 1)
                |> Some
        with
        | :? JsonException
        | :? InvalidOperationException
        | :? KeyNotFoundException
        | :? FormatException
        | :? IOException
        | :? UnauthorizedAccessException -> None

    let private declares (root: string) (commandName: string) (relative: string) =
        try
            let path = Path.Combine(root, relative)
            if
                not (PathAuthorization.validateWorkspaceFile root relative)
                || FileInfo(path).Length > maxManifestBytes
            then
                false
            else
                let options =
                    JsonDocumentOptions(CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)
                use document = JsonDocument.Parse(File.ReadAllBytes path, options)
                match document.RootElement.TryGetProperty("tools") with
                | true, tools when tools.ValueKind = JsonValueKind.Object ->
                    tools.EnumerateObject()
                    |> Seq.exists (fun tool ->
                        match tool.Value.TryGetProperty("commands") with
                        | true, commands when commands.ValueKind = JsonValueKind.Array ->
                            commands.EnumerateArray()
                            |> Seq.exists (fun command -> command.ValueKind = JsonValueKind.String && command.GetString() = commandName)
                        | _ -> false)
                | _ -> false
        with
        | :? JsonException
        | :? InvalidOperationException
        | :? IOException
        | :? UnauthorizedAccessException -> false

    // The producer never installs or restores tools and launches only commands declared in the workspace manifest; an undeclared command is inconclusive.
    let toolDeclared (root: string) commandName =
        [ ".config/dotnet-tools.json"; "dotnet-tools.json" ] |> List.exists (declares root commandName)

    let argumentOf (relative: string) = "./" + relative.Replace('\\', '/')

    let batches (files: string list) =
        let result = ResizeArray<string list>()
        let current = ResizeArray<string>()
        let mutable length = 0
        for file in files do
            if current.Count > 0 && length + file.Length + 1 > maxBatchCharacters then
                result.Add(List.ofSeq current)
                current.Clear()
                length <- 0
            current.Add file
            length <- length + file.Length + 1
        if current.Count > 0 then
            result.Add(List.ofSeq current)
        List.ofSeq result

    /// Error carries the verdict-table rank and the reason.
    let fantomasFindings (batch: string list) exitCode (truncated: bool) (output: string) : Result<string list, int * string> =
        let allowed = HashSet<string>(batch, StringComparer.Ordinal)
        let matched =
            output.Split('\n')
            |> Array.choose (fun line ->
                let result = needsFormatting.Match(line.TrimEnd('\r'))
                if result.Success then Some result.Groups[1].Value else None)
            |> Array.distinct
            |> Array.toList
        match exitCode with
        | 1 -> Result.Error(15, "Fantomas could not check every file (tool unavailable or not restored, parse error, or missing input)")
        | 0
        | 99 when truncated || not (List.forall allowed.Contains matched) || ((exitCode = 99) = List.isEmpty matched) ->
            Result.Error(17, "Fantomas output could not be matched to the checked files")
        | 0
        | 99 -> Ok matched
        | code -> Result.Error(16, $"Fantomas exited with code {code}")

    /// Member project paths from `dotnet sln list` output as workspace-relative paths; header lines are told apart by the missing project file extension.
    let solutionMembers (root: string) (solutionDirectory: string) (output: string) =
        output.Split('\n')
        |> Array.map (fun line -> line.Trim())
        |> Array.filter (fun line -> Path.GetExtension(line).EndsWith("proj", StringComparison.OrdinalIgnoreCase))
        |> Array.map (fun line -> PathAuthorization.relativePath root (Path.GetFullPath(line, solutionDirectory)))
        |> Array.distinct
        |> Array.toList

    /// F# sources to check as (project, workspace-relative path), unique per project, and per-project reasons for sources that cannot be checked.
    let fsharpSources (root: string) (compilers: CompilerProject list) =
        let seen = HashSet<string>(PathAuthorization.comparer)
        let files = ResizeArray<string * string>()
        let unknown = Dictionary<string, string>(PathAuthorization.comparer)
        for compiler in compilers |> List.filter (fun item -> item.Compiler = "Fsc") do
            match compiler.OutputAssembly with
            | None -> unknown[compiler.ProjectFile] <- "F# intermediate output directory unavailable"
            | Some _ when List.isEmpty compiler.Sources -> unknown[compiler.ProjectFile] <- "F# source list unavailable"
            | Some output ->
                let generated =
                    Path.TrimEndingDirectorySeparator(Path.GetDirectoryName output) + string Path.DirectorySeparatorChar
                for source in compiler.Sources do
                    if not (source.StartsWith(generated, PathAuthorization.comparison)) then
                        let relative = Path.GetRelativePath(root, source)
                        let checkable =
                            [ ".fs"; ".fsi"; ".fsx" ]
                            |> List.exists (fun ext -> String.Equals(Path.GetExtension relative, ext, StringComparison.OrdinalIgnoreCase))
                            && PathAuthorization.validateWorkspaceFile root relative
                        if not checkable then
                            unknown[compiler.ProjectFile] <- "F# source outside the workspace or not checkable"
                        elif seen.Add(compiler.ProjectFile + "\n" + relative) then
                            files.Add(compiler.ProjectFile, relative)
        List.ofSeq files, unknown

    let private finding code project file line column (message: string) : AnalysisFinding =
        let truncated = message.Length > Budgets.MaxFindingMessageLength
        {
            Checker = FindingChecker.Format
            Severity = ErrorDiagnostic
            Code = code
            Project = project
            TargetFramework = None
            File = Some file
            StartLine = line
            StartColumn = column
            EndLine = None
            EndColumn = None
            Message =
                if truncated then
                    message.Substring(0, Budgets.MaxFindingMessageLength)
                else
                    message
            MessageTruncated = truncated
        }

    let changeFinding project (change: FormatChange) =
        finding (Some change.DiagnosticId) project change.ChangedFile (Some change.Line) (Some change.Column) change.Description

    let fantomasFinding project file = finding None project file None None "File needs formatting by Fantomas."

    /// Joins step output into the run's stdout/stderr, retaining at most the stream quota, and removes the step files.
    let concatenate (paths: ArtifactPaths) (steps: ArtifactPaths list) : Result<unit, VerificationError> =
        let join target (maximum: int64) (sources: string list) =
            use output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.Read)
            let mutable written = 0L
            for source in sources do
                if File.Exists source then
                    use input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read)
                    let count = int (min input.Length (maximum - written))
                    let buffer = Array.zeroCreate<byte> count
                    input.ReadExactly(buffer, 0, count)
                    output.Write(buffer, 0, count)
                    written <- written + int64 count
                    input.Dispose()
                    File.Delete source
        try
            join paths.Stdout Budgets.DefaultArtifactQuotas.MaxStdoutBytes (steps |> List.map (fun step -> step.Stdout))
            join paths.Stderr Budgets.DefaultArtifactQuotas.MaxStderrBytes (steps |> List.map (fun step -> step.Stderr))
            Ok()
        with
        | :? IOException
        | :? UnauthorizedAccessException -> Result.Error(ArtifactFailure "format output could not be combined")

    /// conditions are (verdict-table rank, reason); the lowest rank wins and collected findings are kept.
    let evidence (findings: AnalysisFinding list) (entries: ProjectCoverage list) (conditions: (int * string) list) : AnalysisEvidence =
        let overBudget = List.length findings > Budgets.MaxAnalysisIdentities
        let observed = List.truncate Budgets.MaxAnalysisIdentities findings
        let ordered = entries |> List.sortBy (fun entry -> entry.Project)
        let count state = ordered |> List.filter (fun entry -> entry.State = state) |> List.length
        let coverage = {
            Observed = count CoverageState.Observed
            Skipped = count CoverageState.Skipped
            Unknown = count CoverageState.Unknown
            Entries = ordered
        }
        let all =
            if overBudget then
                (5, Budgets.AnalysisBudgetReason) :: conditions
            else
                conditions
        let verdict =
            match all |> List.sortBy fst with
            | (_, reason) :: _ -> AnalysisVerdict.Inconclusive reason
            | [] when coverage.Skipped > 0 || coverage.Unknown > 0 ->
                AnalysisVerdict.Inconclusive $"coverage incomplete: {coverage.Skipped} skipped, {coverage.Unknown} unknown"
            | [] when ordered.IsEmpty -> AnalysisVerdict.Inconclusive "no project or file was checked"
            | [] when not observed.IsEmpty -> AnalysisVerdict.Findings
            | [] -> AnalysisVerdict.Clean
        {
            Verdict = verdict
            ErrorCount = observed |> List.filter (fun item -> item.Severity = ErrorDiagnostic) |> List.length
            WarningCount = observed |> List.filter (fun item -> item.Severity = WarningDiagnostic) |> List.length
            ObservedFindings = observed.Length
            Findings = List.truncate Budgets.MaxRetainedDiagnostics observed
            Coverage = coverage
        }
