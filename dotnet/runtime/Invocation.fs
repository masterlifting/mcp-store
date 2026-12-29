namespace Mcp.Dotnet

open System
open System.IO
open System.Xml
open System.Xml.Linq

type ArtifactPaths = {
    Directory: string
    Metadata: string
    Stdout: string
    Stderr: string
    Binlog: string
    Trx: string
    ScriptResult: string
    ParsedEvidence: string
}

type private InvocationData = {
    Operation: VerificationOperation
    Executable: string
    WorkspaceRoot: string
    Arguments: string list
    Stdin: string
    Environment: Map<string, string>
    Timeout: TimeSpan
    AuthorizedPath: AuthorizedPath
    AnalyzersPath: string option
}

type AuthorizedInvocation = private AuthorizedInvocation of invocation: InvocationData

[<RequireQualifiedAccess>]
module AuthorizedInvocation =
    let private pathComparison =
        if OperatingSystem.IsWindows() then
            StringComparison.OrdinalIgnoreCase
        else
            StringComparison.Ordinal

    let private normalize (path: string) =
        let fullPath = Path.GetFullPath path
        let root = Path.GetPathRoot fullPath

        if String.IsNullOrEmpty root || fullPath.Length <= root.Length then
            fullPath
        else
            fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

    let private pathIsWithin (root: string) (candidate: string) =
        let prefix =
            if Path.EndsInDirectorySeparator root then
                root
            else
                root + string Path.DirectorySeparatorChar

        candidate.Equals(root, pathComparison) || candidate.StartsWith(prefix, pathComparison)

    let private ensureNoReparseAncestors (path: string) =
        let mutable directory = DirectoryInfo(Path.GetDirectoryName path)
        let mutable valid = true

        while valid && not (isNull directory) do
            try
                valid <- not (File.GetAttributes(directory.FullName).HasFlag FileAttributes.ReparsePoint)
            with
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> ()
            | :? UnauthorizedAccessException -> valid <- false

            directory <- directory.Parent

        valid

    let private validateExecutable workspaceRoot candidate : Result<string, VerificationError> =
        try
            if String.IsNullOrWhiteSpace candidate then
                Error(ProcessStartFailure "the dotnet MCP requires an injected .NET host")
            elif
                candidate.StartsWith("\\\\", StringComparison.Ordinal)
                || candidate.StartsWith("//", StringComparison.Ordinal)
            then
                Error(ProcessStartFailure "the injected .NET host must be a local absolute path")
            elif not (Path.IsPathFullyQualified candidate) then
                Error(ProcessStartFailure "the injected .NET host must be an absolute path")
            else
                let fullPath = normalize candidate
                let root = normalize workspaceRoot

                if not (String.Equals(candidate, fullPath, pathComparison)) then
                    Error(ProcessStartFailure "the injected .NET host must be a canonical absolute path")
                elif pathIsWithin root fullPath then
                    Error(ProcessStartFailure "the injected .NET host must be outside the workspace")
                elif not (File.Exists fullPath) || Directory.Exists fullPath then
                    Error(ProcessStartFailure "the injected .NET host does not exist as a regular file")
                elif (File.GetAttributes fullPath).HasFlag FileAttributes.ReparsePoint then
                    Error(ProcessStartFailure "the injected .NET host must not be a reparse point")
                elif not (ensureNoReparseAncestors fullPath) then
                    Error(ProcessStartFailure "the injected .NET host must not traverse a reparse point")
                elif
                    OperatingSystem.IsWindows()
                    && not (String.Equals(Path.GetExtension fullPath, ".exe", StringComparison.OrdinalIgnoreCase))
                then
                    Error(ProcessStartFailure "the injected .NET host must be an executable file")
                else
                    Ok fullPath
        with
        | :? IOException
        | :? UnauthorizedAccessException
        | :? ArgumentException
        | :? NotSupportedException -> Error(ProcessStartFailure "the injected .NET host is invalid")

    let internal validateInjectedHost workspaceRoot candidate = validateExecutable workspaceRoot candidate

    let operation (AuthorizedInvocation invocation) = invocation.Operation
    let executable (AuthorizedInvocation invocation) = invocation.Executable
    let workingDirectory (AuthorizedInvocation invocation) = invocation.WorkspaceRoot
    let arguments (AuthorizedInvocation invocation) = invocation.Arguments
    let timeout (AuthorizedInvocation invocation) = invocation.Timeout
    let stdin (AuthorizedInvocation invocation) = invocation.Stdin
    let environment (AuthorizedInvocation invocation) = invocation.Environment
    let target (AuthorizedInvocation invocation) = invocation.AuthorizedPath.Target
    let analyzersPath (AuthorizedInvocation invocation) = invocation.AnalyzersPath

    let withArguments arguments (AuthorizedInvocation invocation) = AuthorizedInvocation { invocation with Arguments = arguments }

    let revalidate (AuthorizedInvocation invocation) = result {
        do! PathAuthorization.revalidate invocation.AuthorizedPath
        match invocation.AnalyzersPath with
        | Some path when not (PathAuthorization.validateWorkspaceDirectory invocation.WorkspaceRoot (Path.GetRelativePath(invocation.WorkspaceRoot, path))) ->
            return! Error(UnauthorizedPath "analyzersPath changed before launch")
        | _ -> return ()
    }

