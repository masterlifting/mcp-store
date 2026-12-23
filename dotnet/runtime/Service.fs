namespace Mcp.Dotnet

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks

module private DetailSource =
    let diagnosticValues severity diagnostics =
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

    let complete handle execution operation diagnostics tests =
        task {
            let evidence =
                { Operation = operation
                  Process = execution
                  Diagnostics = diagnostics
                  Tests = tests
                  MetadataPath = handle.Paths.Metadata
                  ParsedEvidencePath = handle.Paths.ParsedEvidence }

            match! ArtifactFiles.writeEvidence handle evidence with
            | Error error -> return Error error
            | Ok() -> return registry.Complete(handle, evidence)
        }

    let abort handle error =
        registry.Abort handle
        Error error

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
                                      QuotaTruncated = observed > retained; DrainIncomplete = not ended } }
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
                                    let! completion = complete handle execution VerificationOperation.Run diagnostics None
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
                                complete handle processExecution VerificationOperation.Build diagnostics None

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
                        return streamPage request evidence.Process.StdoutPath evidence.Process.StdoutBytes evidence.Process.StdoutEnded
                    elif request.Kind = DetailKind.Stderr then
                        return streamPage request evidence.Process.StderrPath evidence.Process.StderrBytes evidence.Process.StderrEnded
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
                            | DetailKind.Stdout
                            | DetailKind.Stderr -> invalidOp "stream pages are handled separately"

                        match valuesResult with
                        | Error error -> return Error error
                        | Ok values -> return Budgets.page effectiveBudgets request values
        }

    member _.EndSession() = registry.EndSession()
    member _.ArtifactCount = registry.Count

    interface IDisposable with
        member this.Dispose() = this.EndSession()
