namespace Mcp.Dotnet

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks

module private DetailSource =
    let diagnosticValues severity (diagnostics: Diagnostic list) =
        diagnostics
        |> List.filter (fun item -> item.Severity = severity)
        |> List.map Budgets.diagnosticText

    let failedTests tests =
        tests
        |> List.filter (fun item -> item.Outcome = TestOutcome.Failed)
        |> List.map Budgets.testText

    // Read both artifacts here so paging never exposes partially owned evidence.
    let output stdoutPath stderrPath : Async<Result<string list, VerificationError>> =
        async {
            if not (File.Exists stdoutPath) || not (File.Exists stderrPath) then
                return Error(MissingArtifact "captured output artifact is missing")
            else
                try
                    let! stdoutLines = TaskAwait.operational (File.ReadAllLinesAsync stdoutPath)
                    let! stderrLines = TaskAwait.operational (File.ReadAllLinesAsync stderrPath)

                    return
                        Ok(
                            [ yield! stdoutLines |> Array.map (fun line -> $"stdout: {line}")
                              yield! stderrLines |> Array.map (fun line -> $"stderr: {line}") ]
                        )
                with
                | :? OperationCanceledException as error -> return raise error
                | :? IOException as error ->
                    return Error(MissingArtifact $"captured output artifact could not be read: {error.Message}")
                | :? UnauthorizedAccessException as error ->
                    return Error(MissingArtifact $"captured output artifact could not be read: {error.Message}")
        }

type private Lease =
    { Gate: SemaphoreSlim
      mutable Refs: int }

