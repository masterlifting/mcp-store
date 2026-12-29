// role: test entrypoint
open System
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Reflection
open Microsoft.FSharp.Reflection

let repoRoot = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "..", ".."))
let releaseDirectory = Path.Combine(repoRoot, "dotnet", "bin", "Release", "net11.0")
let workerPath = Path.Combine(releaseDirectory, "ScriptCheck.fsx")
let assemblyPath = Path.Combine(releaseDirectory, "Mcp.Dotnet.dll")

// The Release build is a precondition; this regression never builds or restores anything.
if not (File.Exists workerPath) then
    failwithf "Release worker is missing; build dotnet/Dotnet.fsproj in Release first: %s" workerPath

if not (File.Exists assemblyPath) then
    failwithf "Release assembly is missing; build dotnet/Dotnet.fsproj in Release first: %s" assemblyPath

// Reflection keeps the entry free of #r directives, which the script analyzer rejects.
let assembly = Assembly.LoadFrom assemblyPath
let scriptResultType = assembly.GetType "Mcp.Dotnet.ScriptResult"

if isNull scriptResultType then
    failwith "Mcp.Dotnet.ScriptResult was not found in the Release assembly"

let analyzeMethod = scriptResultType.GetMethod "analyze"
let invalidResultMessage = "script worker did not produce a valid result"

let dotnetHost =
    if isNull Environment.ProcessPath then "dotnet" else Environment.ProcessPath

let tempRoot =
    Path.Combine(Path.GetTempPath(), "script-analysis-regression-" + Guid.NewGuid().ToString("N"))

let workspacesDirectory = Path.Combine(tempRoot, "workspaces")
let resultsDirectory = Path.Combine(tempRoot, "results")

let diamondWorkspace = Path.Combine(workspacesDirectory, "diamond")
let nestedWorkspace = Path.Combine(workspacesDirectory, "nested")
let basicWorkspace = Path.Combine(workspacesDirectory, "basic")
let contractWorkspace = Path.Combine(workspacesDirectory, "contract")

let assertEqual name expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

let assertTrue name condition =
    if not condition then failwithf "%s: expected true" name

let private propertyOf (value: obj) (name: string) =
    value.GetType().GetProperty(name).GetValue value

let private unionOf (value: obj) =
    let case, fields = FSharpValue.GetUnionFields(value, value.GetType())
    case.Name, (fields |> Array.map (fun field -> field :?> string) |> Array.toList)

let private verdictOf (evidence: obj) = unionOf (propertyOf evidence "Verdict")

let private intPropertyOf (evidence: obj) (name: string) = propertyOf evidence name :?> int

let private findingsOf (evidence: obj) =
    (propertyOf evidence "Findings" :?> Collections.IEnumerable)
    |> Seq.cast<obj>
    |> Seq.toList
    |> List.map (fun finding ->
        let code = propertyOf finding "Code"
        let file = propertyOf finding "File"
        {| Severity = unionOf (propertyOf finding "Severity") |> fst
           Code = if isNull code then None else unionOf code |> snd |> List.head |> Some
           File = if isNull file then None else unionOf file |> snd |> List.head |> Some
           StartLine = propertyOf finding "StartLine" :?> int option
           Message = propertyOf finding "Message" :?> string |})

let private coverageOf (evidence: obj) =
    let coverage = propertyOf evidence "Coverage"

    let entries =
        (propertyOf coverage "Entries" :?> Collections.IEnumerable)
        |> Seq.cast<obj>
        |> Seq.toList
        |> List.map (fun entry -> propertyOf entry "Project" :?> string, unionOf (propertyOf entry "State") |> fst)

    propertyOf coverage "Observed" :?> int,
    propertyOf coverage "Skipped" :?> int,
    propertyOf coverage "Unknown" :?> int,
    entries

let private assertInconclusive name expectedMessage (evidence: obj) =
    assertEqual $"{name} verdict" ("Inconclusive", [ expectedMessage ]) (verdictOf evidence)
    assertEqual $"{name} error count" 0 (intPropertyOf evidence "ErrorCount")
    assertEqual $"{name} warning count" 0 (intPropertyOf evidence "WarningCount")
    assertEqual $"{name} observed findings" 0 (intPropertyOf evidence "ObservedFindings")

let private observedEntries projects =
    projects |> List.map (fun project -> project, "Observed")

