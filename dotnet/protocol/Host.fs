namespace Mcp.Dotnet

open System
open System.Collections.Generic
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading.Tasks
open ModelContextProtocol
open ModelContextProtocol.Protocol

// System.Text.Json needs the public record constructor that private F# types do not have.
type BuildArguments =
    { Target: string option
      Configuration: string option
      NoRestore: bool option
      TimeoutMs: int option }

type TestArguments =
    { Target: string option
      Configuration: string option
      Filter: string option
      NoBuild: bool option
      TimeoutMs: int option }

type RunArguments =
    { File: string
      Args: string list option
      Stdin: string option
      NoCache: bool option
      TimeoutMs: int option }

type DetailsArguments =
    { RunId: string
      Kind: string
      Offset: int option
      Limit: int option }

module private McpHost =
    let private buildSchema =
        """{"type":"object","additionalProperties":false,"properties":{"target":{"type":"string","description":"Workspace-relative .NET project or solution file."},"configuration":{"type":"string","minLength":1,"maxLength":64,"pattern":"^[A-Za-z0-9_.-]+$","default":"Release","description":"Safe configuration name; defaults to Release."},"noRestore":{"type":"boolean","default":false,"description":"Skip restore; defaults to false."},"timeoutMs":{"type":"integer","minimum":100,"maximum":1800000,"default":300000,"description":"Timeout in milliseconds; defaults to five minutes."}}}"""

    let private testSchema =
        """{"type":"object","additionalProperties":false,"properties":{"target":{"type":"string","description":"Workspace-relative .NET project or solution file."},"configuration":{"type":"string","minLength":1,"maxLength":64,"pattern":"^[A-Za-z0-9_.-]+$","default":"Release","description":"Safe configuration name; defaults to Release."},"filter":{"type":"string","minLength":1,"maxLength":512,"description":"One controlled dotnet test filter value."},"noBuild":{"type":"boolean","default":false,"description":"Skip build; defaults to false."},"timeoutMs":{"type":"integer","minimum":100,"maximum":1800000,"default":300000,"description":"Timeout in milliseconds; defaults to five minutes."}}}"""

    let private detailsSchema =
        """{"type":"object","additionalProperties":false,"required":["runId","kind"],"properties":{"runId":{"type":"string","minLength":1},"kind":{"type":"string","enum":["errors","warnings","failed-tests","output","stdout","stderr"]},"offset":{"type":"integer","minimum":0,"default":0},"limit":{"type":"integer","minimum":1,"maximum":128,"default":32}}}"""

    let private runSchema =
        """{"type":"object","additionalProperties":false,"required":["file"],"properties":{"file":{"type":"string","description":"Workspace-relative .cs or .fsx file."},"args":{"type":"array","maxItems":32,"items":{"type":"string","maxLength":1024},"description":"Program arguments."},"stdin":{"type":"string","maxLength":65536,"description":"UTF-8 text written to standard input, then closed; empty when omitted."},"noCache":{"type":"boolean","default":false,"description":"C# only: force a rebuild."},"timeoutMs":{"type":"integer","minimum":100,"maximum":1800000,"default":180000}}}"""

    let boundedMessage (message: string) =
        let value = if isNull message then "operation failed" else message
        if value.Length <= Budgets.Defaults.MessageMaxLength then value else value.Substring(0, Budgets.Defaults.MessageMaxLength)

    let private node (value: 'T) : JsonNode = JsonValue.Create<'T>(value)
    let private optional (value: 'T option) : JsonNode = value |> Option.map node |> Option.toObj
    let private strings (values: string list) : JsonNode = JsonArray(values |> List.map node |> Array.ofList)
    let private payload (fields: (string * JsonNode) list) = JsonObject(fields |> List.map KeyValuePair)

    let private statusText status =
        match status with
        | VerificationStatus.Succeeded -> "succeeded"
        | VerificationStatus.Failed -> "failed"
        | VerificationStatus.TimedOut -> "timeout"
        | VerificationStatus.Cancelled -> "cancelled"
        | VerificationStatus.InfrastructureFailure -> "infrastructure-failure"

    let private errorCode error =
        match error with
        | InvalidInput _ -> "INVALID_INPUT"
        | UnauthorizedPath _ -> "UNAUTHORIZED_PATH"
        | UnknownRunId _ -> "UNKNOWN_RUN_ID"
        | InvalidPagination _ -> "INVALID_PAGINATION"
        | UnsupportedDetailKind _ -> "UNSUPPORTED_DETAIL_KIND"
        | UnavailableTestDetail _ -> "TEST_DETAIL_UNAVAILABLE"
        | MissingArtifact _ -> "MISSING_ARTIFACT"
        | ProcessStartFailure _ -> "PROCESS_START_FAILURE"
        | ArtifactQuotaExceeded _ -> "ARTIFACT_QUOTA_EXCEEDED"
        | ArtifactFailure _ -> "ARTIFACT_FAILURE"
        | InternalFailure _ -> "INTERNAL_FAILURE"
        | QueueTimeout _ -> "RUN_QUEUE_TIMEOUT"

    let private errorPayload code message =
        payload [ "ok", node false; "error", payload [ "code", node code; "message", node (boundedMessage message) ] ]

    let private wireSize (result: CallToolResult) =
        JsonSerializer.SerializeToUtf8Bytes(result, McpJsonUtilities.DefaultOptions).Length

    // structuredContent is repeated as text, so the item budgets alone do not bound the serialized result.
    let rec private fit isError (content: JsonObject) =
        let result = McpAdapter.result isError content

        if wireSize result <= Budgets.Defaults.TotalToolResultSize then
            result
        else
            let trimmable =
                [ "errors"; "warnings"; "failedTests"; "items" ]
                |> List.tryFind (fun name ->
                    match content[name] with
                    | :? JsonArray as values -> values.Count > 0
                    | _ -> false)

            match trimmable with
            | Some name ->
                let values = content[name].AsArray()
                values.RemoveAt(values.Count - 1)

                if name = "items" then
                    content["limit"] <- node values.Count
                    content["hasMore"] <- node true

                fit isError content
            | None ->
                let output =
                    [ "stdout"; "stderr" ]
                    |> List.tryFind (fun name -> not (isNull content[name]) && content[name].GetValue<string>().Length > 0)
                match output with
                | Some name ->
                    let text = content[name].GetValue<string>()
                    let setPrefix length =
                        let length =
                            if length > 0 && Char.IsHighSurrogate text[length - 1] then length - 1 else length
                        content[name] <- node (text.Substring(0, length))

                    setPrefix 0
                    if wireSize (McpAdapter.result isError content) <= Budgets.Defaults.TotalToolResultSize then
                        let mutable low = 0
                        let mutable high = text.Length
                        while low < high do
                            let middle = low + (high - low + 1) / 2
                            setPrefix middle
                            if wireSize (McpAdapter.result isError content) <= Budgets.Defaults.TotalToolResultSize then
                                low <- middle
                            else
                                high <- middle - 1
                        setPrefix low
                    fit isError content
                | None ->
                    McpAdapter.result true (errorPayload "RESULT_BUDGET_EXCEEDED" "verification result exceeded the serialized tool-result budget")

    let private failure error =
        fit true (errorPayload (errorCode error) (VerificationError.message error))

    let private respond success verification =
        match verification with
        | Ok value -> fit false (success value)
        | Error error -> failure error

    let private buildResult (result: CompactBuildResult) =
        payload
            [ "ok", node true
              "runId", node result.RunId
              "operation", node "build"
              "status", node (statusText result.Status)
              "exitCode", optional result.ExitCode
              "durationMs", node result.DurationMs
              "errorCount", node result.ErrorCount
              "warningCount", node result.WarningCount
              "errors", strings result.Errors
              "warnings", strings result.Warnings
              "detailsAvailable", node result.DetailsAvailable ]

    let private testResult (result: CompactTestResult) =
        let counts (value: TestCounts) : JsonNode =
            payload
                [ "total", node value.Total
                  "passed", node value.Passed
                  "failed", node value.Failed
                  "skipped", node value.Skipped ]

        payload
            [ "ok", node true
              "runId", node result.RunId
              "operation", node "test"
              "status", node (statusText result.Status)
              "exitCode", optional result.ExitCode
              "durationMs", node result.DurationMs
              "counts", result.Counts |> Option.map counts |> Option.toObj
              "failedTests", strings result.FailedTests
              "detailsAvailable", node result.DetailsAvailable
              "trxAvailable", node result.TrxAvailable
              "trxUnavailableReason", optional (result.TrxUnavailableReason |> Option.map boundedMessage) ]

    let private runResult (result: CompactRunResult) =
        let summary = result.Summary
        payload
            [ "ok", node true
              "runId", node summary.RunId
              "operation", node "run"
              "status", node (statusText summary.Status)
              "exitCode", optional summary.ExitCode
              "durationMs", node summary.DurationMs
              "stdout", node result.Stdout
              "stderr", node result.Stderr
              "stdoutBytes", node result.StdoutBytes
              "stderrBytes", node result.StderrBytes
              "stdin", node (match result.Stdin with
                             | StdinOutcome.None -> "none"
                             | StdinOutcome.Written -> "written"
                             | StdinOutcome.ClosedEarly -> "closedEarly"
                             | StdinOutcome.Failed -> "failed"
                             | StdinOutcome.Timeout -> "timeout")
              "errorCount", node summary.ErrorCount
              "warningCount", node summary.WarningCount
              "errors", strings summary.Errors
              "warnings", strings summary.Warnings
              "detailsAvailable", node summary.DetailsAvailable ]

    let private detailsResult (page: DetailPage) =
        let content =
            payload
                [ "ok", node true
                  "runId", node page.RunId
                  "kind", node (DetailKind.name page.Kind)
                  "offset", node page.Offset
                  "limit", node page.Limit
                  "total", node page.Total
                  "items", strings (page.Items |> List.map boundedMessage)
                  "hasMore", node page.HasMore ]
        match page.Stream with
        | Some stream ->
            content["stream"] <- payload [ "observedBytes", node stream.ObservedBytes
                                           "retainedBytes", node stream.RetainedBytes
                                           "quotaTruncated", node stream.QuotaTruncated
                                           "drainIncomplete", node stream.DrainIncomplete ]
        | None -> ()
        content

    // The SDK would report a thrown exception without the structured error contract; cancellation propagates.
    let private guarded (work: unit -> Task<CallToolResult>) : Task<CallToolResult> =
        task {
            try
                return! work ()
            with error when not (error :? OperationCanceledException) ->
                eprintfn "dotnet operation failed: %s" (boundedMessage error.Message)
                return failure (InternalFailure "dotnet operation failed")
        }

    let private timeout (milliseconds: int option) =
        milliseconds |> Option.map (float >> TimeSpan.FromMilliseconds)

    let tools (service: DotnetService) =
        [ McpAdapter.tool<BuildArguments>
              "build"
              "Run the capability-controlled dotnet build and return a bounded semantic result."
              buildSchema
              (fun arguments cancellationToken ->
                  guarded (fun () ->
                      task {
                          match arguments with
                          | Error message -> return failure (InvalidInput message)
                          | Ok arguments ->
                              let options: BuildOptions =
                                  { Target = arguments.Target
                                    Configuration = arguments.Configuration
                                    NoRestore = arguments.NoRestore
                                    Timeout = timeout arguments.TimeoutMs }

                              let! verification = service.VerifyBuild(options, cancellationToken = cancellationToken)
                              return respond buildResult verification
                      }))
          McpAdapter.tool<TestArguments>
              "test"
              "Run the capability-controlled dotnet test and return bounded counts and failures."
              testSchema
              (fun arguments cancellationToken ->
                  guarded (fun () ->
                      task {
                          match arguments with
                          | Error message -> return failure (InvalidInput message)
                          | Ok arguments ->
                              let options: TestOptions =
                                  { Target = arguments.Target
                                    Configuration = arguments.Configuration
                                    Filter = arguments.Filter
                                    NoBuild = arguments.NoBuild
                                    Timeout = timeout arguments.TimeoutMs }

                              let! verification = service.VerifyTest(options, cancellationToken = cancellationToken)
                              return respond testResult verification
                      }))
          McpAdapter.tool<RunArguments>
              "run"
              "Run a workspace .cs file or .fsx script with a deadline and stdin outcome."
              runSchema
              (fun arguments cancellationToken ->
                  guarded (fun () ->
                      task {
                          match arguments with
                          | Error message -> return failure (InvalidInput message)
                          | Ok arguments when isNull arguments.File -> return failure (InvalidInput "file is required")
                          | Ok arguments ->
                              let options: RunOptions =
                                  { File = arguments.File
                                    Args = arguments.Args |> Option.defaultValue []
                                    Stdin = arguments.Stdin |> Option.defaultValue ""
                                    NoCache = arguments.NoCache |> Option.defaultValue false
                                    Timeout = timeout arguments.TimeoutMs }
                              let! verification = service.VerifyRun(options, cancellationToken = cancellationToken)
                              return respond runResult verification
                      }))
          McpAdapter.tool<DetailsArguments>
              "details"
              "Read one bounded page of retained evidence or base64 stdout/stderr bytes by opaque run ID."
              detailsSchema
              (fun arguments _ ->
                  guarded (fun () ->
                      task {
                          match arguments with
                          | Error message -> return failure (InvalidInput message)
                          | Ok arguments when isNull arguments.RunId -> return failure (InvalidInput "runId is required")
                          | Ok arguments ->
                              match DetailKind.tryParse arguments.Kind with
                              | None -> return failure (InvalidInput "kind must be one of: errors, warnings, failed-tests, output, stdout, stderr")
                              | Some kind ->
                                  let! page =
                                      service.Details
                                          { RunId = arguments.RunId
                                            Kind = kind
                                            Offset = arguments.Offset |> Option.defaultValue 0
                                            Limit = arguments.Limit }

                                  return respond detailsResult page
                      })) ]

module Program =
    [<EntryPoint>]
    let main args =
        let startupFailure message =
            Console.Error.WriteLine($"dotnet MCP startup failed: {message}")
            1

        let startService injectedHost artifactRoot =
            match AuthorizedInvocation.validateInjectedHost Environment.CurrentDirectory injectedHost with
            | Error error -> startupFailure (VerificationError.message error)
            | Ok validatedHost ->
                try
                    use service =
                        new DotnetService(Environment.CurrentDirectory, dotnetHost = validatedHost, artifactRoot = artifactRoot)

                    // Standalone entry bridge: the only synchronous wait in the dotnet MCP flow.
                    McpAdapter.runStdio "mcp-store-dotnet" "1" None (McpHost.tools service)
                    |> Async.AwaitTask
                    |> Async.RunSynchronously
                    0
                with error ->
                    startupFailure (
                        if isNull error.Message then "dotnet MCP host could not start" else McpHost.boundedMessage error.Message
                    )

        match args with
        | [| "--dotnet-host"; injectedHost; "--artifact-root"; artifactRoot |] -> startService injectedHost artifactRoot
        | _ -> startupFailure "the dotnet MCP requires --dotnet-host <absolute-path> and --artifact-root <absolute-path>"