type DotnetService(
    workspaceRoot: string,
    artifactRoot: string,
    ?dotnetHost: string,
    ?budgets: DotnetBudgets,
    ?retention: TimeSpan
) =
    let rootResult = PathAuthorization.validateWorkspace workspaceRoot

    let root =
        match rootResult with
        | Ok value -> value
        | Error error -> invalidArg (nameof workspaceRoot) (VerificationError.message error)

    let effectiveBudgets = budgets |> Option.defaultValue Budgets.Defaults
    let injectedHost = dotnetHost |> Option.defaultValue ""
    let leaseLock = obj()
    let runLocks =
        Dictionary<string, Lease>(
            if OperatingSystem.IsWindows() then StringComparer.OrdinalIgnoreCase else StringComparer.Ordinal
        )

    let acquireReference path =
        lock leaseLock (fun () ->
            let lease =
                match runLocks.TryGetValue path with
                | true, existing -> existing
                | _ ->
                    let created = { Gate = new SemaphoreSlim(1, 1); Refs = 0 }
                    runLocks.Add(path, created)
                    created
            lease.Refs <- lease.Refs + 1
            lease)

    let releaseReference path lease acquired =
        lock leaseLock (fun () ->
            if acquired then lease.Gate.Release() |> ignore
            lease.Refs <- lease.Refs - 1
            if lease.Refs = 0 then
                runLocks.Remove path |> ignore
                lease.Gate.Dispose())

    do
        match Budgets.validate effectiveBudgets with
        | Ok _ -> ()
        | Error error -> invalidArg (nameof budgets) (VerificationError.message error)

    let rootForArtifacts =
        match PathAuthorization.validateArtifactRoot root artifactRoot with
        | Ok value -> value
        | Error error -> invalidArg (nameof artifactRoot) (VerificationError.message error)

    let registry =
        new ArtifactRegistry(
            rootForArtifacts,
            PathAuthorization.workspaceNamespace root,
            retention |> Option.defaultValue (TimeSpan.FromHours 1.0),
            quotas = Budgets.DefaultArtifactQuotas
        )

    let emptyPaths =
        { Directory = ""
          Metadata = ""
          Stdout = ""
          Stderr = ""
          Binlog = ""
          Trx = ""
          ScriptResult = ""
          ParsedEvidence = "" }

    let readOutput execution =
        task {
            let! stdoutResult = ArtifactFiles.readAsync execution.StdoutPath
            let! stderrResult = ArtifactFiles.readAsync execution.StderrPath

            match stdoutResult, stderrResult with
            | Ok stdout, Ok stderr -> return Ok(stdout, stderr)
            | Error error, _ -> return Error error
            | _, Error error -> return Error error
        }

    let complete handle execution operation diagnostics tests analysis =
        task {
            let evidence =
                { Operation = operation
                  Process = execution
                  Diagnostics = diagnostics
                  Tests = tests
                  Analysis = analysis
                  MetadataPath = handle.Paths.Metadata
                  ParsedEvidencePath = handle.Paths.ParsedEvidence }

            match! ArtifactFiles.writeEvidence handle evidence with
            | Error error -> return Error error
            | Ok() -> return registry.Complete(handle, evidence)
        }

    let abort handle error =
        registry.Abort handle
        Error error

    let analysisArtifactError error =
        match error with
        | ArtifactFailure _ -> ArtifactFailure "analysis artifact operation failed"
        | MissingArtifact _ -> MissingArtifact "analysis artifact could not be read"
        | ProcessStartFailure _ -> ProcessStartFailure "analysis process or capture failed"
        | _ -> error

    let execute handle invocation cancellationToken timeout queueTimeout =
        task {
            let! processResult =
                ProcessRunner.runWithQuotas invocation handle.Paths cancellationToken timeout queueTimeout Budgets.DefaultArtifactQuotas (fun () -> registry.CheckQuota handle)
            match processResult with
            | Error error -> return Error error
            | Ok execution ->
                let! outputResult = readOutput execution
                return outputResult |> Result.map (fun (stdout, stderr) -> execution, stdout, stderr)
        }

    // Runs the check-only format steps sequentially under one deadline and one run directory; steps stop at the first inconclusive condition.
    let formatRun
        (handle: RunHandle)
        invocation
        (options: AnalyzeOptions)
        (cancellationToken: CancellationToken)
        (remaining: unit -> TimeSpan)
        (queueTimeout: VerificationError)
        : Task<Result<CapturedProcess * AnalysisEvidence, VerificationError>> =
        task {
            let started = Stopwatch.StartNew()
            let quotas = Budgets.DefaultArtifactQuotas
            let comparer = if OperatingSystem.IsWindows() then StringComparer.OrdinalIgnoreCase else StringComparer.Ordinal
            let budgetReason = "analysis budget exceeded; counts are lower bounds"
            let target = AuthorizedInvocation.target invocation
            let extension = target |> Option.map (fun value -> Path.GetExtension(value).ToLowerInvariant()) |> Option.defaultValue ""
            let key = target |> Option.map (fun value -> Path.GetRelativePath(root, value)) |> Option.defaultValue "."
            let noRestore = options.NoRestore |> Option.defaultValue false
            let processes = ResizeArray<CapturedProcess>()
            let stepFiles = ResizeArray<ArtifactPaths>()
            let findings = ResizeArray<AnalysisFinding>()
            let conditions = ResizeArray<int * string>()
            let states = Dictionary<string, CoverageState>(StringComparer.Ordinal)
            let mutable hit: ProcessStatus option = None
            let mutable failure: VerificationError option = None
            let exitOf (value: CapturedProcess) =
                match value.Status with
                | ProcessStatus.Completed code -> Some code
                | _ -> None
            // Rank 5 (budget) and 13 (one project's F# sources) do not prevent later independent steps.
            let blocked () =
                hit.IsSome || failure.IsSome || conditions |> Seq.exists (fun (rank, _) -> rank <> 5 && rank <> 13)
            let checkDeadline () =
                if hit.IsNone && cancellationToken.IsCancellationRequested then hit <- Some ProcessStatus.Cancelled
                elif hit.IsNone && remaining () <= TimeSpan.Zero then hit <- Some ProcessStatus.TimedOut

            let runStep (arguments: string list) =
                task {
                    let index = processes.Count
                    checkDeadline ()
                    if index > 0 && hit.IsSome then
                        return None
                    else
                        let paths = Format.stepPaths handle.Paths index
                        stepFiles.Add paths
                        let! result =
                            ProcessRunner.runWithQuotas
                                (AuthorizedInvocation.withArguments arguments invocation)
                                paths
                                cancellationToken
                                remaining
                                (if index = 0 then Some queueTimeout else None)
                                quotas
                                (fun () -> registry.CheckQuota handle)
                        match result with
                        | Error error ->
                            failure <- Some error
                            return None
                        | Ok value ->
                            processes.Add value
                            match value.Status with
                            | ProcessStatus.Completed _ -> ()
                            | status -> hit <- Some status
                            return Some value
                }

            let formatStep subcommand (workspace: string) includeFile withBinlog =
                task {
                    let reportPath = Format.stepReport handle.Paths processes.Count
                    let binlog = if withBinlog then Some handle.Paths.Binlog else None
                    let! step = runStep (Invocation.formatArguments subcommand workspace includeFile noRestore reportPath binlog)
                    match step |> Option.bind exitOf with
                    | Some code when code <> 0 && code <> 2 ->
                        conditions.Add(7, $"dotnet format {subcommand} exited with code {code}")
                        return None
                    | Some code -> return Some(code, reportPath)
                    | None -> return None
                }

            let changesOf (code, reportPath) =
                let parsed = Format.report root reportPath
                checkDeadline ()
                match parsed with
                | None ->
                    conditions.Add(9, "dotnet format report is missing or invalid")
                    None
                | Some changes when (code = 2) = List.isEmpty changes ->
                    conditions.Add(10, "dotnet format exit code and report disagree")
                    None
                | Some changes -> Some changes

            let scanBinlog () =
                task {
                    checkDeadline ()
                    if hit.IsSome then return None
                    else
                        use linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                        linked.CancelAfter(remaining ())
                        try
                            let! scan = Task.Run(fun () -> Format.scan root handle.Paths.Binlog quotas.MaxBinlogBytes linked.Token)
                            return Some scan
                        with :? OperationCanceledException ->
                            hit <- Some(if cancellationToken.IsCancellationRequested then ProcessStatus.Cancelled else ProcessStatus.TimedOut)
                            return None
                }

            // files are (project, workspace-relative path); true when every batch gave a definitive result.
            let fantomas (files: (string option * string) list) =
                task {
                    let owners = Dictionary<string, string option * string>(StringComparer.Ordinal)
                    for (project, relative) in files do
                        owners[Format.argumentOf relative] <- (project, relative)
                    let mutable definitive = true
                    for batch in Format.batches (files |> List.map (snd >> Format.argumentOf)) do
                        if not definitive || blocked () then
                            definitive <- false
                        else
                            let! step = runStep (Invocation.fantomasArguments batch)
                            match step with
                            | None -> definitive <- false
                            | Some value ->
                                let! output = readOutput value
                                match output, exitOf value with
                                | Ok(stdout, stderr), Some code ->
                                    let truncated =
                                        not value.StdoutEnded || not value.StderrEnded
                                        || value.StdoutBytes > quotas.MaxStdoutBytes || value.StderrBytes > quotas.MaxStderrBytes
                                    match Format.fantomasFindings batch code truncated (stdout + "\n" + stderr) with
                                    | Ok matched ->
                                        for argument in matched do
                                            let project, relative = owners[argument]
                                            findings.Add(Format.fantomasFinding project relative)
                                    | Error condition ->
                                        conditions.Add condition
                                        definitive <- false
                                | Error error, _ ->
                                    failure <- Some error
                                    definitive <- false
                                | _ -> definitive <- false
                    return definitive
                }

            let projectRoute = target.IsNone || List.contains extension [ ".sln"; ".slnx"; ".csproj"; ".vbproj"; ".fsproj" ]
            if projectRoute then
                let workspace = key
                let! whitespace = formatStep "whitespace" workspace None true
                match whitespace with
                | None -> ()
                | Some first ->
                    match! scanBinlog () with
                    | None -> ()
                    | Some scan when scan.Failure.IsSome -> conditions.Add(8, scan.Failure.Value)
                    | Some scan when List.isEmpty scan.Projects || List.isEmpty scan.Compilers ->
                        conditions.Add(12, "no project was loaded by dotnet format")
                    | Some scan ->
                        if scan.Budget then conditions.Add(5, budgetReason)
                        let sourceOwners = Dictionary<string, string>(comparer)
                        for compiler in scan.Compilers |> List.filter (fun item -> item.Compiler <> "Fsc") do
                            for source in compiler.Sources do
                                sourceOwners.TryAdd(source, compiler.ProjectFile) |> ignore
                        let collect step =
                            match changesOf step with
                            | Some changes ->
                                for change in changes do
                                    let project =
                                        match sourceOwners.TryGetValue(Path.GetFullPath(change.ChangedFile, root)) with
                                        | true, value -> Some value
                                        | _ -> None
                                    findings.Add(Format.changeFinding project change)
                                true
                            | None -> false
                        let whitespaceOk = collect first
                        let hasCSharp = scan.Compilers |> List.exists (fun item -> item.Compiler <> "Fsc")
                        let mutable styleOk = not hasCSharp
                        if whitespaceOk && hasCSharp && not (blocked ()) then
                            match! formatStep "style" workspace None false with
                            | Some step -> styleOk <- collect step
                            | None -> ()
                        let files, unknown = Format.fsharpSources root scan.Compilers
                        for KeyValue(_, reason) in unknown do
                            conditions.Add(13, reason)
                        let files =
                            if files.Length > Budgets.MaxAnalysisPairs then
                                conditions.Add(5, budgetReason)
                                List.truncate Budgets.MaxAnalysisPairs files
                            else files
                        let mutable fantomasOk = false
                        if List.isEmpty files then fantomasOk <- true
                        elif not (blocked ()) then
                            if Format.fantomasDeclared root then
                                let! definitive = fantomas (files |> List.map (fun (project, relative) -> Some project, relative))
                                fantomasOk <- definitive
                            else conditions.Add(14, "Fantomas is not declared in the workspace tool manifest")
                        for project in scan.Projects do
                            let kinds = scan.Compilers |> List.filter (fun item -> comparer.Equals(item.ProjectFile, project)) |> List.map (fun item -> item.Compiler)
                            states[project] <-
                                if List.isEmpty kinds then CoverageState.Skipped
                                elif List.contains "Fsc" kinds then
                                    if fantomasOk && not (unknown.ContainsKey project) then CoverageState.Observed else CoverageState.Unknown
                                elif whitespaceOk && styleOk then CoverageState.Observed
                                else CoverageState.Unknown
            elif extension = ".cs" then
                let file = target.Value
                states[key] <- CoverageState.Unknown
                let owner = Format.owningProject root file
                match owner with
                | CsOwner.Ambiguous -> conditions.Add(6, "owning project of the .cs file is ambiguous")
                | _ ->
                    let ownerProject =
                        match owner with
                        | CsOwner.Owned project -> Some(Path.GetRelativePath(root, project))
                        | _ -> None
                    let workspace = ownerProject |> Option.defaultValue key
                    let includeFile = ownerProject |> Option.map (fun _ -> key)
                    match! formatStep "whitespace" workspace includeFile true with
                    | None -> ()
                    | Some first ->
                        match! scanBinlog () with
                        | None -> ()
                        | Some scan when scan.Failure.IsSome -> conditions.Add(8, scan.Failure.Value)
                        | Some scan ->
                            // Scanned project files use the normalized separator form of PathAuthorization.relativePath.
                            let ownerKey = ownerProject |> Option.map (PathAuthorization.relativePath root)
                            let compiled =
                                scan.Compilers
                                |> List.filter (fun item ->
                                    item.Compiler = "Csc"
                                    && (ownerKey |> Option.forall (fun project -> comparer.Equals(item.ProjectFile, project)))
                                    && item.Sources |> List.exists (fun source -> comparer.Equals(source, file)))
                            if List.isEmpty compiled then
                                conditions.Add(
                                    11,
                                    if ownerProject.IsSome then "the .cs file is not compiled by its owning project"
                                    else "the .cs file was not loaded by dotnet format"
                                )
                            else
                                let project = Some compiled.Head.ProjectFile
                                let collect step =
                                    match changesOf step with
                                    | Some changes ->
                                        for change in changes do
                                            findings.Add(Format.changeFinding project change)
                                        true
                                    | None -> false
                                if collect first && not (blocked ()) then
                                    match! formatStep "style" workspace includeFile false with
                                    | Some step when collect step -> states[key] <- CoverageState.Observed
                                    | _ -> ()
            else
                states[key] <- CoverageState.Unknown
                if Format.fantomasDeclared root then
                    let! definitive = fantomas [ None, key ]
                    if definitive then states[key] <- CoverageState.Observed
                else conditions.Add(14, "Fantomas is not declared in the workspace tool manifest")

            match failure with
            | Some error -> return Error error
            | None ->
                match hit with
                | Some ProcessStatus.TimedOut -> conditions.Add(3, "format check timed out")
                | Some ProcessStatus.Cancelled -> conditions.Add(4, "format check was cancelled")
                | _ -> ()
                if states.Count = 0 && not (conditions |> Seq.exists (fun (rank, _) -> rank = 8 || rank = 12)) then
                    states[key] <- CoverageState.Unknown
                match Format.concatenate handle.Paths (List.ofSeq stepFiles) with
                | Error error -> return Error error
                | Ok() ->
                    let combined =
                        { Status =
                            match hit with
                            | Some status -> status
                            | None -> ProcessStatus.Completed(processes |> Seq.choose exitOf |> Seq.tryFind ((<>) 0) |> Option.defaultValue 0)
                          Duration = started.Elapsed
                          StdoutPath = handle.Paths.Stdout
                          StderrPath = handle.Paths.Stderr
                          StdoutBytes = processes |> Seq.sumBy (fun value -> value.StdoutBytes)
                          StderrBytes = processes |> Seq.sumBy (fun value -> value.StderrBytes)
                          StdoutEnded = processes |> Seq.forall (fun value -> value.StdoutEnded)
                          StderrEnded = processes |> Seq.forall (fun value -> value.StderrEnded)
                          Stdin = StdinOutcome.None }
                    let entries =
                        [ for KeyValue(project, state) in states ->
                            ({ Project = project; TargetFramework = None; State = state }: ProjectCoverage) ]
                    return Ok(combined, Format.evidence (List.ofSeq findings) entries (List.ofSeq conditions))
        }

    let prefixBytes maxBytes (value: string) =
        let bytes = Encoding.UTF8.GetBytes value
        let chars = Array.zeroCreate<char> (min maxBytes bytes.Length)
        let count = Encoding.UTF8.GetDecoder().GetChars(bytes, 0, min maxBytes bytes.Length, chars, 0, false)
        String(chars, 0, count)

    let streamPage request path observed ended =
        match Budgets.validatePage effectiveBudgets request with
        | Error error -> Error error
        | Ok limit ->
            try
                use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
                let retained = stream.Length
                let total = int ((retained + 359L) / 360L)
                let start = int64 request.Offset * 360L
                let count = int (min (int64 limit * 360L) (max 0L (retained - start)))
                let buffer = Array.zeroCreate<byte> count
                if count > 0 then
                    stream.Position <- start
                    stream.ReadExactly(buffer, 0, count)
                let items =
                    [ for position in 0 .. 360 .. count - 1 do
                        yield Convert.ToBase64String(buffer, position, min 360 (count - position)) ]
                Ok
                    { RunId = request.RunId
                      Kind = request.Kind
                      Offset = request.Offset
                      Limit = limit
                      Total = total
                      Items = items
                      HasMore = int64 request.Offset + int64 items.Length < int64 total
                      Stream = Some { ObservedBytes = observed; RetainedBytes = retained
                                      QuotaTruncated = observed > retained; DrainIncomplete = not ended }
                      Analysis = None }
            with
            | :? IOException as error -> Error(MissingArtifact $"captured output artifact could not be read: {error.Message}")
            | :? UnauthorizedAccessException as error -> Error(MissingArtifact $"captured output artifact could not be read: {error.Message}")

    member _.VerifyRun
        (options: RunOptions, ?cancellationToken: CancellationToken)
        : Task<Result<CompactRunResult, VerificationError>> =
        task {
            let stopwatch = Stopwatch.StartNew()
            let cancellationToken = cancellationToken |> Option.defaultValue CancellationToken.None
            match Invocation.run root injectedHost effectiveBudgets options emptyPaths with
            | Error error -> return Error error
            | Ok initial ->
                let path = (AuthorizedInvocation.target initial).Value
                let timeout = AuthorizedInvocation.timeout initial
                let isCs = String.Equals(Path.GetExtension path, ".cs", StringComparison.OrdinalIgnoreCase)
                let lease = if isCs then Some(acquireReference path) else None
                let mutable acquired = false
                try
                    let remaining () = timeout - stopwatch.Elapsed
                    let! entered =
                        task {
                            match lease with
                            | None -> return true
                            | Some value ->
                                let wait = remaining ()
                                if wait <= TimeSpan.Zero then return false
                                else return! value.Gate.WaitAsync(wait, cancellationToken)
                        }
                    acquired <- entered && lease.IsSome
                    cancellationToken.ThrowIfCancellationRequested()
                    if isCs && (not entered || remaining () <= TimeSpan.Zero) then
                        return Error(QueueTimeout $"run queue wait exceeded timeoutMs {int64 timeout.TotalMilliseconds}")
                    else
                        match registry.Start VerificationOperation.Run with
                        | Error error -> return Error error
                        | Ok handle ->
                            match Invocation.run root injectedHost effectiveBudgets options handle.Paths with
                            | Error error -> return abort handle error
                            | Ok invocation ->
                                let queueTimeout = QueueTimeout $"run deadline expired before process launch, timeoutMs {int64 timeout.TotalMilliseconds}"
                                let! processResult = execute handle invocation cancellationToken remaining (Some queueTimeout)
                                match processResult with
                                | Error error -> return abort handle error
                                | Ok(execution, stdout, stderr) ->
                                    let diagnostics = Parsers.buildDiagnostics stdout stderr
                                    let! completion = complete handle execution VerificationOperation.Run diagnostics None None
                                    match completion with
                                    | Error error -> return abort handle error
                                    | Ok() ->
                                        return Ok
                                            { Summary = Budgets.compactBuild effectiveBudgets handle.RunId VerificationOperation.Run execution diagnostics
                                              Stdout = prefixBytes 8192 stdout
                                              Stderr = prefixBytes 4096 stderr
                                              StdoutBytes = execution.StdoutBytes
                                              StderrBytes = execution.StderrBytes
                                              Stdin = execution.Stdin }
                finally
                    lease |> Option.iter (fun value -> releaseReference path value acquired)
        }

    member _.VerifyBuild
        (options: BuildOptions, ?cancellationToken: CancellationToken)
        : Task<Result<CompactBuildResult, VerificationError>> =
        task {
            let cancellationToken = cancellationToken |> Option.defaultValue CancellationToken.None

            match Invocation.build root injectedHost effectiveBudgets options emptyPaths with
            | Error error -> return Error error
            | Ok _ ->
                match registry.Start VerificationOperation.Build with
                | Error error -> return Error error
                | Ok handle ->
                    match Invocation.build root injectedHost effectiveBudgets options handle.Paths with
                    | Error error -> return abort handle error
                    | Ok invocation ->
                        let! processResult = execute handle invocation cancellationToken (fun () -> AuthorizedInvocation.timeout invocation) None

                        match processResult with
                        | Error error -> return abort handle error
                        | Ok(processExecution, stdout, stderr) ->
                            let diagnostics = Parsers.buildDiagnostics stdout stderr

                            let! completion =
                                complete handle processExecution VerificationOperation.Build diagnostics None None

                            match completion with
                            | Error error -> return abort handle error
                            | Ok() ->
                                return
                                    Ok(
                                        Budgets.compactBuild
                                            effectiveBudgets
                                            handle.RunId
                                            VerificationOperation.Build
                                            processExecution
                                            diagnostics
                                    )
        }

    member _.VerifyAnalyze
        (options: AnalyzeOptions, ?cancellationToken: CancellationToken)
        : Task<Result<CompactAnalyzeResult, VerificationError>> =
        task {
            let stopwatch = Stopwatch.StartNew()
            let cancellationToken = cancellationToken |> Option.defaultValue CancellationToken.None
            let emptyEvidence reason : AnalysisEvidence =
                { Verdict = AnalysisVerdict.Inconclusive reason
                  ErrorCount = 0
                  WarningCount = 0
                  ObservedFindings = 0
                  Findings = []
                  Coverage = { Observed = 0; Skipped = 0; Unknown = 0; Entries = [] } }
            let quotaResult reason : CompactAnalyzeResult =
                { RunId = None
                  Status = VerificationStatus.InfrastructureFailure
                  ExitCode = None
                  DurationMs = stopwatch.ElapsedMilliseconds
                  Verdict = AnalysisVerdict.Inconclusive reason
                  ErrorCount = 0
                  WarningCount = 0
                  ObservedFindings = 0
                  RetainedFindings = 0
                  Coverage = { Observed = 0; Skipped = 0; Unknown = 0; Entries = [] }
                  Findings = []
                  DetailsAvailable = false }
            match Invocation.analyze root injectedHost effectiveBudgets options emptyPaths with
            | Error error -> return Error error
            | Ok initial ->
                let path = AuthorizedInvocation.target initial
                let isScript = path |> Option.exists (fun value -> String.Equals(Path.GetExtension value, ".fsx", StringComparison.OrdinalIgnoreCase))
                let timeout = AuthorizedInvocation.timeout initial
                let remaining () = timeout - stopwatch.Elapsed
                let lease =
                    path
                    |> Option.filter (fun value -> String.Equals(Path.GetExtension value, ".cs", StringComparison.OrdinalIgnoreCase))
                    |> Option.map (fun value -> value, acquireReference value)
                let mutable acquired = false
                try
                    let! entered =
                        task {
                            match lease with
                            | None -> return true
                            | Some(_, value) ->
                                let wait = remaining ()
                                if wait <= TimeSpan.Zero then return false
                                else return! value.Gate.WaitAsync(wait, cancellationToken)
                        }
                    acquired <- entered && lease.IsSome
                    cancellationToken.ThrowIfCancellationRequested()
                    if lease.IsSome && (not entered || remaining () <= TimeSpan.Zero) then
                        return Error(QueueTimeout $"analyze queue wait exceeded timeoutMs {int64 timeout.TotalMilliseconds}")
                    else
                        match registry.Start VerificationOperation.Analyze with
                        | Error error -> return Error(analysisArtifactError error)
                        | Ok handle ->
                            let mutable completed = false
                            try
                                match Invocation.analyze root injectedHost effectiveBudgets options handle.Paths with
                                | Error error -> return Error error
                                | Ok invocation when options.Checks = Some [ "format" ] ->
                                    let queueTimeout = QueueTimeout $"analyze deadline expired before process launch, timeoutMs {int64 timeout.TotalMilliseconds}"
                                    let! formatted = formatRun handle invocation options cancellationToken remaining queueTimeout
                                    match formatted with
                                    | Error(ArtifactQuotaExceeded message) -> return Ok(quotaResult message)
                                    | Error error -> return Error(analysisArtifactError error)
                                    | Ok(execution, analysis) ->
                                        let diagnostics =
                                            analysis.Findings
                                            |> List.map (fun finding ->
                                                { Severity = finding.Severity
                                                  Code = finding.Code
                                                  File = finding.File
                                                  Line = finding.StartLine
                                                  Column = finding.StartColumn
                                                  Message = finding.Message })
                                        let! completion = complete handle execution VerificationOperation.Analyze diagnostics None (Some analysis)
                                        match completion with
                                        | Error(ArtifactQuotaExceeded message) -> return Ok(quotaResult message)
                                        | Error error -> return Error(analysisArtifactError error)
                                        | Ok() ->
                                            completed <- true
                                            return Ok(Budgets.compactAnalyze effectiveBudgets (Some handle.RunId) execution analysis)
                                | Ok invocation ->
                                    let queueTimeout = QueueTimeout $"analyze deadline expired before process launch, timeoutMs {int64 timeout.TotalMilliseconds}"
                                    let! processResult = execute handle invocation cancellationToken remaining (Some queueTimeout)
                                    match processResult with
                                    | Error(ArtifactQuotaExceeded message) -> return Ok(quotaResult message)
                                    | Error error -> return Error(analysisArtifactError error)
                                    | Ok(execution, stdout, stderr) ->
                                        let! analysis, overrideStatus =
                                            task {
                                                match execution.Status with
                                                | ProcessStatus.TimedOut -> return emptyEvidence (if isScript then "script check timed out" else "build timed out"), None
                                                | ProcessStatus.Cancelled -> return emptyEvidence (if isScript then "script check was cancelled" else "build was cancelled"), None
                                                | ProcessStatus.Completed exitCode ->
                                                    let time = remaining ()
                                                    if time <= TimeSpan.Zero then
                                                        return emptyEvidence (if isScript then "script result validation exceeded the deadline" else "binlog replay exceeded the deadline"), Some VerificationStatus.TimedOut
                                                    else
                                                        use linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                                                        linked.CancelAfter(time)
                                                        try
                                                            let isSolution =
                                                                path |> Option.exists (fun value ->
                                                                    let extension = Path.GetExtension value
                                                                    String.Equals(extension, ".sln", StringComparison.OrdinalIgnoreCase)
                                                                    || String.Equals(extension, ".slnx", StringComparison.OrdinalIgnoreCase))
                                                            let! value = Task.Run(fun () -> if isScript then ScriptResult.analyze root path.Value handle.Paths.ScriptResult exitCode else Binlog.analyze root handle.Paths.Binlog Budgets.DefaultArtifactQuotas.MaxBinlogBytes isSolution linked.Token)
                                                            linked.Token.ThrowIfCancellationRequested()
                                                            let value =
                                                                if not isScript && exitCode <> 0 && value.Verdict = AnalysisVerdict.Clean then
                                                                    { value with Verdict = AnalysisVerdict.Inconclusive "build exited unsuccessfully without a logged diagnostic" }
                                                                else value
                                                            return value, None
                                                        with :? OperationCanceledException ->
                                                            if cancellationToken.IsCancellationRequested then
                                                                return emptyEvidence (if isScript then "script result validation was cancelled" else "binlog replay was cancelled"), Some VerificationStatus.Cancelled
                                                            else
                                                                return emptyEvidence (if isScript then "script result validation exceeded the deadline" else "binlog replay exceeded the deadline"), Some VerificationStatus.TimedOut
                                            }
                                        let diagnostics =
                                            if isScript then
                                                analysis.Findings
                                                |> List.map (fun finding ->
                                                    { Severity = finding.Severity
                                                      Code = finding.Code
                                                      File = finding.File
                                                      Line = finding.StartLine
                                                      Column = finding.StartColumn
                                                      Message = finding.Message })
                                            else Parsers.buildDiagnostics stdout stderr
                                        let! completion = complete handle execution VerificationOperation.Analyze diagnostics None (Some analysis)
                                        match completion with
                                        | Error(ArtifactQuotaExceeded message) -> return Ok(quotaResult message)
                                        | Error error -> return Error(analysisArtifactError error)
                                        | Ok() ->
                                            completed <- true
                                            let compact = Budgets.compactAnalyze effectiveBudgets (Some handle.RunId) execution analysis
                                            return Ok { compact with Status = overrideStatus |> Option.defaultValue compact.Status }
                            finally
                                if not completed then registry.Abort handle
                finally
                    lease |> Option.iter (fun (value, reference) -> releaseReference value reference acquired)
        }

    member _.VerifyTest
        (options: TestOptions, ?cancellationToken: CancellationToken)
        : Task<Result<CompactTestResult, VerificationError>> =
        task {
            let cancellationToken = cancellationToken |> Option.defaultValue CancellationToken.None

            match Invocation.test root injectedHost effectiveBudgets options emptyPaths with
            | Error error -> return Error error
            | Ok _ ->
                match registry.Start VerificationOperation.Test with
                | Error error -> return Error error
                | Ok handle ->
                    match Invocation.test root injectedHost effectiveBudgets options handle.Paths with
                    | Error error -> return abort handle error
                    | Ok invocation ->
                        let! processResult = execute handle invocation cancellationToken (fun () -> AuthorizedInvocation.timeout invocation) None

                        match processResult with
                        | Error error -> return abort handle error
                        | Ok(processExecution, stdout, stderr) ->
                            let! evidence = Parsers.tests handle.Paths.Trx stdout stderr
                            let diagnostics = Parsers.buildDiagnostics stdout stderr

                            let! completion =
                                complete
                                    handle
                                    processExecution
                                    VerificationOperation.Test
                                     diagnostics
                                     (Some evidence)
                                     None

                            match completion with
                            | Error error -> return abort handle error
                            | Ok() ->
                                return Ok(Budgets.compactTest effectiveBudgets handle.RunId processExecution evidence)
        }

    member _.Details(request: DetailRequest) : Task<Result<DetailPage, VerificationError>> =
        task {
            let runIdResult =
                if String.IsNullOrWhiteSpace request.RunId then
                    Error(UnknownRunId "runId must be non-empty")
                else
                    Ok request.RunId

            match runIdResult with
            | Error error -> return Error error
            | Ok _ ->
                match registry.Get request.RunId with
                | Error error -> return Error error
                | Ok evidence ->
                    if not (File.Exists evidence.MetadataPath) || not (File.Exists evidence.ParsedEvidencePath) then
                        return Error(MissingArtifact "verification evidence artifact is missing")
                    elif request.Kind = DetailKind.Stdout then
                        let result = streamPage request evidence.Process.StdoutPath evidence.Process.StdoutBytes evidence.Process.StdoutEnded
                        return if evidence.Operation = VerificationOperation.Analyze then Result.mapError analysisArtifactError result else result
                    elif request.Kind = DetailKind.Stderr then
                        let result = streamPage request evidence.Process.StderrPath evidence.Process.StderrBytes evidence.Process.StderrEnded
                        return if evidence.Operation = VerificationOperation.Analyze then Result.mapError analysisArtifactError result else result
                    elif request.Kind = DetailKind.Analysis then
                        match evidence.Analysis with
                        | None -> return Error(UnsupportedDetailKind "analysis details are available only for analyze runs")
                        | Some analysis ->
                            let values =
                                (analysis.Coverage.Entries |> List.map AnalysisEntry.Coverage)
                                @ (analysis.Findings |> List.map AnalysisEntry.Finding)
                            return Budgets.analysisPage effectiveBudgets request values
                    else
                        let! valuesResult =
                            match request.Kind with
                            | DetailKind.Errors ->
                                task { return Ok(DetailSource.diagnosticValues DiagnosticSeverity.ErrorDiagnostic evidence.Diagnostics) }
                            | DetailKind.Warnings ->
                                task { return Ok(DetailSource.diagnosticValues DiagnosticSeverity.WarningDiagnostic evidence.Diagnostics) }
                            | DetailKind.FailedTests ->
                                match evidence.Tests with
                                | Some { Trx = Parsed cases } -> task { return Ok(DetailSource.failedTests cases) }
                                | Some _ ->
                                    task { return Error(UnavailableTestDetail "failed-test details require a retained TRX artifact") }
                                | None ->
                                    task { return Error(UnavailableTestDetail "failed-test details are unavailable for this run") }
                            | DetailKind.Output ->
                                DetailSource.output evidence.Process.StdoutPath evidence.Process.StderrPath
                                |> Async.StartImmediateAsTask
                            | DetailKind.Analysis -> invalidOp "analysis pages are handled separately"
                            | DetailKind.Stdout
                            | DetailKind.Stderr -> invalidOp "stream pages are handled separately"

                        match valuesResult with
                        | Error error ->
                            return Error(if evidence.Operation = VerificationOperation.Analyze then analysisArtifactError error else error)
                        | Ok values -> return Budgets.page effectiveBudgets request values
        }

    member _.EndSession() = registry.EndSession()
    member _.ArtifactCount = registry.Count

    interface IDisposable with
        member this.Dispose() = this.EndSession()