let private assertClean name (expectedEntries: (string * string) list) (evidence: obj) =
    assertEqual $"{name} verdict" ("Clean", []) (verdictOf evidence)
    assertEqual $"{name} error count" 0 (intPropertyOf evidence "ErrorCount")
    assertEqual $"{name} warning count" 0 (intPropertyOf evidence "WarningCount")
    assertEqual $"{name} observed findings" 0 (intPropertyOf evidence "ObservedFindings")

    let observed, skipped, unknown, entries = coverageOf evidence
    assertEqual $"{name} coverage" (expectedEntries.Length, 0, 0, expectedEntries) (observed, skipped, unknown, entries)

let mutable passedCount = 0
let failures = ResizeArray<string>()

let runCase name action =
    try
        action ()
        passedCount <- passedCount + 1
        printfn "pass %s" name
    with failure ->
        failures.Add $"{name}: {failure.Message}"
        printfn "FAIL %s: %s" name failure.Message

let coreScript = "module Core\n\ntype Item = { Name: string }\n"

let producerScript loadPath =
    $"module Producer\n\n#load \"{loadPath}\"\n\nlet make name : Core.Item = {{ Name = name }}\n"

let consumerScript loadPath =
    $"module Consumer\n\n#load \"{loadPath}\"\n\nlet show (item: Core.Item) = item.Name\n"

let entryScript =
    "#load \"Producer.fsx\"\n#load \"Consumer.fsx\"\n\nprintfn \"%s\" (Consumer.show (Producer.make \"ok\"))\n"

let entrySingleScript =
    "#load \"Producer.fsx\" \"Consumer.fsx\"\n\nprintfn \"%s\" (Consumer.show (Producer.make \"ok\"))\n"

let writeFixture (root: string) (relative: string) (content: string) =
    let path = Path.Combine(root, relative)
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, content)

// The worker command line is exactly the host launch shape, so the regression exercises the production boundary.
let runWorker (workspace: string) (target: string) (resultPath: string) =
    let startInfo =
        ProcessStartInfo(
            FileName = dotnetHost,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true)

    for argument in
        [ "fsi"
          "--nologo"
          "-r:FSharp.Compiler.Service"
          "--exec"
          workerPath
          "--"
          workspace
          target
          resultPath ] do
        startInfo.ArgumentList.Add argument

    use worker = Process.Start startInfo
    // Stdout drains asynchronously while stderr blocks, so neither pipe can fill and deadlock.
    let stdoutTask = worker.StandardOutput.ReadToEndAsync()
    let stderr = worker.StandardError.ReadToEnd()
    worker.WaitForExit()
    worker.ExitCode, stdoutTask.Result, stderr

let analyze workspaceRoot target resultPath exitCode : obj =
    analyzeMethod.Invoke(null, [| box workspaceRoot; box target; box resultPath; box exitCode |])

let runWorkerCase name resultName workspace target assertEvidence =
    runCase name (fun () ->
        let resultPath = Path.Combine(resultsDirectory, resultName + ".json")
        let exitCode, stdout, stderr = runWorker workspace target resultPath
        let evidence = analyze workspace target resultPath exitCode
        assertEvidence exitCode evidence stdout stderr)

let repeatedLoadMessage file = $"script file is evaluated in more than one submission: {file}"

let controlCharacterRelative = "Core.fsx\u0001"

