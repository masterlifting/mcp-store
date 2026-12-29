namespace Mcp.Dotnet

open System
open System.Collections.Generic
open System.IO
open System.Text.Json

[<RequireQualifiedAccess>]
type SarifFailure =
    | Missing
    | Oversized
    | Malformed

type SarifReport = { Findings: AnalysisFinding list; ExecutionSuccessful: bool }

module Sarif =
    let private property (name: string) (element: JsonElement) : JsonElement option =
        match element.TryGetProperty name with
        | true, value -> Some value
        | false, _ -> None

    let private first (element: JsonElement) = element.EnumerateArray() |> Seq.tryHead

    let private text (element: JsonElement) =
        let value = element.GetString()
        if isNull value then raise (FormatException()) else value

    let private file (root: string) (uri: string) =
        try
            let decoded = Uri.UnescapeDataString uri
            let mutable absolute = Unchecked.defaultof<Uri>
            if
                String.IsNullOrWhiteSpace decoded
                || Uri.TryCreate(uri, UriKind.Absolute, &absolute)
                || Uri.TryCreate(decoded, UriKind.Absolute, &absolute)
                || Path.IsPathRooted decoded
            then
                None
            else
                let full = Path.GetFullPath(decoded, root)
                let relative = Path.GetRelativePath(root, full)
                if
                    Path.IsPathRooted relative
                    || relative = ".."
                    || relative.StartsWith(".." + string Path.DirectorySeparatorChar, StringComparison.Ordinal)
                then
                    None
                else
                    Some(PathAuthorization.relativePath root full)
        with
        | :? ArgumentException
        | :? NotSupportedException
        | :? PathTooLongException
        | :? UriFormatException -> None

    let private finding root project (entry: JsonElement) =
        let message = entry.GetProperty("message").GetProperty("text") |> text
        let truncated = message.Length > Budgets.MaxFindingMessageLength
        let physical =
            property "locations" entry |> Option.bind first |> Option.bind (property "physicalLocation")
        let region = physical |> Option.bind (property "region")
        let number name =
            region |> Option.bind (property name) |> Option.map (fun value -> value.GetInt32())
        let startLine = number "startLine"
        let startColumn = number "startColumn"
        let severity =
            match property "level" entry |> Option.map text with
            | Some "warning" -> WarningDiagnostic
            | Some "error" -> ErrorDiagnostic
            | _ -> UnclassifiedDiagnostic
        {
            Checker = FindingChecker.Analyzers
            Severity = severity
            Code = Some(entry.GetProperty("ruleId") |> text)
            Project = project
            TargetFramework = None
            File =
                physical
                |> Option.bind (property "artifactLocation")
                |> Option.bind (property "uri")
                |> Option.map text
                |> Option.bind (file root)
            StartLine = startLine
            StartColumn = startColumn
            EndLine = number "endLine" |> Option.orElseWith (fun () -> startLine)
            EndColumn = number "endColumn" |> Option.orElseWith (fun () -> startColumn)
            Message =
                if truncated then
                    message.Substring(0, Budgets.MaxFindingMessageLength)
                else
                    message
            MessageTruncated = truncated
        }

    let read (root: string) (project: string option) (path: string) : Result<SarifReport, SarifFailure> =
        try
            use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
            let buffer = Array.zeroCreate<byte>(int Format.maxReportBytes + 1)
            let mutable count = 0
            let mutable reading = true
            while reading && count < buffer.Length do
                let read = stream.Read(buffer, count, buffer.Length - count)
                if read = 0 then reading <- false else count <- count + read
            if int64 count > Format.maxReportBytes then
                Error SarifFailure.Oversized
            else
                use document = JsonDocument.Parse(ReadOnlyMemory<byte>(buffer, 0, count))
                let rootElement = document.RootElement
                if (rootElement.GetProperty("version") |> text) <> "2.1.0" then
                    raise (FormatException())
                let runs = rootElement.GetProperty("runs").EnumerateArray() |> Seq.toList
                if runs.IsEmpty then
                    raise (FormatException())
                for run in runs do
                    run.GetProperty("tool").GetProperty("driver").GetProperty("name") |> text |> ignore
                    for name in [ "results"; "invocations" ] do
                        match property name run with
                        | Some value when value.ValueKind <> JsonValueKind.Array -> raise (FormatException())
                        | _ -> ()
                let successful =
                    [
                        for run in runs do
                            match property "invocations" run with
                            | Some invocations ->
                                for invocation in invocations.EnumerateArray() do
                                    yield
                                        property "executionSuccessful" invocation
                                        |> Option.map (fun value -> value.GetBoolean())
                                        |> Option.defaultValue true
                            | None -> ()
                    ]
                    |> List.forall id
                let findings = [
                    for run in runs do
                        match property "results" run with
                        | Some results ->
                            for entry in results.EnumerateArray() do
                                yield finding root project entry
                        | None -> ()
                ]
                Ok { Findings = findings; ExecutionSuccessful = successful }
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> Error SarifFailure.Missing
        | :? JsonException
        | :? InvalidOperationException
        | :? KeyNotFoundException
        | :? FormatException
        | :? IOException
        | :? UnauthorizedAccessException -> Error SarifFailure.Malformed
