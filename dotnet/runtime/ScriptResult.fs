namespace Mcp.Dotnet

open System
open System.IO
open System.Text.Json
open System.Text.RegularExpressions
open System.Collections.Generic

module ScriptResult =
    let private reasons =
        Map.ofList [
            "invalid-input", "script input is invalid"
            "outside-workspace", "script source is outside the workspace"
            "missing-file", "script source is missing"
            "invalid-file", "script source is not a checkable file"
            "reparse-point", "script source or ancestor is a reparse point"
            "source-limit", "script source limit exceeded"
            "graph-limit", "script dependency graph limit exceeded"
            "load-cycle", "script dependency cycle detected"
            "repeated-load", "script file is evaluated in more than one submission"
            "unsupported-load", "script load directive is unsupported"
            "reference-directive", "script reference directive is unsupported"
            "include-directive", "script include directive is unsupported"
            "unsupported-directive", "script directive is unsupported"
            "editing-conditional", "script editing conditional is unsupported"
            "sdk-reference", "script SDK reference is unavailable"
            "invalid-options", "script compiler options are invalid"
            "diagnostic-limit", "script diagnostic limit exceeded"
            "module-name-conflict", "script module names conflict"
            "io-error", "script source could not be read"
        ]

    let private invalid () = invalidOp "invalid script result"
    let private require condition =
        if not condition then
            invalid ()
    let private fields names (element: JsonElement) =
        require (element.ValueKind = JsonValueKind.Object)
        let actual = element.EnumerateObject() |> Seq.map (fun property -> property.Name) |> Seq.toList
        require (actual.Length = List.length names && Set.ofList actual = Set.ofList names)
    let private text (element: JsonElement) =
        require (element.ValueKind = JsonValueKind.String)
        element.GetString()
    let private optionalText (element: JsonElement) = if element.ValueKind = JsonValueKind.Null then None else Some(text element)
    let private number (element: JsonElement) =
        require (element.ValueKind = JsonValueKind.Number)
        element.GetInt32()
    let private boolean (element: JsonElement) =
        require (element.ValueKind = JsonValueKind.True || element.ValueKind = JsonValueKind.False)
        element.GetBoolean()
    let private array (element: JsonElement) =
        require (element.ValueKind = JsonValueKind.Array)
        element.EnumerateArray() |> Seq.toList
    let private empty reason = {
        Verdict = AnalysisVerdict.Inconclusive reason
        ErrorCount = 0
        WarningCount = 0
        ObservedFindings = 0
        Findings = []
        Coverage = { Observed = 0; Skipped = 0; Unknown = 0; Entries = [] }
    }

    let analyze (workspaceRoot: string) (target: string) (resultPath: string) (exitCode: int) : AnalysisEvidence =
        try
            let info = FileInfo resultPath
            require (info.Exists && info.Length <= 16L * 1024L * 1024L)
            use document = JsonDocument.Parse(File.ReadAllBytes resultPath)
            let root = document.RootElement
            fields [ "version"; "target"; "outcome"; "reason"; "closure"; "diagnostics" ] root
            require (number (root.GetProperty "version") = 1)
            let comparison =
                if OperatingSystem.IsWindows() then
                    StringComparison.OrdinalIgnoreCase
                else
                    StringComparison.Ordinal
            let comparer =
                if OperatingSystem.IsWindows() then
                    StringComparer.OrdinalIgnoreCase
                else
                    StringComparer.Ordinal
            let targetRelative = PathAuthorization.relativePath workspaceRoot target
            let equal (a: string) (b: string) = String.Equals(a, b, comparison)
            let validPath (value: string) =
                not (String.IsNullOrWhiteSpace value)
                && not (value.Contains '\\')
                && equal value (PathAuthorization.relativePath workspaceRoot value)
                && PathAuthorization.validateWorkspaceFile workspaceRoot value
            require (equal (text (root.GetProperty "target")) targetRelative)
            let closure = root.GetProperty "closure" |> array |> List.map text
            let diagnostics = root.GetProperty "diagnostics" |> array
            require (diagnostics.Length <= 4096)
            let outcome = text (root.GetProperty "outcome")
            let reason = optionalText (root.GetProperty "reason")
            if outcome = "inconclusive" then
                require (exitCode = 3 && closure.IsEmpty && diagnostics.IsEmpty && reason.IsSome)
                let message =
                    let prefix = "repeated-load:"
                    if reason.Value.StartsWith(prefix, StringComparison.Ordinal) then
                        let file = reason.Value.Substring(prefix.Length)
                        require (validPath file && not (file |> Seq.exists Char.IsControl))
                        reasons.["repeated-load"] + ": " + file
                    else
                        require (reason.Value <> "repeated-load")
                        reasons |> Map.tryFind reason.Value |> Option.defaultWith invalid
                let coverage = {
                    Project = targetRelative
                    TargetFramework = None
                    State = CoverageState.Unknown
                }
                {
                    empty message with
                        Coverage = { Observed = 0; Skipped = 0; Unknown = 1; Entries = [ coverage ] }
                }
            else
                require (outcome = "checked" && reason.IsNone && not closure.IsEmpty)
                let paths = HashSet<string>(comparer)
                for file in closure do
                    require (validPath file && paths.Add file)
                require (equal (List.last closure) targetRelative)
                let findings =
                    diagnostics
                    |> List.map (fun item ->
                        fields [ "severity"; "code"; "file"; "range"; "message"; "messageTruncated" ] item
                        let severity =
                            match text (item.GetProperty "severity") with
                            | "error" -> ErrorDiagnostic
                            | "warning" -> WarningDiagnostic
                            | _ -> invalid ()
                        let code = text (item.GetProperty "code")
                        require (Regex.IsMatch(code, @"\AFS[0-9]{4,}\z"))
                        let file = optionalText (item.GetProperty "file")
                        file |> Option.iter (fun value -> require (paths.Contains value))
                        let range = item.GetProperty "range"
                        require ((range.ValueKind = JsonValueKind.Null) = file.IsNone)
                        let coordinates =
                            if file.IsNone then
                                None
                            else
                                fields [ "startLine"; "startColumn"; "endLine"; "endColumn" ] range
                                let values =
                                    [ "startLine"; "startColumn"; "endLine"; "endColumn" ]
                                    |> List.map (fun name -> number (range.GetProperty name))
                                require (values |> List.forall (fun value -> value > 0))
                                Some values
                        let coordinate index = coordinates |> Option.map (fun values -> values.[index])
                        let message = text (item.GetProperty "message")
                        let truncated = boolean (item.GetProperty "messageTruncated")
                        require (message.Length <= 4096 && (message.Length = 4096 || not truncated))
                        {
                            Checker = FindingChecker.Compiler
                            Severity = severity
                            Code = Some code
                            Project = Some targetRelative
                            TargetFramework = None
                            File = file
                            StartLine = coordinate 0
                            StartColumn = coordinate 1
                            EndLine = coordinate 2
                            EndColumn = coordinate 3
                            Message = message
                            MessageTruncated = truncated
                        })
                let errors = findings |> List.filter (fun item -> item.Severity = ErrorDiagnostic) |> List.length
                require ((exitCode = 0 && errors = 0) || (exitCode = 1 && errors > 0))
                let entries =
                    targetRelative :: (closure |> List.filter (fun value -> not (equal value targetRelative)))
                    |> List.map (fun value -> { Project = value; TargetFramework = None; State = CoverageState.Observed })
                {
                    Verdict = if findings.IsEmpty then AnalysisVerdict.Clean else AnalysisVerdict.Findings
                    ErrorCount = errors
                    WarningCount = findings.Length - errors
                    ObservedFindings = findings.Length
                    Findings = findings
                    Coverage = { Observed = entries.Length; Skipped = 0; Unknown = 0; Entries = entries }
                }
        with _ ->
            empty "script worker did not produce a valid result"