let runWorkerCases () =
    runWorkerCase
        "worker diamond separate submissions reports repeated load"
        "diamond-separate"
        diamondWorkspace
        "Entry.fsx"
        (fun exitCode evidence _ _ ->
            assertEqual "diamond separate exit code" 3 exitCode
            assertInconclusive "diamond separate" (repeatedLoadMessage "Core.fsx") evidence
            assertEqual "diamond separate coverage" (0, 0, 1, [ ("Entry.fsx", "Unknown") ]) (coverageOf evidence))

    runWorkerCase
        "worker nested diamond reports the forward slash path"
        "diamond-nested"
        nestedWorkspace
        "Entry.fsx"
        (fun exitCode evidence _ _ ->
            assertEqual "nested diamond exit code" 3 exitCode
            assertInconclusive "nested diamond" (repeatedLoadMessage "lib/Core.fsx") evidence
            assertEqual "nested diamond coverage" (0, 0, 1, [ ("Entry.fsx", "Unknown") ]) (coverageOf evidence))

    runWorkerCase
        "worker diamond single submission checks clean"
        "diamond-single"
        diamondWorkspace
        "EntrySingle.fsx"
        (fun exitCode evidence _ _ ->
            assertEqual "diamond single exit code" 0 exitCode
            assertClean
                "diamond single"
                (observedEntries [ "EntrySingle.fsx"; "Core.fsx"; "Producer.fsx"; "Consumer.fsx" ])
                evidence)

    runWorkerCase
        "worker standalone clean script checks clean"
        "clean-standalone"
        basicWorkspace
        "Clean.fsx"
        (fun exitCode evidence _ _ ->
            assertEqual "clean standalone exit code" 0 exitCode
            assertClean "clean standalone" (observedEntries [ "Clean.fsx" ]) evidence)

    runWorkerCase
        "worker type error reports compiler findings"
        "type-error"
        basicWorkspace
        "Broken.fsx"
        (fun exitCode evidence _ _ ->
            assertEqual "type error exit code" 1 exitCode
            assertEqual "type error verdict" ("Findings", []) (verdictOf evidence)
            assertEqual "type error count" 1 (intPropertyOf evidence "ErrorCount")

            let errorFindings =
                findingsOf evidence
                |> List.filter (fun finding -> finding.Severity = "ErrorDiagnostic")

            match errorFindings with
            | [ error ] ->
                assertEqual "type error code" (Some "FS0001") error.Code
                assertEqual "type error file" (Some "Broken.fsx") error.File
                assertEqual "type error start line" (Some 1) error.StartLine
                assertTrue
                    $"type error message names the int/string mismatch, got {error.Message}"
                    (error.Message.Contains "expected to have type"
                     && error.Message.Contains "'int'"
                     && error.Message.Contains "'string'")
            | other -> failwithf "type error expected exactly one error finding, got %d" other.Length)

    runWorkerCase
        "worker reusable script closure covers helper and target"
        "helper-closure"
        basicWorkspace
        "App.fsx"
        (fun exitCode evidence _ _ ->
            assertEqual "helper closure exit code" 0 exitCode
            assertClean "helper closure" (observedEntries [ "App.fsx"; "Helper.fsx" ]) evidence)

    runWorkerCase
        "worker load cycle is inconclusive"
        "load-cycle-worker"
        basicWorkspace
        "A.fsx"
        (fun exitCode evidence _ _ ->
            assertEqual "load cycle exit code" 3 exitCode
            assertInconclusive "load cycle" "script dependency cycle detected" evidence
            assertEqual "load cycle coverage" (0, 0, 1, [ ("A.fsx", "Unknown") ]) (coverageOf evidence))

let writeWorkerResult resultPath (reason: string option) =
    let payload =
        {| version = 1
           target = "Entry.fsx"
           outcome = "inconclusive"
           reason = Option.toObj reason
           closure = Array.empty<string>
           diagnostics = Array.empty<obj> |}

    File.WriteAllBytes(resultPath, JsonSerializer.SerializeToUtf8Bytes payload)

let runHostCase name resultName reason expectedMessage =
    runCase name (fun () ->
        let resultPath = Path.Combine(resultsDirectory, resultName + ".json")
        writeWorkerResult resultPath reason
        let evidence = analyze contractWorkspace "Entry.fsx" resultPath 3
        assertInconclusive name expectedMessage evidence

        if expectedMessage = invalidResultMessage then
            // A rejected reason fails closed: nothing observed and no coverage entries.
            assertEqual $"{name} coverage" (0, 0, 0, []) (coverageOf evidence)
        else
            assertEqual $"{name} coverage" (0, 0, 1, [ ("Entry.fsx", "Unknown") ]) (coverageOf evidence))

let runHostCases () =
    runHostCase
        "host valid repeated load keeps the named message"
        "host-valid"
        (Some "repeated-load:Core.fsx")
        (repeatedLoadMessage "Core.fsx")

    runHostCase
        "host bare repeated load is invalid"
        "host-bare"
        (Some "repeated-load")
        invalidResultMessage

    runHostCase
        "host repeated load with empty file is invalid"
        "host-empty-file"
        (Some "repeated-load:")
        invalidResultMessage

    // lib/Core.fsx exists, so only the backslash rule rejects this reason.
    runHostCase
        "host repeated load with backslash path is invalid"
        "host-backslash"
        (Some @"repeated-load:lib\Core.fsx")
        invalidResultMessage

    runHostCase
        "host repeated load with rooted path is invalid"
        "host-rooted"
        (Some ("repeated-load:" + (Path.Combine(workspacesDirectory, "outside.fsx")).Replace('\\', '/')))
        invalidResultMessage

    runHostCase
        "host repeated load with traversal path is invalid"
        "host-traversal"
        (Some "repeated-load:../outside.fsx")
        invalidResultMessage

    runHostCase
        "host repeated load with missing file is invalid"
        "host-missing"
        (Some "repeated-load:Missing.fsx")
        invalidResultMessage

    runHostCase
        "host repeated load with a control character is invalid"
        "host-control"
        (Some ("repeated-load:" + controlCharacterRelative))
        invalidResultMessage

    runHostCase
        "host load cycle reason keeps its message"
        "host-load-cycle"
        (Some "load-cycle")
        "script dependency cycle detected"

