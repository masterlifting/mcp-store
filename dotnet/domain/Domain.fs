namespace Mcp.Dotnet

open System
open System.Threading.Tasks

[<RequireQualifiedAccess>]
type VerificationOperation =
    | Build
    | Test
    | Run
    | Analyze

[<RequireQualifiedAccess>]
type VerificationStatus =
    | Succeeded
    | Failed
    | TimedOut
    | Cancelled
    | InfrastructureFailure

[<RequireQualifiedAccess>]
type ProcessStatus =
    | Completed of exitCode: int
    | TimedOut
    | Cancelled

[<RequireQualifiedAccess>]
type StdinOutcome =
    | None
    | Written
    | ClosedEarly
    | Failed
    | Timeout

type VerificationError =
    | InvalidInput of string
    | UnauthorizedPath of string
    | UnknownRunId of string
    | InvalidPagination of string
    | UnsupportedDetailKind of string
    | UnavailableTestDetail of string
    | MissingArtifact of string
    | ProcessStartFailure of string
    | ArtifactQuotaExceeded of string
    | ArtifactFailure of string
    | InternalFailure of string
    | QueueTimeout of string

type RunId = private RunId of string

[<RequireQualifiedAccess>]
module RunId =
    let value (RunId value) = value
    let internal create value = RunId value

type DiagnosticSeverity =
    | ErrorDiagnostic
    | WarningDiagnostic

type Diagnostic =
    { Severity: DiagnosticSeverity
      Code: string option
      File: string option
      Line: int option
      Column: int option
      Message: string }

[<RequireQualifiedAccess>]
type FindingChecker = Compiler | Build | Format

type AnalysisFinding =
    { Checker: FindingChecker
      Severity: DiagnosticSeverity
      Code: string option
      Project: string option
      TargetFramework: string option
      File: string option
      StartLine: int option
      StartColumn: int option
      EndLine: int option
      EndColumn: int option
      Message: string
      MessageTruncated: bool }

[<RequireQualifiedAccess>]
type CoverageState = Observed | Skipped | Unknown

type ProjectCoverage =
    { Project: string
      TargetFramework: string option
      State: CoverageState }

type AnalysisCoverage =
    { Observed: int
      Skipped: int
      Unknown: int
      Entries: ProjectCoverage list }

type AnalysisVerdict = Clean | Findings | Inconclusive of reason: string

type AnalysisEvidence =
    { Verdict: AnalysisVerdict
      ErrorCount: int
      WarningCount: int
      ObservedFindings: int
      Findings: AnalysisFinding list
      Coverage: AnalysisCoverage }

[<RequireQualifiedAccess>]
type AnalysisEntry = Coverage of ProjectCoverage | Finding of AnalysisFinding

type TestOutcome =
    | Passed
    | Failed
    | Skipped
    | Inconclusive

type TestCase =
    { Name: string
      Outcome: TestOutcome
      Message: string option }

type TestCounts =
    { Total: int
      Passed: int
      Failed: int
      Skipped: int }

type BuildOptions =
    { Target: string option
      Configuration: string option
      NoRestore: bool option
      Timeout: TimeSpan option }

type AnalyzeOptions =
    { Target: string option
      Configuration: string option
      NoRestore: bool option
      Checks: string list option
      Baseline: string option
      Timeout: TimeSpan option }

type AnalyzerBaseline =
    { Id: string
      Version: int }

[<RequireQualifiedAccess>]
module AnalyzerBaseline =
    [<Literal>]
    let Version = 1

    let selected candidate =
        if candidate = Some "csharp" then Some { Id = "csharp"; Version = Version } else None

type TestOptions =
    { Target: string option
      Configuration: string option
      Filter: string option
      NoBuild: bool option
      Timeout: TimeSpan option }

type RunOptions =
    { File: string
      Args: string list
      Stdin: string
      Environment: Map<string, string>
      NoCache: bool
      Timeout: TimeSpan option }

type DotnetBudgets =
    { InitialErrors: int
      InitialWarnings: int
      InitialFailedTests: int
      DetailsPageSize: int
      DetailsMaxPageSize: int
      MessageMaxLength: int
      TotalToolResultSize: int
      DefaultTimeout: TimeSpan
      MinimumTimeout: TimeSpan
      MaximumTimeout: TimeSpan }

