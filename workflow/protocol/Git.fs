module internal WorkflowGit

open System
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Common.CE
open Workflow

module private Code =
    let failed = "TRACKING_GIT_FAILED"
    let timeout = "TRACKING_GIT_TIMEOUT"
    let unavailable = "TRACKING_GIT_UNAVAILABLE"
    let notRepository = "TRACKING_NOT_REPOSITORY"
    let outputTooLarge = "TRACKING_OUTPUT_TOO_LARGE"
    let ambiguous = "TRACKING_AMBIGUOUS"
    let tooManyItems = "TRACKING_TOO_MANY_ITEMS"
    let tooManyDirty = "TRACKING_TOO_MANY_DIRTY"
    let invalidBase = CoverageCodes.invalidBase

module private Limit =
    let callTimeout = TimeSpan.FromSeconds 30.0
    let output = 32 * 1024 * 1024
    let diagnosticsRead = 16 * 1024
    let diagnosticsShown = 300
    let readChunk = 8192
    let dirty = 200
    let items = 1000
    let candidatesPerItem = 4
    let hashBatchCharacters = 24000
    let hashBatchCount = 200

module private Mode =
    let none = "000000"
    let regular = "100644"
    let executable = "100755"
    let link = "120000"
    let gitlink = "160000"

module private Arg =
    let hardening = [ "--no-pager"; "-c"; "core.fsmonitor=false"; "--literal-pathspecs" ]
    let topLevel = [ "rev-parse"; "--show-toplevel" ]
    let verifyCommit = [ "rev-parse"; "--verify"; "--quiet" ]
    let mergeBase = "merge-base"
    let indexFlags = [ "ls-files"; "-v"; "-z" ]
    let untracked = [ "ls-files"; "--others"; "--exclude-standard"; "-z" ]
    let ignored = [ "ls-files"; "--others"; "--ignored"; "--exclude-standard"; "-z"; "--" ]

    let diff =
        [ "diff"; "--raw"; "--no-abbrev"; "-z"; "--no-renames"; "--no-ext-diff"; "--no-textconv"; "--ignore-submodules=none" ]

    let cached = "--cached"
    let head = "HEAD"

    let status = [ "status"; "--porcelain=v2"; "-z"; "--untracked-files=all"; "--no-renames" ]
    let hashFiles = [ "hash-object"; "--no-filters"; "--" ]
    let hashStdin = [ "hash-object"; "--no-filters"; "--stdin" ]
    let emptyTree = [ "hash-object"; "-t"; "tree"; "--stdin" ]
    let endOfOptions = "--"

module private Env =
    let pathVariable = "PATH"
    let scrubbedPrefix = "GIT_"
    let fixedValues = [ "GIT_OPTIONAL_LOCKS", "0"; "GIT_NO_LAZY_FETCH", "1"; "GIT_TERMINAL_PROMPT", "0" ]

module private Format =
    // `ls-files -v` prefixes each path with a one-letter tag and a space.
    let indexPathOffset = 2
    let skipWorktreeTag = 'S'
    let unmergedTag = 'M'
    let untrackedStatus = "? "
    let ordinaryStatus = "1 "
    let statusFieldCount = 9
    let statusModeField = 5
    let statusPathField = 8
    let diffHeaderPrefix = ":"
    let unmergedStatus = "U"
    let notFoundExitCode = 1
    // SHA-1 and SHA-256 object formats; one diff output never mixes them.
    let objectIdLengths = [ 40; 64 ]

let private gitDirectory = CoverageRules.gitDirectory
let private absent = "absent"

type private ProcessOutcome =
    { ExitCode: int
      Output: byte array
      Truncated: bool
      Diagnostics: string }

type private Repository = { Executable: string; Root: string }

type private Leaf =
    | Missing
    | Link of target: string
    | Regular of executable: bool

type private DiffEntry =
    { SourceMode: string
      DestinationMode: string
      SourceOid: string
      DestinationOid: string
      Status: string
      Path: string }

let private fail code (message: string) : Result<'a, RuntimeError> = Error(codedTransition code message)