let runScript (workspace: string) (file: string) =
    let startInfo =
        ProcessStartInfo(
            FileName = dotnetHost,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true)

    for argument in [ "fsi"; "--nologo"; "--exec"; Path.Combine(workspace, file) ] do
        startInfo.ArgumentList.Add argument

    use script = Process.Start startInfo
    // Stdout drains asynchronously while stderr blocks, so neither pipe can fill and deadlock.
    let stdoutTask = script.StandardOutput.ReadToEndAsync()
    let stderr = script.StandardError.ReadToEnd()
    script.WaitForExit()
    script.ExitCode, stdoutTask.Result, stderr

let runExecutionCases () =
    runCase "run separate submissions fail with a type error" (fun () ->
        let exitCode, stdout, stderr = runScript diamondWorkspace "Entry.fsx"
        assertTrue $"separate submissions exits non-zero, got {exitCode}" (exitCode <> 0)
        assertTrue $"separate submissions reports FS0001, got {(stdout + stderr).Trim()}" ((stdout + stderr).Contains "FS0001"))

    runCase "run single submission prints ok" (fun () ->
        let exitCode, stdout, _stderr = runScript diamondWorkspace "EntrySingle.fsx"
        assertEqual "single submission exit code" 0 exitCode
        assertTrue $"single submission prints ok, got {stdout.Trim()}" (stdout.Contains "ok"))

let fixtures =
    [ diamondWorkspace,
      [ "Core.fsx", coreScript
        "Producer.fsx", producerScript "Core.fsx"
        "Consumer.fsx", consumerScript "Core.fsx"
        "Entry.fsx", entryScript
        "EntrySingle.fsx", entrySingleScript ]
      nestedWorkspace,
      [ "lib/Core.fsx", coreScript
        "Producer.fsx", producerScript "lib/Core.fsx"
        "Consumer.fsx", consumerScript "lib/Core.fsx"
        "Entry.fsx", entryScript ]
      basicWorkspace,
      [ "Clean.fsx", "printfn \"clean\"\n"
        "Broken.fsx", "let wrong : int = \"not an int\"\n"
        "Helper.fsx", "module Helper\n\nlet greet name = \"hello \" + name\n"
        "App.fsx", "#load \"Helper.fsx\"\n\nprintfn \"%s\" (Helper.greet \"regression\")\n"
        "A.fsx", "#load \"B.fsx\"\n\nprintfn \"a\"\n"
        "B.fsx", "#load \"A.fsx\"\n\nprintfn \"b\"\n" ]
      contractWorkspace,
      [ "Entry.fsx", "printfn \"contract\"\n"
        "Core.fsx", coreScript
        "lib/Core.fsx", coreScript ]
      // Where the OS forbids this name (Windows) the host-control rejection also depends on the file being missing.
      @ (if OperatingSystem.IsWindows() then [] else [ (controlCharacterRelative, coreScript) ]) ]

let main () =
    try
        Directory.CreateDirectory resultsDirectory |> ignore

        for workspace, files in fixtures do
            for relative, content in files do
                writeFixture workspace relative content

        // The traversal and rooted reasons name this file; it exists so containment, not missing-file, rejects them.
        writeFixture workspacesDirectory "outside.fsx" "printfn \"outside\"\n"

        runWorkerCases ()
        runHostCases ()
        runExecutionCases ()
    finally
        if Directory.Exists tempRoot then Directory.Delete(tempRoot, true)

    if failures.Count = 0 then
        printfn "all %d cases passed" passedCount
        exit 0

    for failure in failures do
        eprintfn "FAIL %s" failure

    eprintfn "%d of %d cases failed" failures.Count (failures.Count + passedCount)
    exit 1

main ()