type ArtifactQuotas =
    { MaxStdoutBytes: int64
      MaxStderrBytes: int64
      MaxBinlogBytes: int64
      MaxTrxBytes: int64
      MaxRunBytes: int64
      MaxAggregateBytes: int64 }

type CompactBuildResult =
    { RunId: string
      Status: VerificationStatus
      ExitCode: int option
      DurationMs: int64
      ErrorCount: int
      WarningCount: int
      Errors: string list
      Warnings: string list
      DetailsAvailable: bool }

type CompactRunResult =
    { Summary: CompactBuildResult
      Stdout: string
      Stderr: string
      StdoutBytes: int64
      StderrBytes: int64
      StdoutTruncated: bool
      StderrTruncated: bool
      Stdin: StdinOutcome }

type CompactTestResult =
    { RunId: string
      Status: VerificationStatus
      ExitCode: int option
      DurationMs: int64
      Counts: TestCounts option
      FailedTests: string list
      DetailsAvailable: bool
      TrxAvailable: bool
      TrxUnavailableReason: string option }

type CompactAnalyzeResult =
    { RunId: string option
      Baseline: AnalyzerBaseline option
      Status: VerificationStatus
      ExitCode: int option
      DurationMs: int64
      Verdict: AnalysisVerdict
      ErrorCount: int
      WarningCount: int
      ObservedFindings: int
      RetainedFindings: int
      Coverage: AnalysisCoverage
      Findings: AnalysisFinding list
      DetailsAvailable: bool }

[<RequireQualifiedAccess>]
type DetailKind =
    | Errors
    | Warnings
    | FailedTests
    | Output
    | Stdout
    | Stderr
    | Analysis

[<RequireQualifiedAccess>]
module DetailKind =
    let all =
        [ DetailKind.Errors
          DetailKind.Warnings
          DetailKind.FailedTests
          DetailKind.Output
          DetailKind.Stdout
          DetailKind.Stderr
          DetailKind.Analysis ]

    let name kind =
        match kind with
        | DetailKind.Errors -> "errors"
        | DetailKind.Warnings -> "warnings"
        | DetailKind.FailedTests -> "failed-tests"
        | DetailKind.Output -> "output"
        | DetailKind.Stdout -> "stdout"
        | DetailKind.Stderr -> "stderr"
        | DetailKind.Analysis -> "analysis"

    let tryParse value = all |> List.tryFind (fun kind -> name kind = value)

type DetailRequest =
    { RunId: string
      Kind: DetailKind
      Offset: int
      Limit: int option }

type StreamDetail =
    { ObservedBytes: int64
      RetainedBytes: int64
      QuotaTruncated: bool
      DrainIncomplete: bool }

type DetailPage =
    { RunId: string
      Kind: DetailKind
      Offset: int
      Limit: int
      Total: int
      Items: string list
      HasMore: bool
      Stream: StreamDetail option
      Analysis: AnalysisEntry list option }

type CapturedProcess =
    { Status: ProcessStatus
      Duration: TimeSpan
      StdoutPath: string
      StderrPath: string
      StdoutBytes: int64
      StderrBytes: int64
      StdoutEnded: bool
      StderrEnded: bool
      Stdin: StdinOutcome }

type TrxEvidence =
    | Parsed of TestCase list
    | Unavailable of string

type TestEvidence =
    { Counts: TestCounts option
      Trx: TrxEvidence }

type RetainedEvidence =
    { Operation: VerificationOperation
      Process: CapturedProcess
      Diagnostics: Diagnostic list
      Tests: TestEvidence option
      Analysis: AnalysisEvidence option
      MetadataPath: string
      ParsedEvidencePath: string }

module VerificationError =
    let message error =
        match error with
        | InvalidInput text -> text
        | UnauthorizedPath text -> text
        | UnknownRunId text -> text
        | InvalidPagination text -> text
        | UnsupportedDetailKind text -> text
        | UnavailableTestDetail text -> text
        | MissingArtifact text -> text
        | ProcessStartFailure text -> text
        | ArtifactQuotaExceeded text -> text
        | ArtifactFailure text -> text
        | InternalFailure text -> text
        | QueueTimeout text -> text

