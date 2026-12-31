module internal WorkflowGit

open System
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.Text
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks
open Common.CE
open Workflow

module private Code =
    let failed = "CHECKLIST_GIT_FAILED"
    let timeout = "CHECKLIST_GIT_TIMEOUT"
    let unavailable = "CHECKLIST_GIT_UNAVAILABLE"
    let notRepository = "CHECKLIST_NOT_REPOSITORY"
    let outputTooLarge = "CHECKLIST_OUTPUT_TOO_LARGE"
    let ambiguous = "CHECKLIST_AMBIGUOUS"

module private Limit =
    let callTimeout = TimeSpan.FromSeconds 30.0
    let cloneTimeout = TimeSpan.FromMinutes 10.0
    let output = 32 * 1024 * 1024
    let reviewPatch = 64 * 1024
    let diagnosticsRead = 16 * 1024
    let diagnosticsShown = 300
    let readChunk = 8192
    let hashBatchCharacters = 24000
    let hashBatchCount = 200
    let observationDeadline = TimeSpan.FromSeconds 90.0

module private Mode =
    let regular = "100644"
    let executable = "100755"
    let link = "120000"

module private Arg =
    let common = [ "--no-pager"; "-c"; "core.fsmonitor=false" ]
    let hardening = common @ [ "--literal-pathspecs" ]
    let topLevel = [ "rev-parse"; "--show-toplevel" ]
    let hashFiles = [ "hash-object"; "--no-filters"; "--" ]
    let hashFilesStored = [ "hash-object"; "-w"; "--no-filters"; "--" ]
    let hashStdin = [ "hash-object"; "--no-filters"; "--stdin" ]

module private Env =
    let pathVariable = "PATH"
    let scrubbedPrefix = "GIT_"
    let indexFile = "GIT_INDEX_FILE"
    let fixedValues = [ "GIT_OPTIONAL_LOCKS", "0"; "GIT_NO_LAZY_FETCH", "1"; "GIT_TERMINAL_PROMPT", "0" ]

let private gitDirectory = RepositoryLayout.gitDirectory
let private absent = "absent"

type private ProcessOutcome = { ExitCode: int; Output: byte array; Truncated: bool; Diagnostics: string }

// The deadline bounds a whole observation; the per-call limit still applies within it.
// IndexFile redirects Git to an isolated index; it is the only GIT_* value a child receives besides the fixed ones.
type private Repository = {
    Executable: string
    Root: string
    Deadline: DateTimeOffset option
    IndexFile: string option
}

type private Leaf =
    | Missing
    | Link of target: string
    | Regular of executable: bool

let private fail code (message: string) : Result<'a, RuntimeError> = Error(codedTransition code message)

let private identitySeparator = ':'
let private objectIdentity (mode: string) (oid: string) = $"{mode}{identitySeparator}{oid}"

let private text (bytes: byte array) = Encoding.UTF8.GetString bytes

let private trimmed (bytes: byte array) = (text bytes).Trim()

let private splitNul (bytes: byte array) =
    (text bytes).Split('\000', StringSplitOptions.RemoveEmptyEntries) |> Array.toList

