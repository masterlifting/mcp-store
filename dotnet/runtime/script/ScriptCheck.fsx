// role: entrypoint/command
// JSON v1: version, target, outcome, reason, closure, diagnostics; diagnostic fields are severity, code, file, range, message, messageTruncated.
// Inconclusive reasons: invalid-input, outside-workspace, missing-file, invalid-file, reparse-point, source-limit, graph-limit,
// load-cycle, repeated-load, unsupported-load, reference-directive, include-directive, unsupported-directive, editing-conditional,
// sdk-reference, invalid-options, diagnostic-limit, module-name-conflict, io-error; checked results have null reason.
// repeated-load:<workspace-relative path> names a file F# Interactive would evaluate in more than one submission, using forward slashes.
// Each target #load directive forms one submission with all its path arguments; load reusable scripts sharing a dependency in one directive.
// Bounds: 128 files, depth 32, 256 load edges, 1 MiB per file, 4 MiB total, 4096 diagnostics, 4096 message characters,
// 16 MiB serialized result; a larger checked result becomes inconclusive diagnostic-limit.
// Exit codes: 0 checked without errors, 1 checked with errors, 3 inconclusive, 2 if no result can be written.

open System
open System.IO
open System.Collections.Generic
open System.Text.Json
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Syntax
open FSharp.Compiler.SyntaxTrivia
open FSharp.Compiler.Text

let maxFiles = 128
let maxDepth = 32
let maxEdges = 256
let maxFileBytes = 1024L * 1024L
let maxTotalBytes = 4L * 1024L * 1024L
let maxDiagnostics = 4096
let maxMessage = 4096
let maxResultBytes = 16 * 1024 * 1024
// The lexer consumes #line and numeric line directives before parsing, so they never reach the syntax tree.
// A text scan rejects them; a match inside a string or comment also gives inconclusive, which fails closed.
let lineDirective =
    Text.RegularExpressions.Regex(@"^[ \t]*#[ \t]*(line\b|[0-9])", Text.RegularExpressions.RegexOptions.Multiline)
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

let contained (root: string) (path: string) =
    let prefix = Path.TrimEndingDirectorySeparator(root) + string Path.DirectorySeparatorChar
    path.StartsWith(prefix, comparison)

let relative root path = Path.GetRelativePath(root, path).Replace('\\', '/')

