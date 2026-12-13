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
    let failed = "CHECKLIST_GIT_FAILED"
    let timeout = "CHECKLIST_GIT_TIMEOUT"
    let unavailable = "CHECKLIST_GIT_UNAVAILABLE"
    let notRepository = "CHECKLIST_NOT_REPOSITORY"
    let outputTooLarge = "CHECKLIST_OUTPUT_TOO_LARGE"
    let ambiguous = "CHECKLIST_AMBIGUOUS"

module private Limit =
    let callTimeout = TimeSpan.FromSeconds 30.0
    let output = 32 * 1024 * 1024
    let diagnosticsRead = 16 * 1024
    let diagnosticsShown = 300
    let readChunk = 8192
    let hashBatchCharacters = 24000
    let hashBatchCount = 200

module private Mode =
    let regular = "100644"
    let executable = "100755"
    let link = "120000"

module private Arg =
    let hardening = [ "--no-pager"; "-c"; "core.fsmonitor=false"; "--literal-pathspecs" ]
    let topLevel = [ "rev-parse"; "--show-toplevel" ]
    let hashFiles = [ "hash-object"; "--no-filters"; "--" ]
    let hashStdin = [ "hash-object"; "--no-filters"; "--stdin" ]

module private Env =
    let pathVariable = "PATH"
    let scrubbedPrefix = "GIT_"
    let fixedValues = [ "GIT_OPTIONAL_LOCKS", "0"; "GIT_NO_LAZY_FETCH", "1"; "GIT_TERMINAL_PROMPT", "0" ]

let private gitDirectory = RepositoryLayout.gitDirectory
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

// Declared checklist paths are re-identified around a command; no baseline is involved.
let observer (root: string) : PathObserver =
    let inRepository (operation: Repository -> Async<Result<'a, RuntimeError>>) =
        asyncResult {
            let! repository = openRepository root
            return! operation repository
        }

    { Identify = fun paths -> inRepository (fun repository -> identifyPaths repository paths) }