module Invocation =
    let private maxProjectBytes = 1024 * 1024

    let private validateAnalyzerProject path =
        try
            use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
            let buffer = Array.zeroCreate<byte>(maxProjectBytes + 1)
            let mutable count = 0
            let mutable reading = true
            while reading && count < buffer.Length do
                let read = stream.Read(buffer, count, buffer.Length - count)
                if read = 0 then reading <- false else count <- count + read
            if count > maxProjectBytes then
                Error(InvalidInput "analyzers project exceeds size limit")
            else
                use input = new MemoryStream(buffer, 0, count, false)
                let settings = XmlReaderSettings(DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null)
                use reader = XmlReader.Create(input, settings)
                let document = XDocument.Load reader
                if
                    document.Descendants()
                    |> Seq.exists (fun element -> element.Name.LocalName = "TargetFrameworks" && not (String.IsNullOrWhiteSpace element.Value))
                then
                    Error(InvalidInput "analyzers does not support multi-target projects")
                else
                    Ok()
        with
        | :? XmlException -> Error(InvalidInput "analyzers project XML is malformed")
        | :? IOException
        | :? UnauthorizedAccessException -> Error(InvalidInput "analyzers project could not be read")

    let private targetArgument root target =
        match target with
        | Some path -> [ Path.GetFullPath path ]
        | None -> [ root ]

    let private validateScriptWorker path =
        try
            if not (File.Exists path) || Directory.Exists path then
                Error(ArtifactFailure "script worker is not a regular file")
            elif (File.GetAttributes path).HasFlag FileAttributes.ReparsePoint then
                Error(ArtifactFailure "script worker must not be a reparse point")
            else
                Ok()
        with
        | :? IOException
        | :? UnauthorizedAccessException -> Error(ArtifactFailure "script worker could not be inspected")

    let build workspaceRoot (dotnetHost: string) budgets (options: BuildOptions) (paths: ArtifactPaths) = result {
        let! authorized = PathAuthorization.authorize VerificationOperation.Build workspaceRoot options.Target
        let! executable = AuthorizedInvocation.validateInjectedHost authorized.WorkspaceRoot dotnetHost
        let! configuration = ConfigurationName.validate options.Configuration
        let! timeout = Budgets.validateTimeout budgets options.Timeout
        let noRestore = options.NoRestore |> Option.defaultValue false
        let target = targetArgument authorized.WorkspaceRoot authorized.Target

        let arguments =
            [ "build" ]
            @ target
            @ [ "--configuration"; configuration; "--nologo"; "--verbosity"; "minimal" ]
            @ (if noRestore then [ "--no-restore" ] else [])
            @ [ $"/bl:{paths.Binlog}" ]

        return
            AuthorizedInvocation {
                Operation = VerificationOperation.Build
                Executable = executable
                WorkspaceRoot = authorized.WorkspaceRoot
                Arguments = arguments
                Stdin = ""
                Environment = Map.empty
                Timeout = timeout
                AuthorizedPath = authorized
                AnalyzersPath = None
            }
    }

    // includeFile is workspace-relative: dotnet format silently matches nothing for an absolute --include.
    let formatArguments subcommand workspace (includeFile: string option) noRestore report (binlog: string option) =
        [ "format"; subcommand; workspace; "--verify-no-changes"; "--report"; report ]
        @ (includeFile |> Option.map (fun file -> [ "--include"; file ]) |> Option.defaultValue [])
        @ (if noRestore then [ "--no-restore" ] else [])
        @ (binlog |> Option.map (fun path -> [ "--binarylog"; path ]) |> Option.defaultValue [])

    let fantomasArguments (files: string list) = [ "tool"; "run"; "fantomas"; "check" ] @ files

    let analyze workspaceRoot (dotnetHost: string) budgets (options: AnalyzeOptions) (paths: ArtifactPaths) = result {
        let isFormat = options.Checks = Some [ "format" ]
        let isAnalyzers = options.Checks = Some [ "analyzers" ]
        let checks = options.Checks |> Option.defaultValue [ "diagnostics" ]
        do!
            if checks <> [ "diagnostics" ] && checks <> [ "format" ] && checks <> [ "analyzers" ] then
                Error(InvalidInput "checks supports exactly one of: diagnostics, format, analyzers")
            elif
                isAnalyzers
                && not (
                    options.Target
                    |> Option.exists (fun target ->
                        [ ".fsproj"; ".fsx" ]
                        |> List.exists (fun extension -> String.Equals(Path.GetExtension target, extension, StringComparison.OrdinalIgnoreCase)))
                )
            then
                Error(InvalidInput "analyzers requires one .fsproj or .fsx target")
            elif isAnalyzers && options.NoRestore.IsSome then
                Error(InvalidInput "noRestore is not supported for analyzers")
            elif isAnalyzers && options.AnalyzersPath.IsNone then
                Error(InvalidInput "analyzersPath is required for analyzers")
            elif not isAnalyzers && options.AnalyzersPath.IsSome then
                Error(InvalidInput "analyzersPath is only supported for analyzers")
            else
                Ok()
        let! authorized =
            if isFormat then
                PathAuthorization.authorizeFormat workspaceRoot options.Target
            else
                let authorization =
                    PathAuthorization.authorize VerificationOperation.Analyze workspaceRoot options.Target
                match authorization, isAnalyzers, options.Target with
                | Error(UnauthorizedPath "target file does not exist"), true, Some target ->
                    match PathAuthorization.validateWorkspace workspaceRoot with
                    | Ok root when PathAuthorization.validateWorkspaceDirectory root target ->
                        Error(InvalidInput "analyzers requires one .fsproj or .fsx target")
                    | _ -> authorization
                | _ -> authorization
        do!
            match isAnalyzers, authorized.Target with
            | true, Some target when String.Equals(Path.GetExtension target, ".fsproj", StringComparison.OrdinalIgnoreCase) -> validateAnalyzerProject target
            | true, Some _ -> Ok()
            | true, None -> Error(InvalidInput "analyzers requires one .fsproj or .fsx target")
            | false, _ -> Ok()
        do!
            match isAnalyzers, authorized.Target with
            | true, Some target when target.IndexOfAny([| '*'; '?'; '['; ']'; '{'; '}' |]) >= 0 ->
                Error(InvalidInput "analyzers target path must not contain glob characters (* ? [ ] { })")
            | _ -> Ok()
        let! executable = AuthorizedInvocation.validateInjectedHost authorized.WorkspaceRoot dotnetHost
        let hasExtension extension =
            authorized.Target
            |> Option.exists (fun path -> String.Equals(Path.GetExtension path, extension, StringComparison.OrdinalIgnoreCase))
        let isScript = hasExtension ".fsx"
        if isScript && options.Configuration.IsSome then
            return! Error(InvalidInput "configuration is not supported for .fsx targets")
        if isScript && options.NoRestore.IsSome then
            return! Error(InvalidInput "noRestore is not supported for .fsx targets")
        let! configuration = ConfigurationName.validate options.Configuration
        let! timeout = Budgets.validateTimeout budgets options.Timeout
        let! analyzersPath =
            match options.AnalyzersPath with
            | Some path when PathAuthorization.validateWorkspaceDirectory authorized.WorkspaceRoot path ->
                Ok(Some(Path.GetFullPath(path, authorized.WorkspaceRoot)))
            | Some _ -> Error(UnauthorizedPath "analyzersPath must be an existing workspace-relative directory without reparse points")
            | None -> Ok None
        if isFormat then
            if options.Configuration.IsSome then
                return! Error(InvalidInput "configuration is not supported for the format check")
            if hasExtension ".fs" && options.NoRestore.IsSome then
                return! Error(InvalidInput "noRestore is not supported for .fs targets")
        let worker = Path.Combine(AppContext.BaseDirectory, "ScriptCheck.fsx")
        if isScript && not isFormat && not isAnalyzers then
            do! validateScriptWorker worker
        let arguments =
            if isFormat || isAnalyzers then
                []
            elif isScript then
                [
                    "fsi"
                    "--nologo"
                    "-r:FSharp.Compiler.Service"
                    "--exec"
                    worker
                    "--"
                    authorized.WorkspaceRoot
                    PathAuthorization.relativePath authorized.WorkspaceRoot authorized.Target.Value
                    paths.ScriptResult
                ]
            else
                [ "build" ]
                @ targetArgument authorized.WorkspaceRoot authorized.Target
                @ [ "--configuration"; configuration; "--nologo"; "--verbosity"; "minimal"; "--no-incremental" ]
                @ (if options.NoRestore |> Option.defaultValue false then
                       [ "--no-restore" ]
                   else
                       [])
                @ [ $"/bl:{paths.Binlog}" ]
        return
            AuthorizedInvocation {
                Operation = VerificationOperation.Analyze
                Executable = executable
                WorkspaceRoot = authorized.WorkspaceRoot
                Arguments = arguments
                Stdin = ""
                Environment = Map.empty
                Timeout = timeout
                AuthorizedPath = authorized
                AnalyzersPath = analyzersPath
            }
    }

    let test workspaceRoot (dotnetHost: string) budgets (options: TestOptions) (paths: ArtifactPaths) = result {
        let! authorized = PathAuthorization.authorize VerificationOperation.Test workspaceRoot options.Target
        let! executable = AuthorizedInvocation.validateInjectedHost authorized.WorkspaceRoot dotnetHost
        let! configuration = ConfigurationName.validate options.Configuration
        let! filter = TestFilter.validate options.Filter
        let! timeout = Budgets.validateTimeout budgets options.Timeout
        let noBuild = options.NoBuild |> Option.defaultValue false
        let target = targetArgument authorized.WorkspaceRoot authorized.Target

        let arguments =
            [ "test" ]
            @ target
            @ [ "--configuration"; configuration; "--nologo"; "--verbosity"; "minimal" ]
            @ (if noBuild then [ "--no-build" ] else [])
            @ (filter |> Option.map (fun value -> [ "--filter"; value ]) |> Option.defaultValue [])
            @ [
                "--results-directory"
                paths.Directory
                "--logger"
                $"trx;LogFileName={Path.GetFileName paths.Trx}"
            ]

        return
            AuthorizedInvocation {
                Operation = VerificationOperation.Test
                Executable = executable
                WorkspaceRoot = authorized.WorkspaceRoot
                Arguments = arguments
                Stdin = ""
                Environment = Map.empty
                Timeout = timeout
                AuthorizedPath = authorized
                AnalyzersPath = None
            }
    }

    let run workspaceRoot (dotnetHost: string) budgets (options: RunOptions) (_paths: ArtifactPaths) = result {
        let! authorized = PathAuthorization.authorize VerificationOperation.Run workspaceRoot (Some options.File)
        let! executable = AuthorizedInvocation.validateInjectedHost authorized.WorkspaceRoot dotnetHost
        let! timeout =
            Budgets.validateTimeout budgets (Some(options.Timeout |> Option.defaultValue (TimeSpan.FromMinutes 3.0)))
        let file = authorized.Target.Value
        let isScript = String.Equals(Path.GetExtension file, ".fsx", StringComparison.OrdinalIgnoreCase)
        if
            options.Args.Length > 32
            || options.Args
               |> List.exists (fun arg -> isNull arg || arg.Length > 1024 || arg.IndexOf('\u0000') >= 0)
        then
            return! Error(InvalidInput "args must contain at most 32 strings of at most 1024 characters without NUL")
        elif isNull options.Stdin || options.Stdin.Length > 65536 then
            return! Error(InvalidInput "stdin must be at most 65536 characters")
        elif
            options.Environment.Count > 32
            || options.Environment
               |> Map.exists (fun name value ->
                   String.IsNullOrEmpty name
                   || name.Length > 256
                   || name.IndexOfAny([| '='; '\u0000' |]) >= 0
                   || isNull value
                   || value.Length > 32768
                   || value.IndexOf('\u0000') >= 0)
        then
            return!
                Error(
                    InvalidInput
                        "environment must contain at most 32 entries with valid names of at most 256 characters and values of at most 32768 characters without NUL"
                )
        elif isScript && options.NoCache then
            return! Error(InvalidInput "noCache is only supported for .cs files")
        else
            let arguments =
                if isScript then
                    [ "fsi"; "--exec"; file; "--" ] @ options.Args
                else
                    [ "run"; "--file"; file ]
                    @ (if options.NoCache then [ "--no-cache" ] else [])
                    @ [ "--" ]
                    @ options.Args
            return
                AuthorizedInvocation {
                    Operation = VerificationOperation.Run
                    Executable = executable
                    WorkspaceRoot = authorized.WorkspaceRoot
                    Arguments = arguments
                    Stdin = options.Stdin
                    Environment = options.Environment
                    Timeout = timeout
                    AuthorizedPath = authorized
                    AnalyzersPath = None
                }
    }