let discoverClosure (checker: FSharpChecker) (workspace: string) (target: string) = async {
    let unique = HashSet<string>(comparer)
    let emitted = HashSet<string>(comparer)
    let active = HashSet<string>(comparer)
    let ordered = ResizeArray<string>()
    let mutable seen = HashSet<string>(comparer)
    let mutable registered = HashSet<string>(comparer)
    let mutable bytes = 0L
    let mutable edges = 0
    let parsing, _ =
        checker.GetParsingOptionsFromCommandLineArgs([ "--define:INTERACTIVE" ], isInteractive = true)

    let rec containsEditing expression =
        match expression with
        | IfDirectiveExpression.Ident name -> name = "EDITING"
        | IfDirectiveExpression.Not inner -> containsEditing inner
        | IfDirectiveExpression.And(left, right)
        | IfDirectiveExpression.Or(left, right) -> containsEditing left || containsEditing right

    let rec directives decls = [
        for decl in decls do
            match decl with
            | SynModuleDecl.HashDirective(ParsedHashDirective(name, args, _), _) -> yield name, args
            | SynModuleDecl.NestedModule(decls = inner) -> yield! directives inner
            | _ -> ()
    ]

    let validatePath file =
        if not (contained workspace file) then
            Error "outside-workspace"
        else
            let segments =
                Path.GetRelativePath(workspace, file).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            let mutable current = workspace
            let mutable problem = None
            for segment in segments do
                if problem.IsNone then
                    current <- Path.Combine(current, segment)
                    if not (File.Exists current || Directory.Exists current) then
                        problem <- Some "missing-file"
                    else
                        let attributes = File.GetAttributes current
                        if attributes.HasFlag FileAttributes.ReparsePoint then
                            problem <- Some "reparse-point"
            match problem with
            | Some reason -> Error reason
            | None when Directory.Exists file -> Error "invalid-file"
            | None -> Ok()

    let rec visit depth file = async {
        if active.Contains file then
            return Error "load-cycle"
        elif seen.Contains file then
            return Ok()
        elif emitted.Contains file then
            return Error("repeated-load:" + relative workspace file)
        elif depth > maxDepth || (not (unique.Contains file) && unique.Count >= maxFiles) then
            return Error "graph-limit"
        else
            match validatePath file with
            | Error reason -> return Error reason
            | Ok() ->
                let length = FileInfo(file).Length
                if length > maxFileBytes || bytes + length > maxTotalBytes then
                    return Error "source-limit"
                else
                    bytes <- bytes + length
                    unique.Add file |> ignore
                    seen.Add file |> ignore
                    active.Add file |> ignore
                    let source = File.ReadAllText file
                    let! parsed =
                        checker.ParseFile(file, SourceText.ofString source, { parsing with SourceFiles = [| file |] })
                    let mutable problem = None
                    let mutable found = []
                    match parsed.ParseTree with
                    | _ when lineDirective.IsMatch source -> problem <- Some "unsupported-directive"
                    | ParsedInput.ImplFile(ParsedImplFileInput(contents = modules; trivia = trivia)) ->
                        let hasEditing =
                            trivia.ConditionalDirectives
                            |> List.exists (function
                                | ConditionalDirectiveTrivia.If(expr, _)
                                | ConditionalDirectiveTrivia.Elif(expr, _) -> containsEditing expr
                                | _ -> false)
                        if hasEditing then
                            problem <- Some "editing-conditional"
                        else
                            found <- [
                                for SynModuleOrNamespace(decls = declarations) in modules do
                                    yield! directives declarations
                            ]
                    | _ -> problem <- Some "invalid-file"
                    let loads = ResizeArray<string list>()
                    for name, args in found do
                        if problem.IsNone then
                            match name with
                            | "load" ->
                                if List.isEmpty args then
                                    problem <- Some "unsupported-load"
                                let paths = ResizeArray<string>()
                                for arg in args do
                                    if problem.IsNone then
                                        match arg with
                                        | ParsedHashDirectiveArgument.String(path, _, _) ->
                                            edges <- edges + 1
                                            if edges > maxEdges then
                                                problem <- Some "graph-limit"
                                            else
                                                let child = Path.GetFullPath(Path.Combine(Path.GetDirectoryName file, path))
                                                paths.Add child
                                        | _ -> problem <- Some "unsupported-load"
                                loads.Add(List.ofSeq paths)
                            | "nowarn"
                            | "warnon" -> ()
                            | "r"
                            | "reference" -> problem <- Some "reference-directive"
                            | "I" -> problem <- Some "include-directive"
                            | _ -> problem <- Some "unsupported-directive"
                    if file = target then
                        for paths in loads do
                            if problem.IsNone then
                                seen <- HashSet<string>(comparer)
                                registered <- HashSet<string>(comparer)
                                for child in paths do
                                    if problem.IsNone then
                                        let! result = visit (depth + 1) child
                                        match result with
                                        | Error reason -> problem <- Some reason
                                        | Ok() -> ()
                                if problem.IsNone then
                                    for item in seen do
                                        emitted.Add item |> ignore
                    else
                        let children = ResizeArray<string>()
                        for paths in loads do
                            for child in paths do
                                if registered.Add child then
                                    children.Add child
                        for child in children do
                            if problem.IsNone then
                                let! result = visit (depth + 1) child
                                match result with
                                | Error reason -> problem <- Some reason
                                | Ok() -> ()
                    active.Remove file |> ignore
                    match problem with
                    | Some reason -> return Error reason
                    | None ->
                        ordered.Add file
                        return Ok()
    }
    let! result = visit 0 target
    return result |> Result.map (fun () -> ordered.ToArray())
}

