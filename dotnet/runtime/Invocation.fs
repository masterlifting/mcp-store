namespace Mcp.Dotnet

open System
open System.IO

type ArtifactPaths =
    { Directory: string
      Metadata: string
      Stdout: string
      Stderr: string
      Binlog: string
      Trx: string
      ScriptResult: string
      ParsedEvidence: string }

type private InvocationData =
    { Operation: VerificationOperation
      Executable: string
      WorkspaceRoot: string
      Arguments: string list
      Stdin: string
      Environment: Map<string, string>
      Timeout: TimeSpan
      AuthorizedPath: AuthorizedPath }

type AuthorizedInvocation = private AuthorizedInvocation of invocation: InvocationData

[<RequireQualifiedAccess>]
module AuthorizedInvocation =
    let private pathComparison =
        if OperatingSystem.IsWindows() then StringComparison.OrdinalIgnoreCase else StringComparison.Ordinal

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
            elif candidate.StartsWith("\\\\", StringComparison.Ordinal) || candidate.StartsWith("//", StringComparison.Ordinal) then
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
                elif OperatingSystem.IsWindows()
                     && not (String.Equals(Path.GetExtension fullPath, ".exe", StringComparison.OrdinalIgnoreCase)) then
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

    let withArguments arguments (AuthorizedInvocation invocation) =
        AuthorizedInvocation { invocation with Arguments = arguments }

    let revalidate (AuthorizedInvocation invocation) =
        PathAuthorization.revalidate invocation.AuthorizedPath