module VerificationStatus =
    let ofProcessStatus status =
        match status with
        | ProcessStatus.Completed 0 -> VerificationStatus.Succeeded
        | ProcessStatus.Completed _ -> VerificationStatus.Failed
        | ProcessStatus.TimedOut -> VerificationStatus.TimedOut
        | ProcessStatus.Cancelled -> VerificationStatus.Cancelled

    let ofExecution operation (execution: CapturedProcess) =
        match operation, execution.Status, execution.Stdin with
        | VerificationOperation.Run, ProcessStatus.Completed _, (StdinOutcome.ClosedEarly | StdinOutcome.Failed) ->
            VerificationStatus.Failed
        | _ -> ofProcessStatus execution.Status

module TestCounts =
    let empty =
        { Total = 0
          Passed = 0
          Failed = 0
          Skipped = 0 }

// Shared by the runtime validator and the published tools/list schema so the two
// representations cannot drift.
[<RequireQualifiedAccess>]
module ConfigurationName =
    [<Literal>]
    let MaxLength = 64

    [<Literal>]
    let Default = "Release"

    [<Literal>]
    let Pattern = "^[A-Za-z0-9_.-]+$"

    let private isAllowedCharacter (character: char) =
        (character >= 'A' && character <= 'Z')
        || (character >= 'a' && character <= 'z')
        || (character >= '0' && character <= '9')
        || character = '_'
        || character = '-'
        || character = '.'

    let isValid (value: string) =
        not (String.IsNullOrWhiteSpace value)
        && value.Length <= MaxLength
        && value |> Seq.forall isAllowedCharacter

    let validate (candidate: string option) : Result<string, VerificationError> =
        match candidate with
        | None -> Ok Default
        | Some value when String.IsNullOrWhiteSpace value -> Error(InvalidInput "configuration must be non-empty")
        | Some value when value.Length > MaxLength -> Error(InvalidInput "configuration is too long")
        | Some value when not (value |> Seq.forall isAllowedCharacter) ->
            Error(InvalidInput "configuration contains unsupported characters")
        | Some value -> Ok value

[<RequireQualifiedAccess>]
module TestFilter =
    [<Literal>]
    let MaxLength = 512

    let validate (candidate: string option) : Result<string option, VerificationError> =
        match candidate with
        | None -> Ok None
        | Some value when String.IsNullOrWhiteSpace value ->
            Error(InvalidInput "filter must be non-empty when supplied")
        | Some value when value.Length > MaxLength || value.IndexOf('\u0000') >= 0 ->
            Error(InvalidInput "filter is invalid or too long")
        | Some value -> Ok(Some value)

type internal ResultBuilder() =
    member _.Bind(value, continuation) = Result.bind continuation value
    member _.Return(value) = Ok value
    member _.ReturnFrom(value: Result<'a, 'b>) = value
    member _.Zero() = Ok()
    member _.Combine(first, second) = Result.bind (fun () -> second) first
    member _.Delay(generator: unit -> Result<'a, 'b>) = generator ()

[<AutoOpen>]
module internal ResultWorkflow =
    let result = ResultBuilder()

[<RequireQualifiedAccess>]
module internal TaskAwait =
    // Async.AwaitTask reports a faulted task as AggregateException; surface its
    // single operational cause so focused catches can classify it. Multi-fault
    // aggregates and cancellation observables are re-raised unchanged.
    let operational (work: Task<'T>) : Async<'T> =
        async {
            try
                return! Async.AwaitTask work
            with
            | :? AggregateException as aggregate when aggregate.InnerExceptions.Count = 1 ->
                return raise aggregate.InnerExceptions.[0]
            | error -> return raise error
        }

    let complete (work: Task) : Async<unit> =
        async {
            try
                do! Async.AwaitTask work
            with
            | :? AggregateException as aggregate when aggregate.InnerExceptions.Count = 1 ->
                return raise aggregate.InnerExceptions.[0]
            | error -> return raise error
        }