let run workspace target = async {
    let checker = FSharpChecker.Create(keepAssemblyContents = false)
    let! closure = discoverClosure checker workspace target
    match closure with
    | Error reason -> return Error reason
    | Ok files ->
        let sdkDir =
            Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof<FSharpChecker>.Assembly.Location), ".."))
        let sdkRoot = Path.GetFullPath(Path.Combine(sdkDir, "..", ".."))
        let! options, optionDiagnostics =
            checker.GetProjectOptionsFromScript(target, SourceText.ofString "", sdkDirOverride = sdkDir, assumeDotNetFramework = false)
        let outside =
            options.OtherOptions
            |> Array.exists (fun value ->
                value.StartsWith("-r:", StringComparison.Ordinal)
                && not (contained sdkRoot (Path.GetFullPath(value.Substring 3))))
        if outside then
            return Error "sdk-reference"
        elif optionDiagnostics |> List.exists (fun d -> d.Severity = FSharpDiagnosticSeverity.Error) then
            return Error "invalid-options"
        else
            let! results = checker.ParseAndCheckProject { options with SourceFiles = files }
            let diagnostics =
                results.Diagnostics
                |> Array.filter (fun d -> d.Severity = FSharpDiagnosticSeverity.Error || d.Severity = FSharpDiagnosticSeverity.Warning)
            if diagnostics |> Array.exists (fun d -> d.ErrorNumber = 248) then
                return Error "module-name-conflict"
            elif diagnostics.Length > maxDiagnostics then
                return Error "diagnostic-limit"
            else
                return Ok(files, diagnostics)
}

let writeBytes resultPath (payload: byte array) =
    let temp = resultPath + "." + Guid.NewGuid().ToString("N") + ".tmp"
    try
        File.WriteAllBytes(temp, payload)
        File.Move(temp, resultPath, true)
    finally
        if File.Exists temp then
            File.Delete temp

let writeInconclusive resultPath target (reason: string) =
    writeBytes
        resultPath
        (JsonSerializer.SerializeToUtf8Bytes {|
            version = 1
            target = target
            outcome = "inconclusive"
            reason = reason
            closure = Array.empty<string>
            diagnostics = Array.empty<obj>
        |})
    3

let check (args: string array) =
    let workspace = Path.GetFullPath args[0]
    let target = Path.GetFullPath(Path.Combine(workspace, args[1]))
    let targetName = relative workspace target
    let result =
        try
            Async.RunSynchronously(run workspace target)
        with
        | :? IOException -> Error "io-error"
        | :? UnauthorizedAccessException -> Error "io-error"
        | :? ArgumentException -> Error "invalid-input"
        | :? NotSupportedException -> Error "invalid-input"
    match result with
    | Error reason -> writeInconclusive args[2] targetName reason
    | Ok(files, diagnostics) ->
        let names = HashSet<string>(files, comparer)
        let findings =
            diagnostics
            |> Array.map (fun d ->
                let file =
                    if String.IsNullOrWhiteSpace d.FileName then
                        None
                    else
                        let path = Path.GetFullPath(Path.Combine(workspace, d.FileName))
                        if names.Contains path then Some(relative workspace path) else None
                let location =
                    file
                    |> Option.map (fun _ -> {|
                        startLine = d.StartLine
                        startColumn = d.StartColumn + 1
                        endLine = d.EndLine
                        endColumn = d.EndColumn + 1
                    |})
                {|
                    severity = if d.Severity = FSharpDiagnosticSeverity.Error then "error" else "warning"
                    code = sprintf "FS%04d" d.ErrorNumber
                    file = Option.toObj file
                    range = location |> Option.map box |> Option.toObj
                    message =
                        if d.Message.Length > maxMessage then
                            d.Message.Substring(0, maxMessage)
                        else
                            d.Message
                    messageTruncated = d.Message.Length > maxMessage
                |})
        let payload =
            JsonSerializer.SerializeToUtf8Bytes {|
                version = 1
                target = targetName
                outcome = "checked"
                reason = null
                closure = files |> Array.map (relative workspace)
                diagnostics = findings
            |}
        if payload.Length > maxResultBytes then
            writeInconclusive args[2] targetName "diagnostic-limit"
        else
            writeBytes args[2] payload
            if diagnostics |> Array.exists (fun d -> d.Severity = FSharpDiagnosticSeverity.Error) then
                1
            else
                0

let main () =
    let args = fsi.CommandLineArgs |> Array.skip 1 |> Array.filter ((<>) "--")
    let invalidInput () =
        if args.Length < 3 then
            2
        else
            try
                writeInconclusive args[2] "" "invalid-input"
            with
            | :? IOException
            | :? UnauthorizedAccessException
            | :? ArgumentException
            | :? NotSupportedException -> 2
    if args.Length <> 3 || (args |> Array.exists String.IsNullOrWhiteSpace) then
        invalidInput ()
    else
        try
            check args
        with
        | :? ArgumentException
        | :? NotSupportedException -> invalidInput ()
        | :? IOException
        | :? UnauthorizedAccessException -> 2

exit (main ())
