namespace Mcp.Dotnet

open System
open System.IO
open System.Security.Cryptography
open System.Text

type AuthorizedPath = {
    WorkspaceRoot: string
    Target: string option
    Operation: VerificationOperation
    FormatCheck: bool
}

module PathAuthorization =
    let comparison =
        if OperatingSystem.IsWindows() then
            StringComparison.OrdinalIgnoreCase
        else
            StringComparison.Ordinal

    let comparer = StringComparer.FromComparison comparison

    let private normalize (path: string) =
        let full = Path.GetFullPath path
        let root = Path.GetPathRoot full

        if not (isNull root) && full.Length > root.Length then
            full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        else
            full

    let relativePath root (path: string) =
        if String.IsNullOrWhiteSpace path then
            path
        else
            try
                let absolute =
                    if Path.IsPathRooted path then
                        Path.GetFullPath path
                    else
                        Path.GetFullPath(path, root)
                let relative = Path.GetRelativePath(root, absolute)
                if
                    Path.IsPathRooted relative
                    || relative = ".."
                    || relative.StartsWith(".." + string Path.DirectorySeparatorChar, StringComparison.Ordinal)
                then
                    path
                else
                    relative.Replace('\\', '/')
            with
            | :? ArgumentException -> path
            | :? NotSupportedException -> path
            | :? PathTooLongException -> path

    let private within (root: string) (candidate: string) =
        let prefix =
            if Path.EndsInDirectorySeparator root then
                root
            else
                root + string Path.DirectorySeparatorChar

        candidate.Equals(root, comparison) || candidate.StartsWith(prefix, comparison)

    let private isNetworkPath (path: string) =
        path.StartsWith("\\\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)

    let private isReparse (path: string) =
        try
            (File.GetAttributes path).HasFlag FileAttributes.ReparsePoint
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> false
        | :? UnauthorizedAccessException -> true

    let workspaceNamespace (canonicalWorkspace: string) : string =
        // Windows treats case variants as one workspace identity.
        let identity =
            if OperatingSystem.IsWindows() then
                canonicalWorkspace.ToLowerInvariant()
            else
                canonicalWorkspace

        SHA256.HashData(Encoding.UTF8.GetBytes identity) |> Convert.ToHexStringLower

    let private validateAncestors containmentRoot target =
        let mutable current =
            if File.Exists target then
                DirectoryInfo(target).Parent
            else
                DirectoryInfo target

        let mutable failure = None

        while failure.IsNone && not (isNull current) do
            let currentPath = normalize current.FullName

            match containmentRoot with
            | Some root when not (within root currentPath) -> failure <- Some(UnauthorizedPath "target ancestor is outside the trusted workspace")
            | _ when isReparse currentPath -> failure <- Some(UnauthorizedPath "target or an ancestor is a reparse point")
            | Some root when currentPath.Equals(root, comparison) -> current <- null
            | _ -> current <- current.Parent

        match failure with
        | Some error -> Error error
        | None -> Ok()

    let validateWorkspace workspaceRoot : Result<string, VerificationError> =
        try
            if String.IsNullOrWhiteSpace workspaceRoot then
                Error(InvalidInput "workspace root must be non-empty")
            else
                let root = normalize workspaceRoot

                if not (Directory.Exists root) then
                    Error(UnauthorizedPath "trusted workspace does not exist")
                elif isReparse root then
                    Error(UnauthorizedPath "trusted workspace must not be a reparse point")
                else
                    Ok root
        with
        | :? IOException as error -> Error(InvalidInput $"workspace root is invalid: {error.Message}")
        | :? UnauthorizedAccessException as error -> Error(InvalidInput $"workspace root is invalid: {error.Message}")
        | :? ArgumentException as error -> Error(InvalidInput $"workspace root is invalid: {error.Message}")
        | :? NotSupportedException as error -> Error(InvalidInput $"workspace root is invalid: {error.Message}")

    let validateArtifactRoot workspaceRoot artifactRoot : Result<string, VerificationError> =
        try
            result {
                let! root = validateWorkspace workspaceRoot

                if String.IsNullOrWhiteSpace artifactRoot then
                    return! Error(InvalidInput "artifact root must be non-empty")
                elif artifactRoot.IndexOf('\u0000') >= 0 then
                    return! Error(InvalidInput "artifact root contains an invalid character")
                elif not (Path.IsPathFullyQualified artifactRoot) then
                    return! Error(UnauthorizedPath "artifact root must be an absolute path")
                elif OperatingSystem.IsWindows() && isNetworkPath artifactRoot then
                    return! Error(UnauthorizedPath "artifact root must be a local path")
                else
                    let normalized = normalize artifactRoot

                    if within root normalized then
                        return! Error(UnauthorizedPath "artifact root must be outside the trusted workspace")
                    elif File.Exists normalized then
                        return! Error(UnauthorizedPath "artifact root must be a directory")
                    else
                        // Reject missing paths below junctions before creating the root.
                        do! validateAncestors None normalized
                        return normalized
            }
        with
        | :? IOException as error -> Error(InvalidInput $"artifact root is invalid: {error.Message}")
        | :? UnauthorizedAccessException as error -> Error(InvalidInput $"artifact root is invalid: {error.Message}")
        | :? ArgumentException as error -> Error(InvalidInput $"artifact root is invalid: {error.Message}")
        | :? NotSupportedException as error -> Error(InvalidInput $"artifact root is invalid: {error.Message}")

    let ensureArtifactRoot (artifactRoot: string) : Result<unit, VerificationError> =
        try
            result {
                let normalized = normalize artifactRoot

                if File.Exists normalized then
                    return! Error(UnauthorizedPath "artifact root must be a directory")
                else
                    // Recheck ancestors to prevent a newly added reparse point redirecting creation.
                    do! validateAncestors None normalized
                    Directory.CreateDirectory normalized |> ignore
                    do! validateAncestors None normalized
                    return ()
            }
        with
        | :? IOException as error -> Error(ArtifactFailure $"artifact root could not be created: {error.Message}")
        | :? UnauthorizedAccessException as error -> Error(ArtifactFailure $"artifact root could not be created: {error.Message}")

    let private authorizeTarget formatCheck operation root value : Result<AuthorizedPath, VerificationError> =
        try
            result {
                if String.IsNullOrWhiteSpace value then
                    return! Error(InvalidInput "target must be non-empty when supplied")
                elif Path.IsPathRooted value then
                    return! Error(UnauthorizedPath "target must be relative to the trusted workspace")
                elif value.IndexOf('\u0000') >= 0 then
                    return! Error(InvalidInput "target contains an invalid character")
                else
                    let fullTarget = normalize (Path.Combine(root, value))
                    let extension = Path.GetExtension fullTarget

                    let allowedExtension =
                        (if operation = VerificationOperation.Run then
                             [ ".cs"; ".fsx" ]
                         elif operation = VerificationOperation.Analyze then
                             [ ".sln"; ".slnx"; ".csproj"; ".fsproj"; ".vbproj"; ".cs"; ".fsx" ]
                             @ (if formatCheck then [ ".fs" ] else [])
                         else
                             [ ".sln"; ".slnx"; ".csproj"; ".fsproj"; ".vbproj" ])
                        |> List.exists (fun item -> item.Equals(extension, StringComparison.OrdinalIgnoreCase))

                    if not allowedExtension then
                        return!
                            Error(
                                InvalidInput(
                                    if operation = VerificationOperation.Run then
                                        "file must be a .cs or .fsx file"
                                    elif operation = VerificationOperation.Analyze then
                                        "target must be a .NET project, solution, .cs or .fsx file"
                                    else
                                        "target must be a .NET project or solution file"
                                )
                            )
                    elif not (within root fullTarget) then
                        return! Error(UnauthorizedPath "target is outside the trusted workspace")
                    elif not (File.Exists fullTarget) || Directory.Exists fullTarget then
                        return! Error(UnauthorizedPath "target file does not exist")
                    elif isReparse fullTarget then
                        return! Error(UnauthorizedPath "target must not be a reparse point")
                    else
                        do! validateAncestors (Some root) fullTarget

                        return {
                            WorkspaceRoot = root
                            Target = Some fullTarget
                            Operation = operation
                            FormatCheck = formatCheck
                        }
            }
        with
        | :? IOException as error -> Error(InvalidInput $"target is invalid: {error.Message}")
        | :? UnauthorizedAccessException as error -> Error(InvalidInput $"target is invalid: {error.Message}")
        | :? ArgumentException as error -> Error(InvalidInput $"target is invalid: {error.Message}")
        | :? NotSupportedException as error -> Error(InvalidInput $"target is invalid: {error.Message}")

    let internal validateWorkspaceFile root value =
        try
            let full = normalize (Path.Combine(root, value))
            not (Path.IsPathRooted value)
            && within root full
            && File.Exists full
            && not (Directory.Exists full)
            && not (isReparse full)
            && Result.isOk (validateAncestors (Some root) full)
        with
        | :? IOException
        | :? UnauthorizedAccessException
        | :? ArgumentException
        | :? NotSupportedException -> false

    let internal validateWorkspaceDirectory root value =
        try
            let full = normalize (Path.Combine(root, value))
            not (String.IsNullOrWhiteSpace value)
            && not (Path.IsPathRooted value)
            && within root full
            && Directory.Exists full
            && not (isReparse full)
            && Result.isOk (validateAncestors (Some root) full)
        with
        | :? IOException
        | :? UnauthorizedAccessException
        | :? ArgumentException
        | :? NotSupportedException -> false

    let private authorizeWith formatCheck operation workspaceRoot target : Result<AuthorizedPath, VerificationError> = result {
        let! root = validateWorkspace workspaceRoot

        match target with
        | None when operation = VerificationOperation.Run -> return! Error(InvalidInput "file is required")
        | None ->
            return {
                WorkspaceRoot = root
                Target = None
                Operation = operation
                FormatCheck = formatCheck
            }
        | Some value -> return! authorizeTarget formatCheck operation root value
    }

    let authorize operation workspaceRoot target = authorizeWith false operation workspaceRoot target

    /// The format check of analyze additionally accepts .fs targets.
    let authorizeFormat workspaceRoot target = authorizeWith true VerificationOperation.Analyze workspaceRoot target

    let revalidate authorized =
        let target =
            authorized.Target |> Option.map (fun path -> Path.GetRelativePath(authorized.WorkspaceRoot, path))

        authorizeWith authorized.FormatCheck authorized.Operation authorized.WorkspaceRoot target
        |> Result.bind (fun current ->
            if current = authorized then
                Ok()
            else
                Error(UnauthorizedPath "authorized workspace or target changed before launch"))