// Only absolute PATH entries are searched, so a planted executable in the working directory is never used.
let private resolveGit () : string option =
    let names = if OperatingSystem.IsWindows() then [ "git.exe" ] else [ "git" ]

    (Environment.GetEnvironmentVariable Env.pathVariable |> Option.ofObj |> Option.defaultValue "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
    |> Seq.collect (fun directory -> names |> Seq.map (fun name -> directory.Trim('"'), name))
    |> Seq.tryPick (fun (directory, name) ->
        try
            if Path.IsPathRooted directory then
                let candidate = Path.GetFullPath(Path.Combine(directory, name))
                if File.Exists candidate then Some candidate else None
            else
                None
        with
        | :? ArgumentException
        | :? NotSupportedException
        | :? IOException -> None)

// Scrubbing every GIT_* variable stops an inherited GIT_DIR, index or config override from redirecting the observation.
let private configureEnvironment (indexFile: string option) (info: ProcessStartInfo) =
    info.Environment.Keys
    |> Seq.toList
    |> List.filter (fun key -> key.StartsWith(Env.scrubbedPrefix, StringComparison.OrdinalIgnoreCase))
    |> List.iter (fun key -> info.Environment.Remove key |> ignore)

    Env.fixedValues |> List.iter (fun (name, value) -> info.Environment[name] <- value)
    indexFile |> Option.iter (fun path -> info.Environment[Env.indexFile] <- path)

// Draining continues past the limit so a chatty child can never block on a full pipe.
let private drain (stream: Stream) (limit: int) : Task<byte array * bool> = task {
    use buffer = new MemoryStream()
    let chunk = Array.zeroCreate<byte> Limit.readChunk
    let mutable truncated = false
    let mutable reading = true

    try
        while reading do
            let! read = stream.ReadAsync(chunk, 0, chunk.Length)

            if read = 0 then reading <- false
            elif buffer.Length + int64 read > int64 limit then truncated <- true
            else buffer.Write(chunk, 0, read)
    with :? IOException ->
        ()

    return buffer.ToArray(), truncated
}

let private feed (writer: StreamWriter) (input: byte array) : Task =
    task {
        try
            if input.Length > 0 then
                do! writer.BaseStream.WriteAsync(input, 0, input.Length)

            writer.Close()
        with :? IOException ->
            ()
    }
    :> Task

let private runProcess
    (executable: string)
    (root: string)
    (deadline: DateTimeOffset option)
    (indexFile: string option)
    (callTimeout: TimeSpan)
    (outputLimit: int)
    (arguments: string list)
    (input: byte array)
    (token: CancellationToken)
    : Task<Result<ProcessOutcome, RuntimeError>> = task {
    let allowed =
        match deadline with
        | Some limit -> min callTimeout (limit - DateTimeOffset.UtcNow)
        | None -> callTimeout

    let info =
        ProcessStartInfo(
            executable,
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        )

    configureEnvironment indexFile info
    arguments |> List.iter info.ArgumentList.Add
    use child = new Process(StartInfo = info)

    let terminate () =
        try
            if not child.HasExited then
                child.Kill true
        with
        | :? InvalidOperationException
        | :? Win32Exception
        | :? NotSupportedException -> ()

    try
        if allowed <= TimeSpan.Zero then
            return fail Code.timeout "the observation exceeded its time limit"
        elif not (child.Start()) then
            return fail Code.failed "git could not be started"
        else
            use limit = CancellationTokenSource.CreateLinkedTokenSource token
            limit.CancelAfter allowed
            use registration = limit.Token.Register(fun () -> terminate ())
            let outputTask = drain child.StandardOutput.BaseStream outputLimit
            let errorTask = drain child.StandardError.BaseStream Limit.diagnosticsRead
            let inputTask = feed child.StandardInput input

            try
                do! child.WaitForExitAsync limit.Token
            with :? OperationCanceledException ->
                terminate ()
                do! child.WaitForExitAsync CancellationToken.None

            let! output, truncated = outputTask
            let! diagnostics, _ = errorTask
            do! inputTask

            if token.IsCancellationRequested then
                return raise (OperationCanceledException token)
            elif limit.IsCancellationRequested then
                return fail Code.timeout "a git command exceeded its time limit"
            else
                let shown = trimmed diagnostics

                return
                    Ok {
                        ExitCode = child.ExitCode
                        Output = output
                        Truncated = truncated
                        Diagnostics = shown.Substring(0, min shown.Length Limit.diagnosticsShown)
                    }
    with
    | :? Win32Exception
    | :? IOException
    | :? InvalidOperationException as error -> return fail Code.failed error.Message
}

let private gitWithTimeoutBounded
    (callTimeout: TimeSpan)
    (outputLimit: int)
    (flags: string list)
    (repository: Repository)
    (arguments: string list)
    (input: byte array)
    = async {
    let! token = Async.CancellationToken

    return!
        Async.AwaitTask(
            runProcess repository.Executable repository.Root repository.Deadline repository.IndexFile callTimeout outputLimit (flags @ arguments) input token
        )
}

let private gitWithTimeout callTimeout = gitWithTimeoutBounded callTimeout Limit.output

let private gitWith = gitWithTimeout Limit.callTimeout

let private git = gitWith Arg.hardening

// Succeeds only for exit code zero within the output bound.
let private runWithLimit (outputLimit: int) (flags: string list) (repository: Repository) (arguments: string list) (input: byte array) = asyncResult {
    let! outcome = gitWithTimeoutBounded Limit.callTimeout outputLimit flags repository arguments input
    let command = List.head arguments

    if outcome.Truncated then
        return! fail Code.outputTooLarge $"git {command} produced more output than the bound allows"
    elif outcome.ExitCode <> 0 then
        return! fail Code.failed $"git {command} exited {outcome.ExitCode}: {outcome.Diagnostics}"
    else
        return outcome.Output
}

let private runWith = runWithLimit Limit.output

let private run = runWith Arg.hardening

let private hashObject (repository: Repository) (arguments: string list) (input: byte array) = asyncResult {
    let! output = run repository arguments input
    return trimmed output
}

let private normalizePath (value: string) =
    Path.GetFullPath(value.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

let private pathComparison =
    if OperatingSystem.IsWindows() then
        StringComparison.OrdinalIgnoreCase
    else
        StringComparison.Ordinal

let private openRepositoryWithin (root: string) (deadline: DateTimeOffset option) : Async<Result<Repository, RuntimeError>> = asyncResult {
    let! executable =
        resolveGit ()
        |> Option.map Ok
        |> Option.defaultValue (fail Code.unavailable "git was not found on an absolute PATH entry")

    let repository = { Executable = executable; Root = root; Deadline = deadline; IndexFile = None }
    let! outcome = git repository Arg.topLevel [||]

    if outcome.ExitCode <> 0 then
        return! fail Code.notRepository $"the project root is not inside a Git working tree: {outcome.Diagnostics}"
    elif not (String.Equals(normalizePath (text outcome.Output), normalizePath root, pathComparison)) then
        return! fail Code.notRepository "the project root is not the repository top level"
    else
        return repository
}

let private openRepository (root: string) = openRepositoryWithin root None

let private validRelativePath (path: string) =
    not (String.IsNullOrEmpty path)
    && not (Path.IsPathRooted path)
    && not (path |> Seq.exists Char.IsControl)
    && not (
        path.Split('/')
        |> Array.exists (fun segment ->
            segment = ""
            || segment = "."
            || segment = ".."
            || String.Equals(segment, gitDirectory, StringComparison.OrdinalIgnoreCase))
    )

let rec private crossesLink (current: string) (segments: string list) =
    match segments with
    | []
    | [ _ ] -> false
    | segment :: rest ->
        let next = Path.Combine(current, segment)

        let attributes =
            try
                Some(File.GetAttributes next)
            with
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> None

        match attributes with
        | None -> false
        | Some value -> value.HasFlag FileAttributes.ReparsePoint || crossesLink next rest

let private classify (root: string) (relative: string) : Result<Leaf, RuntimeError> =
    let full = Path.Combine(root, relative)
    let uninspectable (message: string) = fail Code.ambiguous $"'{relative}' could not be inspected: {message}"

    try
        let attributes = File.GetAttributes full

        if attributes.HasFlag FileAttributes.ReparsePoint then
            match FileInfo(full).LinkTarget with
            | null -> fail Code.ambiguous $"'{relative}' is an unreadable reparse point"
            | target -> Ok(Link target)
        elif attributes.HasFlag FileAttributes.Directory then
            fail Code.ambiguous $"'{relative}' is a directory (nested repository or file type change)"
        elif OperatingSystem.IsWindows() then
            Ok(Regular false)
        else
            Ok(Regular((File.GetUnixFileMode full &&& UnixFileMode.UserExecute) = UnixFileMode.UserExecute))
    with
    | :? FileNotFoundException
    | :? DirectoryNotFoundException -> Ok Missing
    | :? IOException as error -> uninspectable error.Message
    | :? UnauthorizedAccessException as error -> uninspectable error.Message

let private batches (paths: string list) : string list list =
    let finish (current: string list) = if current.IsEmpty then [] else [ List.rev current ]

    let rec split (remaining: string list) (current: string list) (size: int) (acc: string list list) =
        match remaining with
        | [] -> List.rev (finish current @ acc)
        | path :: rest ->
            let full = size + path.Length > Limit.hashBatchCharacters || current.Length >= Limit.hashBatchCount

            if not current.IsEmpty && full then
                split remaining [] 0 (finish current @ acc)
            else
                split rest (path :: current) (size + path.Length + 1) acc

    split paths [] 0 []

// Runs steps in order and stops at the first failure.
let private traverse (step: 'a -> Async<Result<'b, RuntimeError>>) (items: 'a list) : Async<Result<'b list, RuntimeError>> = asyncResult {
    let! reversed =
        items
        |> List.fold
            (fun collected item -> asyncResult {
                let! earlier = collected
                let! next = step item
                return next :: earlier
            })
            (asyncResult { return [] })

    return List.rev reversed
}

// Object ids are requested for the bytes on disk with filters disabled, in argument order.
let private hashPathsWith (command: string list) (repository: Repository) (paths: string list) : Async<Result<(string * string) list, RuntimeError>> =
    let hashBatch (batch: string list) = asyncResult {
        let! output = run repository (command @ batch) [||]
        let oids =
            (text output).Split('\n', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)

        if oids.Length <> batch.Length then
            return! fail Code.failed "git hash-object returned an unexpected number of object ids"
        else
            return List.zip batch (Array.toList oids)
    }

    asyncResult {
        let! hashed = traverse hashBatch (batches paths)
        return List.concat hashed
    }

let private hashPaths = hashPathsWith Arg.hashFiles

let private hashPathsStored = hashPathsWith Arg.hashFilesStored

let private hashLinkTarget (repository: Repository) (target: string) =
    hashObject repository Arg.hashStdin (Encoding.UTF8.GetBytes(target.Replace('\\', '/')))

let private inspect (repository: Repository) (path: string) =
    if not (validRelativePath path) then
        fail Code.ambiguous $"'{path}' is not a safe repository-relative path"
    elif crossesLink repository.Root (path.Split('/') |> Array.toList) then
        fail Code.ambiguous $"'{path}' crosses a symbolic link or junction"
    else
        classify repository.Root path |> Result.map (fun leaf -> path, leaf)

let private regularMode (executable: bool) = if executable then Mode.executable else Mode.regular

// Content identity per inspected leaf; links are hashed by target text and never followed.
let private identifyLeaves
    (hash: Repository -> string list -> Async<Result<(string * string) list, RuntimeError>>)
    (repository: Repository)
    (leaves: (string * Leaf) list)
    : Async<Result<Map<string, string>, RuntimeError>> = asyncResult {
    let regulars =
        leaves
        |> List.choose (function
            | path, Regular executable -> Some(path, regularMode executable)
            | _ -> None)

    let modes = Map.ofList regulars
    let! hashed = hash repository (List.map fst regulars)
    let regularIdentities = hashed |> List.map (fun (path, oid) -> path, objectIdentity modes[path] oid)

    let! linkIdentities =
        leaves
        |> List.choose (function
            | path, Link target -> Some(path, target)
            | _ -> None)
        |> traverse (fun (path, target) -> asyncResult {
            let! oid = hashLinkTarget repository target
            return path, objectIdentity Mode.link oid
        })

    let missing =
        leaves
        |> List.choose (function
            | path, Missing -> Some(path, absent)
            | _ -> None)

    return Map.ofList (regularIdentities @ linkIdentities @ missing)
}

let private identify (repository: Repository) (paths: string list) : Async<Result<Map<string, string>, RuntimeError>> = asyncResult {
    let! leaves = paths |> List.map (inspect repository) |> collectResults
    return! identifyLeaves hashPaths repository leaves
}

// Change tracking has no link identity: a link leaf is ambiguous, never hashed by target text.
let private inspectFiles (repository: Repository) (paths: string list) : Result<(string * Leaf) list, RuntimeError> =
    paths
    |> List.map (inspect repository)
    |> collectResults
    |> Result.bind (fun leaves ->
        match
            leaves
            |> List.tryPick (function
                | path, Link _ -> Some path
                | _ -> None)
        with
        | Some path -> fail Code.ambiguous $"'{path}' is a symbolic link or junction"
        | None -> Ok leaves)

let private identifyFiles
    (hash: Repository -> string list -> Async<Result<(string * string) list, RuntimeError>>)
    (repository: Repository)
    (paths: string list)
    : Async<Result<Map<string, string>, RuntimeError>> = asyncResult {
    let! leaves = inspectFiles repository paths
    return! identifyLeaves hash repository leaves
}

let private identifyPaths (repository: Repository) (paths: string list) : Async<Result<FileIdentity list, RuntimeError>> = asyncResult {
    let! identities = identify repository paths

    return paths |> List.map (fun path -> ({ Path = path; ContentId = identities[path] }: FileIdentity))
}

module private ChangeArg =
    let indexStage = [ "ls-files"; "--stage"; "-z"; "--" ]
    let headTree = [ "ls-tree"; "-r"; "-z" ]

    let diff = [
        "diff"
        "--raw"
        "-z"
        "--no-abbrev"
        "--no-renames"
        "--no-ext-diff"
        "--no-textconv"
        "--ignore-submodules=none"
    ]

    let status = [ "status"; "--porcelain=v2"; "-z"; "--no-renames"; "--ignore-submodules=none" ]
    let headCommit = [ "rev-parse"; "--verify"; "--quiet"; "--end-of-options"; "HEAD^{commit}" ]
    let untracked = [ "ls-files"; "--others"; "--exclude-standard"; "-z" ]
    let indexEntries = [ "ls-files"; "-v"; "-z" ]
    let excludeMagic = ":(exclude,literal)"

let private objectIdPattern = Regex("^([0-9a-f]{40}|[0-9a-f]{64})$", RegexOptions.CultureInvariant)

let private invalidBaseRef (message: string) : Result<'a, RuntimeError> = Error(codedInput ChangesCodes.invalidBaseRef message)

// Returns the base commit the new branch starts from.
let cloneRepository (url: string) (clonePath: string) (branch: string) (baseBranch: string option) : Async<Result<string, RuntimeError>> = asyncResult {
    if
        String.IsNullOrWhiteSpace url
        || String.IsNullOrWhiteSpace clonePath
        || not (Path.IsPathFullyQualified clonePath)
        || String.IsNullOrWhiteSpace branch
    then
        return! fail Code.ambiguous "clone requires a URL, an absolute path, and a branch"

    let! path, parent =
        try
            let path = normalizePath clonePath
            let parent = Path.GetDirectoryName path
            if String.IsNullOrWhiteSpace parent then
                fail Code.ambiguous "clone path must have a parent"
            else
                Ok(path, parent)
        with
        | :? ArgumentException as error -> fail Code.ambiguous error.Message
        | :? NotSupportedException as error -> fail Code.ambiguous error.Message
        | :? PathTooLongException as error -> fail Code.ambiguous error.Message

    let! _ =
        try
            let exists =
                try
                    File.GetAttributes path |> ignore
                    true
                with
                | :? FileNotFoundException
                | :? DirectoryNotFoundException -> false

            if exists then
                fail Code.ambiguous "clone path already exists"
            else
                Directory.CreateDirectory parent |> ignore
                Ok()
        with
        | :? IOException as error -> fail Code.ambiguous error.Message
        | :? UnauthorizedAccessException as error -> fail Code.ambiguous error.Message

    let! executable =
        resolveGit ()
        |> Option.map Ok
        |> Option.defaultValue (fail Code.unavailable "git was not found on an absolute PATH entry")

    let parentRepository = { Executable = executable; Root = parent; Deadline = None; IndexFile = None }
    // Cloning may transfer a full repository and needs more time than local Git calls.
    let! outcome =
        gitWithTimeout Limit.cloneTimeout Arg.common parentRepository [ "clone"; "--no-recurse-submodules"; "--origin"; "origin"; "--"; url; path ] [||]

    if outcome.Truncated then
        return! fail Code.outputTooLarge "git clone produced more output than the bound allows"
    elif outcome.ExitCode <> 0 then
        return! fail Code.failed $"git clone exited {outcome.ExitCode}"

    let! repository = openRepositoryWithin path None
    let! _ = run repository [ "check-ref-format"; "refs/heads/" + branch ] [||]
    let! reference = asyncResult {
        match baseBranch with
        | Some name ->
            if String.IsNullOrWhiteSpace name then
                return! invalidBaseRef "baseBranch must be a literal branch name"
            let! checkedName = git repository [ "check-ref-format"; "--branch"; name ] [||]
            if checkedName.ExitCode <> 0 || trimmed checkedName.Output <> name then
                return! invalidBaseRef "baseBranch must be a literal branch name"
            return "refs/remotes/origin/" + name
        | None -> return "refs/remotes/origin/HEAD"
    }
    // A missing branch is a caller error, so a failed lookup is not reported as a Git failure.
    let! baseOutput =
        git repository [ "rev-parse"; "--verify"; "--quiet"; "--end-of-options"; reference + "^{commit}" ] [||]
    let baseCommit = trimmed baseOutput.Output

    if baseOutput.ExitCode <> 0 || not (objectIdPattern.IsMatch baseCommit) then
        return! invalidBaseRef $"base branch {reference} does not resolve to a commit"

    let! _ = run repository [ "switch"; "--no-track"; "-c"; branch; baseCommit ] [||]
    return baseCommit
}

let private gitlinkMode = "160000"

// Fails closed on any path Git did not report as valid UTF-8 instead of replacing characters.
let private strictUtf8 = UTF8Encoding(false, true)

let private strictTokens (bytes: byte array) : Result<string list, RuntimeError> =
    try
        Ok((strictUtf8.GetString bytes).Split('\000', StringSplitOptions.RemoveEmptyEntries) |> Array.toList)
    with :? DecoderFallbackException ->
        fail Code.ambiguous "git reported a path that is not valid UTF-8"

// Change-tracking failures use CHANGES_* codes; the shared Git helpers keep emitting CHECKLIST_* for checklists.
let private changeBoundary (outcome: Result<'a, RuntimeError>) : Result<'a, RuntimeError> =
    let mapped = [
        Code.failed, ChangesCodes.gitFailed
        Code.timeout, ChangesCodes.gitTimeout
        Code.unavailable, ChangesCodes.gitUnavailable
        Code.notRepository, ChangesCodes.notRepository
        Code.outputTooLarge, ChangesCodes.outputTooLarge
        Code.ambiguous, ChangesCodes.ambiguous
    ]

    match outcome with
    | Error(InvalidTransition message) ->
        match
            mapped
            |> List.tryFind (fun (checklist, _) -> message.StartsWith(checklist + ":", StringComparison.Ordinal))
        with
        | Some(checklist, changes) -> Error(InvalidTransition(changes + message.Substring checklist.Length))
        | None -> outcome
    | _ -> outcome

// Raw diff records are ":<src mode> <dst mode> <src oid> <dst oid> <status>" followed by the path.
let private parseRawDiff (bytes: byte array) : Result<string list, RuntimeError> =
    let rec parse (tokens: string list) (paths: string list) =
        match tokens with
        | [] -> Ok(List.rev paths)
        | header :: path :: rest when header.StartsWith(':') ->
            let fields = header.Substring(1).Split(' ')

            if fields.Length <> 5 || fields[4].Length <> 1 then
                fail Code.ambiguous "unexpected git diff output"
            elif fields[0] = gitlinkMode || fields[1] = gitlinkMode then
                fail Code.ambiguous $"'{path}' is a submodule (gitlink) change"
            elif fields[4] = "U" then
                fail Code.ambiguous $"'{path}' is unmerged"
            else
                parse rest (path :: paths)
        | _ -> fail Code.ambiguous "unexpected git diff output"

    strictTokens bytes |> Result.bind (fun tokens -> parse tokens [])

type private StatusEntry = { StatusPath: string; Problem: string option }

// Status reports the index states a diff cannot: intent-to-add, unmerged and submodule entries.
let private parseStatus (bytes: byte array) : Result<StatusEntry list, RuntimeError> =
    let parseToken (token: string) =
        if token.StartsWith("1 ", StringComparison.Ordinal) then
            let fields = token.Split(' ', 9)

            if fields.Length <> 9 then
                fail Code.ambiguous "unexpected git status output"
            else
                let problem =
                    if
                        fields[2].StartsWith('S')
                        || fields[3] = gitlinkMode
                        || fields[4] = gitlinkMode
                        || fields[5] = gitlinkMode
                    then
                        Some "a submodule (gitlink) change"
                    elif fields[1] = ".A" then
                        Some "an intent-to-add entry"
                    else
                        None

                Ok { StatusPath = fields[8]; Problem = problem }
        elif token.StartsWith("u ", StringComparison.Ordinal) then
            let fields = token.Split(' ', 11)

            if fields.Length <> 11 then
                fail Code.ambiguous "unexpected git status output"
            else
                Ok { StatusPath = fields[10]; Problem = Some "an unmerged path" }
        elif token.StartsWith("? ", StringComparison.Ordinal) then
            Ok { StatusPath = token.Substring 2; Problem = None }
        else
            fail Code.ambiguous "unexpected git status output"

    strictTokens bytes |> Result.bind (List.map parseToken >> collectResults)

let private rejectStatusProblems (status: StatusEntry list) (paths: string list) : Result<unit, RuntimeError> =
    let relevant = Set.ofList paths

    match status |> List.tryFind (fun entry -> entry.Problem.IsSome && relevant.Contains entry.StatusPath) with
    | Some entry -> fail Code.ambiguous $"'{entry.StatusPath}' is {entry.Problem.Value}"
    | None -> Ok()

let private sortedOrdinal (values: string list) = values |> List.sortWith (fun left right -> String.CompareOrdinal(left, right))

// Index and tree listings are "<fields>\t<path>" records; only exact requested paths are parsed, so a
// directory-prefix match never decides the outcome.
let private listedIdentities
    (repository: Repository)
    (arguments: string list)
    (identityOf: string list -> Result<string, RuntimeError>)
    (paths: string list)
    : Async<Result<Map<string, string>, RuntimeError>> = asyncResult {
    let requested = Set.ofList paths
    let! outputs = batches paths |> traverse (fun batch -> run repository (arguments @ batch) [||])
    let! tokens = outputs |> List.map strictTokens |> collectResults

    let! found =
        tokens
        |> List.concat
        |> List.choose (fun token ->
            match token.IndexOf '\t' with
            | -1 -> Some(fail Code.ambiguous "unexpected git listing output")
            | split ->
                let path = token.Substring(split + 1)

                if requested.Contains path then
                    Some(
                        token.Substring(0, split).Split(' ')
                        |> Array.toList
                        |> identityOf
                        |> Result.map (fun identity -> path, identity)
                    )
                else
                    None)
        |> collectResults

    return Map.ofList found
}

let private identityOrAbsent (identities: Map<string, string>) (path: string) = identities |> Map.tryFind path |> Option.defaultValue absent

// Staged identity per path from the index; reads no working-tree content.
let private indexIdentities (repository: Repository) (paths: string list) : Async<Result<Map<string, string>, RuntimeError>> =
    let identityOf (fields: string list) =
        match fields with
        | [ mode; oid; "0" ] when mode <> gitlinkMode && objectIdPattern.IsMatch oid -> Ok(objectIdentity mode oid)
        | _ -> fail Code.ambiguous "unexpected git ls-files output, or a submodule or unmerged entry"

    listedIdentities repository ChangeArg.indexStage identityOf paths

// Committed identity per path at HEAD; an unborn HEAD holds nothing.
let private headIdentities (repository: Repository) (head: string option) (paths: string list) : Async<Result<Map<string, string>, RuntimeError>> =
    let identityOf (fields: string list) =
        match fields with
        | [ mode; "blob"; oid ] when mode <> gitlinkMode && objectIdPattern.IsMatch oid -> Ok(objectIdentity mode oid)
        | _ -> fail Code.ambiguous "unexpected git ls-tree output, or a submodule entry"

    match head with
    | Some oid -> listedIdentities repository (ChangeArg.headTree @ [ oid; "--" ]) identityOf paths
    | None -> async { return Ok Map.empty }

// Name-only: a hidden index flag can suppress Git's own change discovery, so the whole index is checked
// (anything but the H tag is ambiguous) before discovery runs. The tracked secret-like names it returns
// must be excluded from every call that inspects working-tree content.
let private trackedSecrets (repository: Repository) : Async<Result<string list, RuntimeError>> = asyncResult {
    let! output = run repository ChangeArg.indexEntries [||]
    let! tokens = strictTokens output

    match tokens |> List.tryFind (fun token -> not (token.StartsWith("H ", StringComparison.Ordinal))) with
    | Some token ->
        let path = if token.Length > 2 then token.Substring 2 else token
        return! fail Code.ambiguous $"'{path}' has an ambiguous index state (assume-unchanged, skip-worktree or unmerged)"
    | None ->
        return
            tokens
            |> List.map (fun token -> token.Substring 2)
            |> List.filter ChangePaths.secretLike
            |> List.distinct
            |> sortedOrdinal
}

// Exclusion needs pathspec magic, which the global literal setting disables; every element here is a literal path.
let private worktreePathspecs (secrets: string list) : Result<string list, RuntimeError> =
    let excludes = secrets |> List.map (fun path -> ChangeArg.excludeMagic + path)

    if (excludes |> List.sumBy (fun argument -> argument.Length + 3)) > Limit.hashBatchCharacters then
        fail Code.ambiguous "too many tracked secret-like paths to exclude from working-tree inspection"
    else
        Ok("." :: excludes)

let private headCommit (repository: Repository) : Async<Result<string option, RuntimeError>> = asyncResult {
    let! outcome = git repository ChangeArg.headCommit [||]
    let oid = trimmed outcome.Output

    if outcome.Truncated then
        return! fail Code.outputTooLarge "git rev-parse produced more output than the bound allows"
    elif outcome.ExitCode = 1 then
        return None
    elif outcome.ExitCode <> 0 || not (objectIdPattern.IsMatch oid) then
        return! fail Code.failed $"git rev-parse exited {outcome.ExitCode}: {outcome.Diagnostics}"
    else
        return Some oid
}

let private safeChangePath (path: string) = validRelativePath path && ChangePaths.safe path

let private unsafeDiscovered (paths: string list) = paths |> List.tryFind (fun path -> not (safeChangePath path))

let private exceedsBound (code: string) (bound: int) (what: string) (paths: string list) : Result<unit, RuntimeError> =
    if paths.Length > bound then
        Error(codedTransition code $"{what} has {paths.Length} paths; the limit is {bound}")
    else
        Ok()

// The hash function decides whether candidate blobs are only identified or also stored.
let private observeWith
    (hash: Repository -> string list -> Async<Result<(string * string) list, RuntimeError>>)
    (repository: Repository)
    (baseline: ChangeBaseline)
    : Async<Result<ChangeObservation, RuntimeError>> = asyncResult {
    let baseOid = baseline.Base
    let! head = headCommit repository
    let! secrets = trackedSecrets repository
    let! pathspecs = worktreePathspecs secrets

    // Tree-to-tree and index-to-tree diffs read no working-tree content, so tracked secret names can still surface.
    let treeDiff (arguments: string list) = asyncResult {
        let! output = run repository (ChangeArg.diff @ arguments) [||]
        return! parseRawDiff output
    }

    let worktreeDiff (revisions: string list) = asyncResult {
        let! output = runWith Arg.common repository (ChangeArg.diff @ revisions @ [ "--" ] @ pathspecs) [||]
        return! parseRawDiff output
    }

    let! worktree = worktreeDiff [ baseOid ]
    let! staged = treeDiff [ "--cached"; baseOid; "--" ]

    let! committed =
        match head with
        | Some oid -> treeDiff [ baseOid; oid; "--" ]
        | None -> async { return Ok [] }

    let! unstagedTracked = worktreeDiff []
    let! headChangedTracked = worktreeDiff [ head |> Option.defaultValue baseOid ]
    let! untrackedOutput = run repository ChangeArg.untracked [||]
    let! untracked = strictTokens untrackedOutput
    let created = untracked
    let stagedSet = Set.ofList staged
    let committedSet = Set.ofList committed
    let unstagedSet = Set.ofList (unstagedTracked @ created)
    let headChangedSet = Set.ofList (headChangedTracked @ created)

    let discovered =
        Set.unionMany [ Set.ofList worktree; stagedSet; committedSet; unstagedSet; headChangedSet ]
        |> Set.filter (ChangePaths.runtimeState >> not)
        |> Set.toList

    let! ignored = asyncResult {
        if discovered.IsEmpty then
            return Set.empty
        else
            let input = Encoding.UTF8.GetBytes(String.concat "\000" discovered + "\000")
            let! outcome = gitWith Arg.common repository [ "check-ignore"; "--no-index"; "--stdin"; "-z" ] input
            if outcome.Truncated then
                return! fail Code.outputTooLarge "git check-ignore produced more output than the bound allows"
            elif outcome.ExitCode = 1 then
                return Set.empty
            elif outcome.ExitCode <> 0 then
                return! fail Code.failed $"git check-ignore exited {outcome.ExitCode}: {outcome.Diagnostics}"
            else
                let! paths = strictTokens outcome.Output
                return Set.ofList paths
    }
    let discovered = discovered |> List.filter (ignored.Contains >> not)
    let excluded, candidates = discovered |> List.partition ChangePaths.secretLike

    do! exceedsBound ChangesCodes.inventoryTooLarge ChangesRules.maxInventory "the change inventory" candidates

    match unsafeDiscovered candidates with
    | Some path -> return! fail Code.ambiguous $"'{path}' is not a safe repository-relative path"
    | None ->
        let! statusOutput =
            runWith Arg.common repository (ChangeArg.status @ [ "--untracked-files=no"; "--" ] @ pathspecs) [||]
        let! status = parseStatus statusOutput
        do! rejectStatusProblems status candidates
        let! identities = identifyFiles hash repository candidates
        let! indexed = indexIdentities repository candidates
        let! committedIds = headIdentities repository head candidates

        return {
            Changes =
                candidates
                |> List.map (fun path ->
                    ({
                        Identity = ({ Path = path; ContentId = identities[path] }: FileIdentity)
                        IndexId = identityOrAbsent indexed path
                        HeadId = identityOrAbsent committedIds path
                        Staged = stagedSet.Contains path
                        Committed = committedSet.Contains path
                        Unstaged = unstagedSet.Contains path
                        HeadChanged = headChangedSet.Contains path
                    }
                    : ObservedChange))
            Excluded = sortedOrdinal excluded
        }
}

let private observeChanges = observeWith hashPaths

module private SnapshotArg =
    let gitDirectory = [ "rev-parse"; "--absolute-git-dir" ]
    let seedIndex = [ "read-tree" ]
    let updateIndex = [ "update-index"; "-z"; "--index-info" ]
    let writeTree = [ "write-tree" ]
    let resolveRef = [ "rev-parse"; "--verify"; "--quiet"; "--end-of-options" ]
    let createRef = [ "update-ref"; "--no-deref" ]
    let objectType = [ "cat-file"; "-t" ]
    let removedMode = "0"

// An index entry per candidate: its working-tree mode and object id, or mode 0 to drop it from the seeded tree.
let private indexEntries (zeroOid: string) (changes: ObservedChange list) : Result<byte array, RuntimeError> =
    let entry (change: ObservedChange) =
        let identity = change.Identity.ContentId

        if identity = absent then
            Ok $"{SnapshotArg.removedMode} {zeroOid}\t{change.Identity.Path}\000"
        else
            match identity.Split identitySeparator with
            | [| mode; oid |] -> Ok $"{mode} {oid}\t{change.Identity.Path}\000"
            | _ -> fail Code.ambiguous $"'{change.Identity.Path}' has an unexpected content identity"

    changes
    |> List.map entry
    |> collectResults
    |> Result.map (String.concat "" >> Encoding.UTF8.GetBytes)

// The object id the ref points at directly, or None when the ref does not exist.
let private resolveSnapshotRef (repository: Repository) (reference: string) : Async<Result<string option, RuntimeError>> = asyncResult {
    let! existing = git repository (SnapshotArg.resolveRef @ [ reference ]) [||]

    if existing.Truncated then
        return! fail Code.outputTooLarge "git rev-parse produced more output than the bound allows"
    elif existing.ExitCode = 0 then
        return Some(trimmed existing.Output)
    elif existing.ExitCode = 1 then
        return None
    else
        return! fail Code.failed $"git rev-parse exited {existing.ExitCode}: {existing.Diagnostics}"
}

// The ref points directly at the tree and is created only when absent, so one tree never gets two names.
let private publishSnapshotRef (repository: Repository) (zeroOid: string) (tree: string) : Async<Result<string, RuntimeError>> = asyncResult {
    let reference = ReviewSnapshot.refOf tree

    let resolve () = resolveSnapshotRef repository reference

    let reuse (target: string) =
        if target = tree then
            Ok reference
        else
            fail Code.ambiguous $"{reference} already refers to different content"

    match! resolve () with
    | Some target -> return! async { return reuse target }
    | None ->
        let! created = git repository (SnapshotArg.createRef @ [ reference; tree; zeroOid ]) [||]

        if created.Truncated then
            return! fail Code.outputTooLarge "git update-ref produced more output than the bound allows"
        elif created.ExitCode = 0 then
            return reference
        else
            // A concurrent capture of the same tree may have created the ref first.
            match! resolve () with
            | Some target -> return! async { return reuse target }
            | None -> return! fail Code.failed $"git update-ref exited {created.ExitCode}: {created.Diagnostics}"
}

let private deleteIfPresent (path: string) =
    try
        File.Delete path
    with
    | :? IOException
    | :? UnauthorizedAccessException -> ()

// The temporary index lives in the Git directory under a unique name and is always removed with its lock file.
let private withTemporaryIndex (repository: Repository) (body: Repository -> Async<Result<'a, RuntimeError>>) : Async<Result<'a, RuntimeError>> = async {
    let! gitDirOutput = run repository SnapshotArg.gitDirectory [||]

    match gitDirOutput with
    | Error error -> return Error error
    | Ok output ->
        let indexFile = Path.Combine(trimmed output, $"workflow-review-{Guid.NewGuid():N}.index")

        try
            return! body { repository with IndexFile = Some indexFile }
        finally
            deleteIfPresent indexFile
            deleteIfPresent (indexFile + ".lock")
}

// Captures the baseline tree with exactly the eligible candidate paths replaced by their working-tree content.
let private captureSnapshot (repository: Repository) (baseline: ChangeBaseline) (observation: ChangeObservation) : Async<Result<string, RuntimeError>> =
    let zeroOid = String('0', baseline.Base.Length)

    withTemporaryIndex repository (fun isolated -> asyncResult {
        let! input = indexEntries zeroOid observation.Changes
        let! _ = run isolated (SnapshotArg.seedIndex @ [ baseline.Base ]) [||]
        let! _ = run isolated SnapshotArg.updateIndex input
        let! treeOutput = run isolated SnapshotArg.writeTree [||]
        let tree = trimmed treeOutput

        if not (objectIdPattern.IsMatch tree) then
            return! fail Code.failed "git write-tree returned an unexpected object id"
        else
            return! publishSnapshotRef repository zeroOid tree
    })

let private observeSnapshot (repository: Repository) (baseline: ChangeBaseline) : Async<Result<ChangeObservation * string, RuntimeError>> = asyncResult {
    let! observation = observeWith hashPathsStored repository baseline
    let! snapshot = captureSnapshot repository baseline observation
    return observation, snapshot
}

let private snapshotStale (reason: string) : Result<'a, RuntimeError> =
    Error(codedTransition ChangesCodes.stale $"the review snapshot is not usable: {reason}; list the changes again")

// The snapshot must be a tree ref created for exactly this tree id, and for every submitted path
// its tree entry must carry the submitted identity, or be missing when the submitted identity is absent.
let private verifySnapshot (repository: Repository) (treeId: string) (items: FileIdentity list) : Async<Result<unit, RuntimeError>> = asyncResult {
    let reference = ReviewSnapshot.refOf treeId

    match! resolveSnapshotRef repository reference with
    | None -> return! async { return snapshotStale $"{reference} does not exist" }
    | Some target when target <> treeId -> return! async { return snapshotStale $"{reference} refers to different content" }
    | Some _ ->
        let! typeOutput = git repository (SnapshotArg.objectType @ [ treeId ]) [||]

        if typeOutput.Truncated then
            return! fail Code.outputTooLarge "git cat-file produced more output than the bound allows"
        elif typeOutput.ExitCode <> 0 then
            return! fail Code.failed $"git cat-file exited {typeOutput.ExitCode}: {typeOutput.Diagnostics}"
        elif trimmed typeOutput.Output <> "tree" then
            return! async { return snapshotStale $"{reference} does not refer to a tree" }
        else
            let identityOf (fields: string list) =
                match fields with
                | [ mode; "blob"; oid ] when mode <> gitlinkMode && objectIdPattern.IsMatch oid -> Ok(objectIdentity mode oid)
                | _ -> fail Code.ambiguous "unexpected git ls-tree output, or a submodule entry"

            let! listed =
                listedIdentities repository (ChangeArg.headTree @ [ treeId; "--" ]) identityOf (items |> List.map _.Path)

            match items |> List.tryFind (fun item -> identityOrAbsent listed item.Path <> item.ContentId) with
            | Some item -> return! async { return snapshotStale $"'{item.Path}' differs from the submitted contentId" }
            | None -> return ()
}

let private inspectReview (repository: Repository) (request: ReviewInspection) : Async<Result<string, RuntimeError>> = asyncResult {
    do! verifySnapshot repository request.SnapshotTree [ { Path = request.Path; ContentId = request.ContentId } ]

    let! baseTree = asyncResult {
        if request.ReviewBase.StartsWith(ReviewSnapshot.refPrefix, StringComparison.Ordinal) then
            match ReviewSnapshot.treeIdOf request.ReviewBase with
            | Error _ -> return! async { return snapshotStale "the review base ref is invalid" }
            | Ok treeId ->
                do! verifySnapshot repository treeId []
                return treeId
        elif objectIdPattern.IsMatch request.ReviewBase then
            let! typeOutput = git repository (SnapshotArg.objectType @ [ request.ReviewBase ]) [||]

            if typeOutput.Truncated then
                return! fail Code.outputTooLarge "git cat-file produced more output than the bound allows"
            elif typeOutput.ExitCode <> 0 || trimmed typeOutput.Output <> "commit" then
                return! async { return snapshotStale "the review base is not a commit" }
            else
                let! treeOutput =
                    git repository [ "rev-parse"; "--verify"; "--quiet"; "--end-of-options"; request.ReviewBase + "^{tree}" ] [||]

                let treeId = trimmed treeOutput.Output

                if treeOutput.Truncated then
                    return! fail Code.outputTooLarge "git rev-parse produced more output than the bound allows"
                elif treeOutput.ExitCode = 1 || (treeOutput.ExitCode = 0 && not (objectIdPattern.IsMatch treeId)) then
                    return! async { return snapshotStale "the review base tree is missing or invalid" }
                elif treeOutput.ExitCode <> 0 then
                    return! fail Code.failed $"git rev-parse exited {treeOutput.ExitCode}: {treeOutput.Diagnostics}"
                else
                    return treeId
        else
            return! async { return snapshotStale "the review base is invalid" }
    }

    let inspectIdentityOf fields =
        match fields with
        | [ mode; "blob"; oid ] when (mode = Mode.regular || mode = Mode.executable) && objectIdPattern.IsMatch oid -> Ok(objectIdentity mode oid)
        | _ -> fail Code.ambiguous "unexpected git ls-tree output, or a non-regular entry"

    let inspectTree treeId = asyncResult {
        // Recursive listings omit the directory entry itself.
        let! _ = listedIdentities repository [ "ls-tree"; "-z"; treeId; "--" ] inspectIdentityOf [ request.Path ]
        return! listedIdentities repository (ChangeArg.headTree @ [ treeId; "--" ]) inspectIdentityOf [ request.Path ]
    }

    let! _ = inspectTree baseTree
    let! snapshotEntries = inspectTree request.SnapshotTree

    if identityOrAbsent snapshotEntries request.Path <> request.ContentId then
        return! async { return snapshotStale $"'{request.Path}' differs from the submitted contentId" }
    else
        let! patch =
            runWithLimit Limit.reviewPatch Arg.hardening repository [
                "diff"
                "--no-color"
                "--no-ext-diff"
                "--no-textconv"
                "--no-renames"
                "--ignore-submodules=none"
                baseTree
                request.SnapshotTree
                "--"
                request.Path
            ] [||]

        try
            return strictUtf8.GetString patch
        with :? DecoderFallbackException ->
            return! fail Code.ambiguous "git diff output is not valid UTF-8"
}

// Declared checklist paths are re-identified around a command; change tracking observes Git within a deadline.
let observer (root: string) : PathObserver =
    let inRepository (operation: Repository -> Async<Result<'a, RuntimeError>>) = asyncResult {
        let! repository = openRepository root
        return! operation repository
    }

    let inChanges path (operation: Repository -> Async<Result<'a, RuntimeError>>) : Async<Result<'a, RuntimeError>> = async {
        let deadline = DateTimeOffset.UtcNow + Limit.observationDeadline

        let! outcome = asyncResult {
            let! repository = openRepositoryWithin path (Some deadline)
            return! operation repository
        }

        return changeBoundary outcome
    }

    {
        Identify = fun paths -> inRepository (fun repository -> identifyPaths repository paths)
        Allocate =
            fun path request branch -> asyncResult {
                let! baseCommit = async {
                    let! outcome = cloneRepository request.Repository path branch request.BaseBranch
                    return changeBoundary outcome
                }
                return baseCommit
            }
        ObserveChanges = fun path baseline -> inChanges path (fun repository -> observeChanges repository baseline)
        ObserveSnapshot = fun path baseline -> inChanges path (fun repository -> observeSnapshot repository baseline)
        VerifySnapshot = fun path treeId items -> inChanges path (fun repository -> verifySnapshot repository treeId items)
        InspectReview = fun path request -> inChanges path (fun repository -> inspectReview repository request)
    }