let private identitySeparator = ':'
let private objectIdentity (mode: string) (oid: string) = $"{mode}{identitySeparator}{oid}"

// The recorded mode is the hint for re-identifying a path; an absent identity has none.
let private modeOf (contentId: string) =
    match contentId.IndexOf identitySeparator with
    | -1 -> ""
    | index -> contentId.Substring(0, index)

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
let private configureEnvironment (info: ProcessStartInfo) =
    info.Environment.Keys
    |> Seq.toList
    |> List.filter (fun key -> key.StartsWith(Env.scrubbedPrefix, StringComparison.OrdinalIgnoreCase))
    |> List.iter (fun key -> info.Environment.Remove key |> ignore)

    Env.fixedValues |> List.iter (fun (name, value) -> info.Environment[name] <- value)

// Draining continues past the limit so a chatty child can never block on a full pipe.
let private drain (stream: Stream) (limit: int) : Task<byte array * bool> =
    task {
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
    (arguments: string list)
    (input: byte array)
    (token: CancellationToken)
    : Task<Result<ProcessOutcome, RuntimeError>> =
    task {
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

        configureEnvironment info
        arguments |> List.iter info.ArgumentList.Add
        use child = new Process(StartInfo = info)

        let terminate () =
            try
                if not child.HasExited then child.Kill true
            with
            | :? InvalidOperationException
            | :? Win32Exception
            | :? NotSupportedException -> ()

        try
            if not (child.Start()) then
                return fail Code.failed "git could not be started"
            else
                use limit = CancellationTokenSource.CreateLinkedTokenSource token
                limit.CancelAfter Limit.callTimeout
                use registration = limit.Token.Register(fun () -> terminate ())
                let outputTask = drain child.StandardOutput.BaseStream Limit.output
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
                        Ok
                            { ExitCode = child.ExitCode
                              Output = output
                              Truncated = truncated
                              Diagnostics = shown.Substring(0, min shown.Length Limit.diagnosticsShown) }
        with
        | :? Win32Exception
        | :? IOException
        | :? InvalidOperationException as error -> return fail Code.failed error.Message
    }

let private git (repository: Repository) (arguments: string list) (input: byte array) =
    async {
        let! token = Async.CancellationToken

        return! Async.AwaitTask(runProcess repository.Executable repository.Root (Arg.hardening @ arguments) input token)
    }

// Succeeds only for exit code zero within the output bound.
let private run (repository: Repository) (arguments: string list) (input: byte array) =
    asyncResult {
        let! outcome = git repository arguments input
        let command = List.head arguments

        if outcome.Truncated then
            return! fail Code.outputTooLarge $"git {command} produced more output than the bound allows"
        elif outcome.ExitCode <> 0 then
            return! fail Code.failed $"git {command} exited {outcome.ExitCode}: {outcome.Diagnostics}"
        else
            return outcome.Output
    }

let private hashObject (repository: Repository) (arguments: string list) (input: byte array) =
    asyncResult {
        let! output = run repository arguments input
        return trimmed output
    }

let private normalizePath (value: string) =
    Path.GetFullPath(value.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

let private pathComparison =
    if OperatingSystem.IsWindows() then StringComparison.OrdinalIgnoreCase else StringComparison.Ordinal

let private openRepository (root: string) : Async<Result<Repository, RuntimeError>> =
    asyncResult {
        let! executable =
            resolveGit ()
            |> Option.map Ok
            |> Option.defaultValue (fail Code.unavailable "git was not found on an absolute PATH entry")

        let repository = { Executable = executable; Root = root }
        let! outcome = git repository Arg.topLevel [||]

        if outcome.ExitCode <> 0 then
            return! fail Code.notRepository $"the project root is not inside a Git working tree: {outcome.Diagnostics}"
        elif not (String.Equals(normalizePath (text outcome.Output), normalizePath root, pathComparison)) then
            return! fail Code.notRepository "the project root is not the repository top level"
        else
            return repository
    }

let private validRelativePath (path: string) =
    not (String.IsNullOrEmpty path)
    && not (Path.IsPathRooted path)
    && not (path |> Seq.exists Char.IsControl)
    && not (
        path.Split('/')
        |> Array.exists (fun segment ->
            segment = "" || segment = "." || segment = ".." || String.Equals(segment, gitDirectory, StringComparison.OrdinalIgnoreCase))
    )

let private isUnder (root: string) (path: string) =
    path = root || path.StartsWith(root + "/", StringComparison.Ordinal)

// The runtime root is matched case-insensitively because case-folding file systems alias it.
let private isRuntimePath (path: string) =
    String.Equals(path, CoverageRules.runtimeRoot, StringComparison.OrdinalIgnoreCase)
    || path.StartsWith(CoverageRules.runtimeRoot + "/", StringComparison.OrdinalIgnoreCase)

// Runtime files stay outside inventories unless an include names them.
let private isIncluded (includes: string list) (path: string) =
    not (isRuntimePath path) || includes |> List.exists (fun item -> isUnder item path)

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
let private traverse (step: 'a -> Async<Result<'b, RuntimeError>>) (items: 'a list) : Async<Result<'b list, RuntimeError>> =
    asyncResult {
        let! reversed =
            items
            |> List.fold
                (fun collected item ->
                    asyncResult {
                        let! earlier = collected
                        let! next = step item
                        return next :: earlier
                    })
                (asyncResult { return [] })

        return List.rev reversed
    }

// Object ids are requested for the bytes on disk with filters disabled, in argument order.
let private hashPaths (repository: Repository) (paths: string list) : Async<Result<(string * string) list, RuntimeError>> =
    let hashBatch (batch: string list) =
        asyncResult {
            let! output = run repository (Arg.hashFiles @ batch) [||]
            let oids = (text output).Split('\n', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)

            if oids.Length <> batch.Length then
                return! fail Code.failed "git hash-object returned an unexpected number of object ids"
            else
                return List.zip batch (Array.toList oids)
        }

    asyncResult {
        let! hashed = traverse hashBatch (batches paths)
        return List.concat hashed
    }

let private hashLinkTarget (repository: Repository) (target: string) =
    hashObject repository Arg.hashStdin (Encoding.UTF8.GetBytes(target.Replace('\\', '/')))

let private inspect (repository: Repository) (path: string, modeHint: string) =
    if not (validRelativePath path) then
        fail Code.ambiguous $"'{path}' is not a safe repository-relative path"
    elif crossesLink repository.Root (path.Split('/') |> Array.toList) then
        fail Code.ambiguous $"'{path}' crosses a symbolic link or junction"
    else
        classify repository.Root path |> Result.map (fun leaf -> path, modeHint, leaf)

let private regularMode (hint: string) (executable: bool) =
    if hint = Mode.regular || hint = Mode.executable then hint
    elif executable then Mode.executable
    else Mode.regular

// Current content identity per path; links are hashed by target text and never followed.
let private identify
    (repository: Repository)
    (entries: (string * string) list)
    : Async<Result<Map<string, string>, RuntimeError>> =
    asyncResult {
        let! leaves = entries |> List.map (inspect repository) |> collectResults

        let regulars =
            leaves
            |> List.choose (function
                | path, hint, Regular executable -> Some(path, regularMode hint executable)
                | _ -> None)

        let modes = Map.ofList regulars
        let! hashed = hashPaths repository (List.map fst regulars)
        let regularIdentities = hashed |> List.map (fun (path, oid) -> path, objectIdentity modes[path] oid)

        let! linkIdentities =
            leaves
            |> List.choose (function
                | path, _, Link target -> Some(path, target)
                | _ -> None)
            |> traverse (fun (path, target) ->
                asyncResult {
                    let! oid = hashLinkTarget repository target
                    return path, objectIdentity Mode.link oid
                })

        let missing =
            leaves
            |> List.choose (function
                | path, _, Missing -> Some(path, absent)
                | _ -> None)

        return Map.ofList (regularIdentities @ linkIdentities @ missing)
    }

let private identifyPaths (repository: Repository) (paths: string list) : Async<Result<FileIdentity list, RuntimeError>> =
    asyncResult {
        let! identities = identify repository (paths |> List.map (fun path -> path, ""))

        return
            paths
            |> List.map (fun path -> ({ Path = path; ContentId = identities[path] }: FileIdentity))
    }

// Assume-unchanged, skip-worktree and unmerged entries hide or confuse edits, so they fail closed.
let private rejectAmbiguousIndex (repository: Repository) : Async<Result<unit, RuntimeError>> =
    asyncResult {
        let! output = run repository Arg.indexFlags [||]

        let ambiguous =
            splitNul output
            |> List.tryFind (fun entry ->
                entry.Length > Format.indexPathOffset
                && (Char.IsLower entry[0] || entry[0] = Format.skipWorktreeTag || entry[0] = Format.unmergedTag)
                && not (isRuntimePath (entry.Substring Format.indexPathOffset)))

        match ambiguous with
        | Some entry ->
            return!
                fail
                    Code.ambiguous
                    $"index entry '{entry.Substring Format.indexPathOffset}' is assume-unchanged, skip-worktree, fsmonitor-valid or unmerged"
        | None -> return ()
    }

let private parseDiff (output: byte array) : Result<DiffEntry list, RuntimeError> =
    let unrecognized () = fail Code.failed "git diff produced an unrecognized record"

    let rec loop tokens (acc: DiffEntry list) =
        match tokens with
        | [] -> Ok(List.rev acc)
        | (header: string) :: path :: rest when header.StartsWith Format.diffHeaderPrefix ->
            match header.Substring(1).Split(' ') with
            | [| sourceMode; destinationMode; sourceOid; destinationOid; status |] ->
                if status = Format.unmergedStatus || sourceMode = Mode.gitlink || destinationMode = Mode.gitlink then
                    fail Code.ambiguous $"'{path}' is unmerged or a submodule (gitlink) change"
                else
                    let entry =
                        { SourceMode = sourceMode
                          DestinationMode = destinationMode
                          SourceOid = sourceOid
                          DestinationOid = destinationOid
                          Status = status
                          Path = path }

                    loop rest (entry :: acc)
            | _ -> unrecognized ()
        | _ -> unrecognized ()

    let consistentLengths (entries: DiffEntry list) =
        match entries |> List.collect (fun entry -> [ entry.SourceOid.Length; entry.DestinationOid.Length ]) |> List.distinct with
        | [] -> true
        | [ length ] -> List.contains length Format.objectIdLengths
        | _ -> false

    loop (splitNul output) []
    |> Result.bind (fun entries ->
        if consistentLengths entries then Ok entries else fail Code.failed "git diff produced object ids of an unexpected length")

let private baseIdentityOf (entry: DiffEntry) =
    if entry.SourceMode = Mode.none then absent else objectIdentity entry.SourceMode entry.SourceOid

// Splits changed paths into those still equal to pre-existing dirty work and genuinely new items.
let private inventory
    (baseline: TrackingBaseline)
    (diffBase: Map<string, string>)
    (others: Set<string>)
    (current: Map<string, string>)
    (candidates: string list)
    =
    let dirty =
        baseline.Dirty
        |> List.map (fun (identity: FileIdentity) -> identity.Path, identity.ContentId)
        |> Map.ofList

    let unchanged, rest = candidates |> List.partition (fun path -> Map.tryFind path dirty = Some current[path])

    // A pre-existing path that left its captured identity is task work, whatever Base holds.
    let changed (path: string) (now: string) =
        let before =
            match Map.tryFind path diffBase with
            | Some value -> value
            | None when others.Contains path -> absent
            | None -> now

        dirty.ContainsKey path || now <> before

    let items =
        rest
        |> List.choose (fun path ->
            let now = current[path]

            if changed path now then
                Some
                    { Identity = ({ Path = path; ContentId = now }: FileIdentity)
                      Preexisting = dirty.ContainsKey path }
            else
                None)

    items, unchanged

// None when the reference does not name a commit.
let private resolveCommit (repository: Repository) (reference: string) : Async<Result<string option, RuntimeError>> =
    asyncResult {
        let! outcome = git repository (Arg.verifyCommit @ [ reference + "^{commit}" ]) [||]

        if outcome.ExitCode = 0 then
            return Some(trimmed outcome.Output)
        elif outcome.ExitCode = Format.notFoundExitCode && outcome.Diagnostics = "" then
            return None
        else
            return! fail Code.failed $"git rev-parse exited {outcome.ExitCode}: {outcome.Diagnostics}"
    }

let private diffPaths (repository: Repository) (comparison: string list) : Async<Result<Set<string>, RuntimeError>> =
    asyncResult {
        let! output = run repository (Arg.diff @ comparison @ [ Arg.endOfOptions ]) [||]
        let! entries = parseDiff output
        return entries |> List.map _.Path |> Set.ofList
    }

// A path whose staged or committed delivery differs from the working tree is delivered unreviewed.
// Only path membership is compared: content ids and Git object ids are different identities.
let private divergentPaths
    (repository: Repository)
    (baseline: TrackingBaseline)
    (included: string -> bool)
    (exempt: Set<string>)
    (recreated: Set<string>)
    : Async<Result<string list, RuntimeError>> =
    asyncResult {
        let! staged = diffPaths repository [ Arg.cached; baseline.Base ]
        let! unstaged = diffPaths repository []
        let! head = resolveCommit repository Arg.head

        let! committed, headToWorktree =
            match head with
            | None -> asyncResult { return Set.empty, Set.empty }
            | Some _ ->
                asyncResult {
                    let! committed = diffPaths repository [ baseline.Base; Arg.head ]
                    let! headToWorktree = diffPaths repository [ Arg.head ]
                    return committed, headToWorktree
                }

        return
            Set.unionMany [ Set.intersect staged unstaged; Set.intersect committed headToWorktree; recreated ]
            |> Set.filter (fun path -> included path && not (exempt.Contains path))
            |> Set.toList
    }

let private observe (repository: Repository) (baseline: TrackingBaseline) : Async<Result<Observation, RuntimeError>> =
    asyncResult {
        do! rejectAmbiguousIndex repository

        let! diffOutput = run repository (Arg.diff @ [ baseline.Base; Arg.endOfOptions ]) [||]
        let! diff = parseDiff diffOutput
        let! untrackedOutput = run repository Arg.untracked [||]

        let! ignoredOutput =
            if baseline.Includes.IsEmpty then
                asyncResult { return [||] }
            else
                run repository (Arg.ignored @ baseline.Includes) [||]

        let included = isIncluded baseline.Includes
        let diffEntries = diff |> List.filter (fun entry -> included entry.Path)
        let untracked = splitNul untrackedOutput |> List.filter included
        let ignored = splitNul ignoredOutput |> List.filter included
        // Dirty paths stay candidates so a pre-existing edit is reported even when it matches Base.
        let dirtyPaths =
            baseline.Dirty
            |> List.filter (fun identity -> included identity.Path)
            |> List.map (fun identity -> identity.Path, modeOf identity.ContentId)
        let diffBase = diffEntries |> List.map (fun entry -> entry.Path, baseIdentityOf entry) |> Map.ofList

        let candidates =
            (diffEntries |> List.map (fun entry -> entry.Path, entry.DestinationMode))
            @ ((untracked @ ignored) |> List.map (fun path -> path, ""))
            @ dirtyPaths
            |> List.distinctBy fst

        if candidates.Length > Limit.items * Limit.candidatesPerItem then
            return! fail Code.tooManyItems "the working tree has too many changed candidates to inventory"
        else
            let! current = identify repository candidates
            let items, unchanged = inventory baseline diffBase (Set.ofList (untracked @ ignored)) current (List.map fst candidates)

            if items.Length > Limit.items then
                return! fail Code.tooManyItems $"more than {Limit.items} changed items; narrow the task or split it"
            else
                // Deleted from the delivery yet present in the worktree: the untracked recreation is delivered as a deletion.
                let recreated =
                    diffEntries
                    |> List.filter (fun entry -> entry.DestinationMode = Mode.none && current[entry.Path] <> absent)
                    |> List.map _.Path
                    |> Set.ofList

                let! divergent = divergentPaths repository baseline included (Set.ofList unchanged) recreated
                return observationOf baseline items unchanged divergent
    }

// An unborn HEAD is compared against the empty tree, derived from empty input without writing an object.
let private resolveBase (repository: Repository) (baseRef: string option) : Async<Result<string, RuntimeError>> =
    asyncResult {
        let! head = resolveCommit repository "HEAD"

        match head, baseRef with
        | None, None -> return! hashObject repository Arg.emptyTree [||]
        | None, Some _ -> return! fail Code.invalidBase "baseRef needs a HEAD commit"
        | Some commit, None -> return commit
        | Some headCommit, Some reference ->
            match! resolveCommit repository reference with
            | None -> return! fail Code.invalidBase $"'{reference}' is not a local commit-ish"
            | Some commit ->
                let! outcome = git repository [ Arg.mergeBase; commit; headCommit ] [||]

                if outcome.ExitCode = 0 then
                    return trimmed outcome.Output
                else
                    return! fail Code.invalidBase $"'{reference}' has no merge base with HEAD"
    }

// Each status record yields a path and its worktree mode hint.
let private parseStatus (output: byte array) : Result<(string * string) list, RuntimeError> =
    splitNul output
    |> List.map (fun (token: string) ->
        if token.StartsWith Format.untrackedStatus then
            Ok(token.Substring Format.untrackedStatus.Length, "")
        elif token.StartsWith Format.ordinaryStatus then
            let fields = token.Split(' ', Format.statusFieldCount)
            Ok(fields[Format.statusPathField], fields[Format.statusModeField])
        else
            fail Code.ambiguous "the working tree has unmerged, renamed or otherwise unsupported status entries")
    |> collectResults

// Paths with pending changes at capture time, including ignored files named by the first includes,
// are recorded as pre-existing work.
let private captureDirty (repository: Repository) (includes: string list) : Async<Result<FileIdentity list, RuntimeError>> =
    asyncResult {
        let! output = run repository Arg.status [||]
        let! entries = parseStatus output

        let ignoredIncludes = includes |> List.filter (isRuntimePath >> not)

        let! ignoredOutput =
            if ignoredIncludes.IsEmpty then
                asyncResult { return [||] }
            else
                run repository (Arg.ignored @ ignoredIncludes) [||]

        let ignored = splitNul ignoredOutput |> List.map (fun path -> path, "")

        let paths =
            entries @ ignored
            |> List.filter (fun (path, _) -> not (isRuntimePath path))
            |> List.distinctBy fst

        if paths.Length > Limit.dirty then
            return! fail Code.tooManyDirty $"more than {Limit.dirty} paths are already modified; commit or stash first"
        else
            let! identities = identify repository paths

            return
                paths
                |> List.map (fun (path, _) -> ({ Path = path; ContentId = identities[path] }: FileIdentity))
                |> List.sortBy _.Path
    }

let private capture
    (repository: Repository)
    (baseRef: string option)
    (includes: string list)
    : Async<Result<TrackingBaseline, RuntimeError>> =
    asyncResult {
        do! rejectAmbiguousIndex repository
        let! baseCommit = resolveBase repository baseRef
        let! dirty = captureDirty repository includes

        return
            ({ Base = baseCommit
               BaseRef = baseRef
               Dirty = dirty
               Includes = [] }: TrackingBaseline)
    }

let observer (root: string) : CoverageObserver =
    let inRepository (operation: Repository -> Async<Result<'a, RuntimeError>>) =
        asyncResult {
            let! repository = openRepository root
            return! operation repository
        }

    { Capture = fun baseRef includes -> inRepository (fun repository -> capture repository baseRef includes)
      Observe = fun baseline -> inRepository (fun repository -> observe repository baseline)
      Identify = fun paths -> inRepository (fun repository -> identifyPaths repository paths) }