module Invocation =
    let private targetArgument root target =
        match target with
        | Some path -> [ Path.GetFullPath path ]
        | None -> [ root ]

    let private validateAsset name path =
        try
            if not (File.Exists path) || Directory.Exists path then
                Error(ArtifactFailure $"{name} is not a regular file")
            elif (File.GetAttributes path).HasFlag FileAttributes.ReparsePoint then
                Error(ArtifactFailure $"{name} must not be a reparse point")
            else
                Ok()
        with
        | :? IOException
        | :? UnauthorizedAccessException -> Error(ArtifactFailure $"{name} could not be inspected")

    let build workspaceRoot (dotnetHost: string) budgets (options: BuildOptions) (paths: ArtifactPaths) =
        result {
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
                AuthorizedInvocation
                    { Operation = VerificationOperation.Build
                      Executable = executable
                      WorkspaceRoot = authorized.WorkspaceRoot
                      Arguments = arguments
                      Stdin = ""
                      Environment = Map.empty
                      Timeout = timeout
                      AuthorizedPath = authorized }
        }

    // includeFile is workspace-relative: dotnet format silently matches nothing for an absolute --include.
    let formatArguments subcommand workspace (includeFile: string option) noRestore report (binlog: string option) =
        [ "format"; subcommand; workspace; "--verify-no-changes"; "--report"; report ]
        @ (includeFile |> Option.map (fun file -> [ "--include"; file ]) |> Option.defaultValue [])
        @ (if noRestore then [ "--no-restore" ] else [])
        @ (binlog |> Option.map (fun path -> [ "--binarylog"; path ]) |> Option.defaultValue [])

    let fantomasArguments (files: string list) = [ "tool"; "run"; "fantomas"; "check" ] @ files

    let analyze workspaceRoot (dotnetHost: string) budgets (options: AnalyzeOptions) (paths: ArtifactPaths) =
        result {
            let isFormat = options.Checks = Some [ "format" ]
            if options.Baseline.IsSome && options.Baseline <> Some "csharp" then
                return! Error(InvalidInput "baseline must be csharp")
            if options.Baseline.IsSome && isFormat then
                return! Error(InvalidInput "baseline is not supported for the format check")
            if options.Baseline.IsSome
               && (options.Target |> Option.exists (fun target ->
                   not (isNull target)
                   && ([ ".fsx"; ".fs"; ".fsproj"; ".vbproj" ]
                       |> List.exists (fun extension -> target.EndsWith(extension, StringComparison.OrdinalIgnoreCase))))) then
                return! Error(InvalidInput "baseline is not supported for F# or VB targets")
            let! authorized =
                if isFormat then PathAuthorization.authorizeFormat workspaceRoot options.Target
                else PathAuthorization.authorize VerificationOperation.Analyze workspaceRoot options.Target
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
            let checks = options.Checks |> Option.defaultValue [ "diagnostics" ]
            if checks <> [ "diagnostics" ] && checks <> [ "format" ] then
                return! Error(InvalidInput "checks supports exactly one of: diagnostics, format")
            if isFormat then
                if options.Configuration.IsSome then
                    return! Error(InvalidInput "configuration is not supported for the format check")
                if hasExtension ".fs" && options.NoRestore.IsSome then
                    return! Error(InvalidInput "noRestore is not supported for .fs targets")
            let worker = Path.Combine(AppContext.BaseDirectory, "ScriptCheck.fsx")
            if isScript && not isFormat then
                do! validateAsset "script worker" worker
            let baselineTargets = Path.Combine(AppContext.BaseDirectory, "AnalyzerBaseline.targets")
            if options.Baseline.IsSome then
                do! validateAsset "baseline targets" baselineTargets
                do! validateAsset "baseline globalconfig" (Path.Combine(AppContext.BaseDirectory, "AnalyzerBaseline.globalconfig"))
            let arguments =
                if isFormat then
                    // Format steps are built per run by the service and launched through withArguments.
                    []
                elif isScript then
                    [ "fsi"; "--nologo"; "-r:FSharp.Compiler.Service"; "--exec"; worker; "--"
                      authorized.WorkspaceRoot; PathAuthorization.relativePath authorized.WorkspaceRoot authorized.Target.Value
                      paths.ScriptResult ]
                else
                    [ "build" ]
                    @ targetArgument authorized.WorkspaceRoot authorized.Target
                    @ [ "--configuration"; configuration; "--nologo"; "--verbosity"; "minimal"; "--no-incremental" ]
                    @ (if options.NoRestore |> Option.defaultValue false then [ "--no-restore" ] else [])
                    @ [ $"/bl:{paths.Binlog}" ]
            return
                AuthorizedInvocation
                    { Operation = VerificationOperation.Analyze
                      Executable = executable
                      WorkspaceRoot = authorized.WorkspaceRoot
                      Arguments = arguments
                      Stdin = ""
                      Environment =
                          if options.Baseline.IsSome then Map.ofList [ "CustomAfterMicrosoftCommonTargets", baselineTargets ]
                          else Map.empty
                      Timeout = timeout
                      AuthorizedPath = authorized }
        }

    let test workspaceRoot (dotnetHost: string) budgets (options: TestOptions) (paths: ArtifactPaths) =
        result {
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
                @ (filter
                   |> Option.map (fun value -> [ "--filter"; value ])
                   |> Option.defaultValue [])
                @ [ "--results-directory"
                    paths.Directory
                    "--logger"
                    $"trx;LogFileName={Path.GetFileName paths.Trx}" ]

            return
                AuthorizedInvocation
                    { Operation = VerificationOperation.Test
                      Executable = executable
                      WorkspaceRoot = authorized.WorkspaceRoot
                      Arguments = arguments
                      Stdin = ""
                      Environment = Map.empty
                      Timeout = timeout
                      AuthorizedPath = authorized }
        }

    let run workspaceRoot (dotnetHost: string) budgets (options: RunOptions) (_paths: ArtifactPaths) =
        result {
            let! authorized = PathAuthorization.authorize VerificationOperation.Run workspaceRoot (Some options.File)
            let! executable = AuthorizedInvocation.validateInjectedHost authorized.WorkspaceRoot dotnetHost
            let! timeout = Budgets.validateTimeout budgets (Some (options.Timeout |> Option.defaultValue (TimeSpan.FromMinutes 3.0)))
            let file = authorized.Target.Value
            let isScript = String.Equals(Path.GetExtension file, ".fsx", StringComparison.OrdinalIgnoreCase)
            if options.Args.Length > 32 || options.Args |> List.exists (fun arg -> isNull arg || arg.Length > 1024 || arg.IndexOf('\u0000') >= 0) then
                return! Error(InvalidInput "args must contain at most 32 strings of at most 1024 characters without NUL")
            elif isNull options.Stdin || options.Stdin.Length > 65536 then
                return! Error(InvalidInput "stdin must be at most 65536 characters")
            elif options.Environment.Count > 32
                 || options.Environment |> Map.exists (fun name value ->
                     String.IsNullOrEmpty name || name.Length > 256 || name.IndexOfAny([| '='; '\u0000' |]) >= 0
                     || isNull value || value.Length > 32768 || value.IndexOf('\u0000') >= 0) then
                return! Error(InvalidInput "environment must contain at most 32 entries with valid names of at most 256 characters and values of at most 32768 characters without NUL")
            elif isScript && options.NoCache then
                return! Error(InvalidInput "noCache is only supported for .cs files")
            else
                let arguments =
                    if isScript then [ "fsi"; "--exec"; file; "--" ] @ options.Args
                    else [ "run"; "--file"; file ] @ (if options.NoCache then [ "--no-cache" ] else []) @ [ "--" ] @ options.Args
                return
                    AuthorizedInvocation
                        { Operation = VerificationOperation.Run
                          Executable = executable
                          WorkspaceRoot = authorized.WorkspaceRoot
                          Arguments = arguments
                          Stdin = options.Stdin
                          Environment = options.Environment
                          Timeout = timeout
                          AuthorizedPath = authorized }
        }
