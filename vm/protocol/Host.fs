namespace Mcp.Vm

open System
open System.Collections.Generic
open System.IO
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks

type PreflightArguments = { Provider: string option }

type CreateArguments =
    { Provider: string option
      StartupTimeoutMs: int option }

type StartArguments =
    { Id: string
      StartupTimeoutMs: int option }

type ExecuteArguments =
    { Id: string
      Command: string
      Inputs: string list option
      RunAs: string option
      TimeoutMs: int option }

type IdArguments = { Id: string }

type PrepareArguments =
    { Iso: string
      Path: string option
      TimeoutMs: int option }

module Schemas =
    let prepare =
        """{"type":"object","additionalProperties":false,"required":["iso"],"properties":{"iso":{"type":"string","minLength":1,"maxLength":400},"path":{"type":"string","minLength":1,"maxLength":160},"timeoutMs":{"type":"integer","minimum":600000,"maximum":10800000,"default":3600000}}}"""

    let preflight =
        """{"type":"object","additionalProperties":false,"properties":{"provider":{"type":"string","enum":["sandbox","hyper-v"]}}}"""

    let create =
        """{"type":"object","additionalProperties":false,"properties":{"provider":{"type":"string","enum":["sandbox","hyper-v"]},"startupTimeoutMs":{"type":"integer","minimum":10000,"maximum":600000,"default":120000}}}"""

    let start =
        """{"type":"object","additionalProperties":false,"required":["id"],"properties":{"id":{"type":"string","pattern":"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$"},"startupTimeoutMs":{"type":"integer","minimum":10000,"maximum":600000,"default":120000}}}"""

    let execute =
        """{"type":"object","additionalProperties":false,"required":["id","command"],"properties":{"id":{"type":"string","pattern":"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$"},"command":{"type":"string","minLength":1,"maxLength":8000},"inputs":{"type":"array","maxItems":32,"items":{"type":"string","maxLength":1024}},"runAs":{"type":"string","enum":["system","existingLogin"]},"timeoutMs":{"type":"integer","minimum":1000,"maximum":43200000,"default":900000}}}"""

    let id =
        """{"type":"object","additionalProperties":false,"required":["id"],"properties":{"id":{"type":"string","pattern":"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$"}}}"""

module private Host =
    let node (value: 'a) : JsonNode = JsonValue.Create<'a>(value)
    let payload (fields: (string * JsonNode) list) =
        JsonObject(fields |> List.map (fun (key, value) -> KeyValuePair<string, JsonNode>(key, value)))
    let success fields = McpAdapter.result false (payload (("ok", node true) :: fields))
    let failure error =
        let code, message =
            match error with
            | InvalidInput m -> "INVALID_INPUT", m
            | NotOwned m -> "NOT_OWNED", m
            | NotRunning m -> "NOT_RUNNING", m
            | Unsupported m -> "UNSUPPORTED", m
            | PrerequisiteMissing m -> "PREREQUISITE_MISSING", m
            | NativeFailed m -> "NATIVE_FAILED", m
            | ConnectRequired m -> "CONNECT_REQUIRED", m
            | BaseRequired m -> "BASE_REQUIRED", m
            | Busy m -> "BUSY", m
        let message = if isNull message then "operation failed" else message
        let message = if message.Length > 1024 then message.Substring(0, 1024) else message
        McpAdapter.result true (payload [ "ok", node false; "error", payload [ "code", node code; "message", node message ] ])

    let owned text =
        match Guid.TryParseExact(text, "D") with
        | false, _ -> Error(InvalidInput "id must be a GUID")
        | true, id ->
            match Sandbox.readRecord id with
            | None -> Error(NotOwned "guest is not owned")
            | Some guest -> Ok guest

    let recordFields (guest: Guest) =
        [ "id", node (string guest.Id)
          "provider", node (Vm.providerName guest.Provider)
          "created", node (guest.Created.ToString("O"))
          "connected", node guest.Connected ]

    let membership id timeout token =
        task {
            let! result = Sandbox.list timeout token
            return
                match result with
                | Exited(0, output, _) -> Vm.listed id output
                | StartFailed message -> Error(PrerequisiteMissing message)
                | Exited(_, _, error) -> Error(NativeFailed error)
                | TimedOut -> Error(NativeFailed "wsb list timed out")
                | Cancelled
                | ExitUnconfirmed -> Error(NativeFailed "wsb list was cancelled")
        }

    let stop id =
        task {
            let clock = Diagnostics.Stopwatch.StartNew()
            let timeout = TimeSpan.FromSeconds 30.0
            let! result = Sandbox.stop id timeout CancellationToken.None
            match result with
            | Exited(0, _, _) -> return Ok ()
            | StartFailed message -> return Error(PrerequisiteMissing message)
            | _ when clock.Elapsed < timeout ->
                let! after = membership id (timeout - clock.Elapsed) CancellationToken.None
                return match after with Ok false -> Ok () | _ -> Error(NativeFailed "guest stop was not confirmed")
            | _ -> return Error(NativeFailed "guest stop was not confirmed")
        }

    let handleId action args token =
        task {
            match args with
            | Error message -> return failure (InvalidInput message)
            | Ok (args: IdArguments) ->
                match owned args.Id with
                | Error error -> return failure error
                | Ok guest ->
                    match guest.Provider with
                    | HyperV -> return failure (Unsupported "hyper-v is not supported")
                    | Sandbox -> return! action guest token
        }

    let status (guest: Guest) token =
        task {
            let! running = membership guest.Id (TimeSpan.FromSeconds 30.0) token
            return
                match running with
                | Error error -> failure error
                | Ok running -> success (recordFields guest @ [ "running", node running ])
        }

    let stopOrDestroy destroy (guest: Guest) _ =
        task {
            let! stopped = stop guest.Id
            match stopped with
            | Error error ->
                return failure (if destroy then NativeFailed "guest stop was not confirmed; directory retained" else error)
            | Ok () ->
                if destroy then
                    try
                        Sandbox.deleteDirectory guest.Id
                        return success [ "id", node (string guest.Id); "outputsRetained", node false ]
                    with
                    | :? IOException as error -> return failure (NativeFailed error.Message)
                    | :? UnauthorizedAccessException as error -> return failure (NativeFailed error.Message)
                else
                    return success [ "id", node (string guest.Id); "running", node false; "outputsRetained", node true ]
        }

    let start args _ =
        task {
            match args with
            | Error message -> return failure (InvalidInput message)
            | Ok (args: StartArguments) ->
                match owned args.Id with
                | Error error -> return failure error
                | Ok guest ->
                    match guest.Provider with
                    | HyperV -> return failure (Unsupported "hyper-v is not supported")
                    | Sandbox ->
                        match args.StartupTimeoutMs with
                        | Some value when value < 10000 || value > 600000 -> return failure (InvalidInput "startupTimeoutMs is out of range")
                        | _ -> return failure (Unsupported "sandbox cannot restart")
        }

    let preflight args token =
        task {
            match args with
            | Error message -> return failure (InvalidInput message)
            | Ok (args: PreflightArguments) ->
                match Vm.provider args.Provider with
                | Error error -> return failure error
                | Ok HyperV ->
                    let! status = HyperV.preflight (HyperV.defaultBasePath ()) token
                    match status with
                    | Error error -> return failure error
                    | Ok status ->
                        let optional (value: string option) = match value with Some text -> node text | None -> null
                        let baseState =
                            payload
                                [ "state", node status.Base.State
                                  "created", optional status.Base.Created
                                  "credential", node status.Base.Credential
                                  "path", node (HyperV.defaultBasePath ()) ]
                        let provider =
                            match status.Reason with
                            | Some reason when not status.Available -> [ "available", node false; "reason", node reason ]
                            | _ -> [ "available", node status.Available ]
                        return success [ "providers", payload [ "hyper-v", payload (provider @ [ "base", baseState ]) ]; "owned", JsonArray() ]
                | Ok Sandbox ->
                    let! version = Sandbox.version (TimeSpan.FromSeconds 30.0) token
                    let available, text, reason =
                        match version with
                        | Exited(0, output, _) -> true, output.Trim(), ""
                        | StartFailed message -> false, "", message
                        | Exited(_, _, error) -> false, "", error
                        | _ -> false, "", "wsb version unavailable"
                    let sandbox =
                        if available then payload [ "available", node true; "version", node text ]
                        else payload [ "available", node false; "reason", node reason ]
                    let ids = Sandbox.owned () |> List.map (string >> node) |> Array.ofList |> JsonArray
                    return success [ "providers", payload [ "sandbox", sandbox ]; "owned", ids ]
        }

    let created = Collections.Concurrent.ConcurrentDictionary<Guid, unit>()
    let startupTimeout value =
        match value with
        | Some value when value < 10000 || value > 600000 -> Error(InvalidInput "startupTimeoutMs is out of range")
        | _ -> Ok(TimeSpan.FromMilliseconds(float (Option.defaultValue 120000 value)))

    let create args token =
        task {
            match args with
            | Error message -> return failure (InvalidInput message)
            | Ok (args: CreateArguments) ->
                match Vm.provider args.Provider, startupTimeout args.StartupTimeoutMs with
                | Error error, _
                | _, Error error -> return failure error
                | Ok HyperV, _ -> return failure (Unsupported "hyper-v is not supported")
                | Ok Sandbox, Ok timeout ->
                    try
                        let guest = { Provider = Sandbox; Id = Guid.NewGuid(); Created = DateTimeOffset.UtcNow; Connected = false }
                        Sandbox.createDirectory guest
                        created.TryAdd(guest.Id, ()) |> ignore
                        let clock = Diagnostics.Stopwatch.StartNew()
                        let config = Vm.configuration (Sandbox.outputPath guest.Id)
                        let! started = Sandbox.start guest.Id config timeout token
                        let mutable state = Unknown
                        match started with
                        | Exited(0, output, _) ->
                            match Vm.startedId output with
                            | Ok id when id <> guest.Id -> ()
                            | Ok _ ->
                                let! ready, _ = Sandbox.readiness guest.Id "System" (max TimeSpan.Zero (timeout - clock.Elapsed)) token
                                if ready then state <- Ready
                            | Error _ -> ()
                        | _ -> ()
                        if state <> Ready && not token.IsCancellationRequested then
                            let grace = TimeSpan.FromSeconds 15.0
                            let reconciliation = Diagnostics.Stopwatch.StartNew()
                            let! listed = membership guest.Id grace token
                            let! finalReady =
                                task {
                                    match listed with
                                    | Ok true when reconciliation.Elapsed < grace && not token.IsCancellationRequested ->
                                        let! probe = Sandbox.probe guest.Id "System" (grace - reconciliation.Elapsed) token
                                        return Some(Sandbox.probeSucceeded probe)
                                    | _ -> return None
                                }
                            state <- Vm.reconcile listed finalReady
                        if token.IsCancellationRequested then
                            let! _ = stop guest.Id
                            state <- Unknown
                        return success
                            [ "id", node (string guest.Id)
                              "state", node (match state with Ready -> "ready" | Failed -> "failed" | Unknown -> "unknown")
                              "inPath", node (Sandbox.inputPath guest.Id)
                              "outPath", node (Sandbox.outputPath guest.Id)
                              "guestInPath", node Vm.guestInPath
                              "guestOutPath", node Vm.guestOutPath ]
                    with
                    | :? IOException as error -> return failure (NativeFailed error.Message)
                    | :? UnauthorizedAccessException as error -> return failure (NativeFailed error.Message)
        }

    let connect args token =
        task {
            match args with
            | Error message -> return failure (InvalidInput message)
            | Ok (args: StartArguments) ->
                match owned args.Id with
                | Error error -> return failure error
                | Ok guest ->
                  match guest.Provider, startupTimeout args.StartupTimeoutMs with
                  | HyperV, _ -> return failure (Unsupported "hyper-v is not supported")
                  | Sandbox, Error error -> return failure error
                  | Sandbox, Ok timeout ->
                    if guest.Connected then
                        return success (recordFields guest)
                    else
                        let clock = Diagnostics.Stopwatch.StartNew()
                        let! result = Sandbox.connect guest.Id
                        match result with
                        | StartFailed message -> return failure (PrerequisiteMissing message)
                        | Exited(0, _, _) ->
                            let! ready, probe = Sandbox.readiness guest.Id "ExistingLogin" (max TimeSpan.Zero (timeout - clock.Elapsed)) token
                            if ready then
                                let updated = { guest with Connected = true }
                                try
                                    Sandbox.writeRecord updated
                                    return success (recordFields updated)
                                with
                                | :? IOException as error -> return failure (NativeFailed error.Message)
                                | :? UnauthorizedAccessException as error -> return failure (NativeFailed error.Message)
                            else
                                return
                                    match probe with
                                    | StartFailed message -> failure (PrerequisiteMissing message)
                                    | _ -> failure (NativeFailed "guest still runs; connect can be retried")
                        | _ -> return failure (NativeFailed "wsb connect failed")
        }

    let execute args token =
        task {
            match args with
            | Error message -> return failure (InvalidInput message)
            | Ok (args: ExecuteArguments) ->
                match owned args.Id with
                | Error error -> return failure error
                | Ok guest ->
                  match guest.Provider with
                  | HyperV -> return failure (Unsupported "hyper-v is not supported")
                  | Sandbox ->
                    let inputs = Option.defaultValue [] args.Inputs
                    let timeout = Option.defaultValue 900000 args.TimeoutMs
                    let runAs = Option.defaultValue "system" args.RunAs
                    if isNull args.Command || args.Command.Length < 1 || args.Command.Length > 8000 then
                        return failure (InvalidInput "command must have 1 to 8000 characters")
                    elif timeout < 1000 || timeout > 43200000 then
                        return failure (InvalidInput "timeoutMs is out of range")
                    elif inputs.Length > 32 || inputs |> List.exists (fun path -> isNull path || path.Length > 1024) then
                        return failure (InvalidInput "inputs are invalid")
                    elif runAs <> "system" && runAs <> "existingLogin" then
                        return failure (InvalidInput "runAs is invalid")
                    else
                        let clock = Diagnostics.Stopwatch.StartNew()
                        use deadline = new CancellationTokenSource(timeout)
                        use linked = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token)
                        let! checkedRunning = membership guest.Id (max TimeSpan.Zero (TimeSpan.FromMilliseconds(float timeout) - clock.Elapsed)) linked.Token
                        let running =
                            match checkedRunning with
                            | _ when linked.IsCancellationRequested || clock.Elapsed >= TimeSpan.FromMilliseconds(float timeout) -> Ok true
                            | Error(NativeFailed "wsb list timed out") ->
                                deadline.Cancel()
                                Ok true
                            | result -> result
                        match running with
                        | Error error -> return failure error
                        | Ok false -> return failure (NotRunning "guest is not running")
                        | Ok true when not linked.IsCancellationRequested && runAs = "existingLogin" && not guest.Connected ->
                            return failure (ConnectRequired "connect is required")
                        | Ok true ->
                            let mutable staged = []
                            let mutable path = ""
                            let mutable result = TimedOut
                            let mutable stagingError = None
                            try
                                let name, output = Sandbox.allocateOutput guest.Id
                                path <- output
                                if clock.Elapsed >= TimeSpan.FromMilliseconds(float timeout) then
                                    deadline.Cancel()
                                linked.Token.ThrowIfCancellationRequested()
                                let! stagedResult = Sandbox.stageInputs guest.Id name inputs linked.Token
                                match stagedResult with
                                | Error _ when linked.IsCancellationRequested ->
                                    result <- if token.IsCancellationRequested then Cancelled else TimedOut
                                | Error error -> stagingError <- Some error
                                | Ok values ->
                                    staged <- values
                                    let budgetLeft () = max TimeSpan.Zero (TimeSpan.FromMilliseconds(float timeout) - clock.Elapsed)
                                    let nativeRunAs = if runAs = "system" then "System" else "ExistingLogin"
                                    let interrupted () = if token.IsCancellationRequested then Cancelled else TimedOut
                                    let ended () = linked.IsCancellationRequested || budgetLeft () = TimeSpan.Zero
                                    let! shared =
                                        task {
                                            if values.IsEmpty then
                                                return Exited(0, "", "")
                                            elif ended () then
                                                return Cancelled
                                            else
                                                return!
                                                    Sandbox.share guest.Id (Path.Combine(Sandbox.inputPath guest.Id, name)) (Vm.guestInPath + @"\" + name) (budgetLeft ()) linked.Token
                                        }
                                    match shared with
                                    | _ when ended () -> result <- interrupted ()
                                    | Exited(0, _, _) ->
                                        let! execution = Sandbox.exec guest.Id (Some Vm.guestOutPath) (Vm.command name args.Command) nativeRunAs (budgetLeft ()) linked.Token
                                        result <- if execution = Cancelled && not token.IsCancellationRequested then TimedOut else execution
                                    | Exited(code, _, error) -> stagingError <- Some(NativeFailed $"wsb share failed with exit code {code}: {error}")
                                    | StartFailed message -> stagingError <- Some(PrerequisiteMissing message)
                                    | TimedOut -> result <- TimedOut
                                    | ExitUnconfirmed
                                    | Cancelled -> result <- if token.IsCancellationRequested then Cancelled else TimedOut
                            with
                            | :? OperationCanceledException -> result <- if token.IsCancellationRequested then Cancelled else TimedOut
                            | :? IOException as error -> stagingError <- Some(NativeFailed error.Message)
                            | :? UnauthorizedAccessException as error -> stagingError <- Some(NativeFailed error.Message)
                            match stagingError with
                            | Some error -> return failure error
                            | None ->
                                let interrupted = result = TimedOut || result = Cancelled
                                let! guestState =
                                    task {
                                        if interrupted then
                                            let! stopped = stop guest.Id
                                            return match stopped with Ok () -> "stopped" | Error _ -> "stopUnconfirmed"
                                        else return "running"
                                    }
                                let mutable executionError = None
                                let mutable exitCode = None
                                match result with
                                | Exited(0, output, _) ->
                                    match Vm.exitCode output with
                                    | Ok value -> exitCode <- Some value
                                    | Error error ->
                                        let! stillRunning = membership guest.Id (TimeSpan.FromSeconds 30.0) CancellationToken.None
                                        executionError <-
                                            Some(match stillRunning with
                                                 | Ok false -> NotRunning "guest is not running"
                                                 | Ok true -> error
                                                 | Error problem -> problem)
                                | StartFailed message -> executionError <- Some(PrerequisiteMissing message)
                                | Exited(_, _, error) ->
                                    let! stillRunning = membership guest.Id (TimeSpan.FromSeconds 30.0) CancellationToken.None
                                    executionError <-
                                        Some(match stillRunning with
                                             | Ok false -> NotRunning "guest is not running"
                                             | Ok true -> NativeFailed error
                                             | Error problem -> problem)
                                | TimedOut
                                | ExitUnconfirmed
                                | Cancelled -> ()
                                match executionError with
                                | Some error -> return failure error
                                | None ->
                                    let output name =
                                        if path = "" then Ok { Text = ""; Bytes = 0L; Truncated = false }
                                        else Sandbox.readOutput (Path.Combine(path, name))
                                    match output "stdout", output "stderr" with
                                    | Error error, _
                                    | _, Error error -> return failure error
                                    | Ok stdout, Ok stderr ->
                                        let values =
                                            staged
                                            |> List.map (fun (host, guest) -> payload [ "host", node host; "guest", node guest ] :> JsonNode)
                                            |> Array.ofList
                                            |> JsonArray
                                        let fields =
                                            [ "status", node (match result with TimedOut -> "timedOut" | Cancelled -> "cancelled" | _ -> "exited")
                                              "guest", node guestState
                                              "stdout", node stdout.Text
                                              "stdoutBytes", node stdout.Bytes
                                              "stdoutTruncated", node stdout.Truncated
                                              "stderr", node stderr.Text
                                              "stderrBytes", node stderr.Bytes
                                              "stderrTruncated", node stderr.Truncated
                                              "inputs", values
                                              "outputPath", node path ]
                                        return success (fields @ (exitCode |> Option.map (fun value -> [ "exitCode", node value ]) |> Option.defaultValue []))
        }

    /// None when an ancestor's attributes cannot be read.
    let private hasReparse (path: string) =
        try
            let mutable current = path
            let mutable found = false
            while not found && not (String.IsNullOrEmpty current) do
                try
                    if (File.GetAttributes current &&& FileAttributes.ReparsePoint) <> enum 0 then found <- true
                with
                | :? FileNotFoundException
                | :? DirectoryNotFoundException -> ()
                current <- Path.GetDirectoryName current
            Some found
        with
        | :? IOException
        | :? UnauthorizedAccessException -> None

    let prepare args token =
        task {
            match args with
            | Error message -> return failure (InvalidInput message)
            | Ok (args: PrepareArguments) ->
                let path = Option.defaultWith HyperV.defaultBasePath args.Path
                let timeoutMs = Option.defaultValue 3600000 args.TimeoutMs
                let rooted (limit: int) (value: string) =
                    try
                        not (isNull value)
                        && value.Length <= limit
                        && value.IndexOfAny(Path.GetInvalidPathChars()) < 0
                        && Path.IsPathFullyQualified value
                        && Path.GetFullPath value = value
                    with _ ->
                        false
                if timeoutMs < 600000 || timeoutMs > 10800000 then
                    return failure (InvalidInput "timeoutMs is out of range")
                elif not (rooted 400 args.Iso) || args.Iso.Length < 3 || not (Char.IsAsciiLetter args.Iso[0] && args.Iso[1] = ':' && args.Iso[2] = '\\') || not (args.Iso.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)) then
                    return failure (InvalidInput "iso must be a drive-letter absolute .iso path")
                elif not (rooted 160 path) || path.EndsWith "\\" || File.Exists path then
                    return failure (InvalidInput "path must be an absolute directory path without a trailing separator")
                elif not (File.Exists args.Iso) then
                    return failure (InvalidInput "iso does not exist")
                else
                    let unresolved = InvalidInput "canonical iso or base path could not be resolved"
                    match hasReparse path with
                    | None -> return failure unresolved
                    | Some true -> return failure (InvalidInput "path must not contain a reparse point")
                    | Some false ->
                        match Containment.isoInsidePath args.Iso path with
                        | None -> return failure unresolved
                        | Some true -> return failure (InvalidInput "iso must be outside the base path")
                        | Some false ->
                            let clock = Diagnostics.Stopwatch.StartNew()
                            let! prepared = HyperV.prepare args.Iso path (TimeSpan.FromMilliseconds(float timeoutMs)) token
                            return
                                match prepared with
                                | Error error -> failure error
                                | Ok reused ->
                                    success
                                        [ "base", node path
                                          "reused", node reused
                                          "durationMs", node (int64 clock.Elapsed.TotalMilliseconds) ]
        }

    let guarded handler args token =
        task {
            try
                return! handler args token
            with
            | :? IOException as error -> return failure (NativeFailed error.Message)
            | :? UnauthorizedAccessException as error -> return failure (NativeFailed error.Message)
        }

    let tools =
        [ McpAdapter.tool<PreflightArguments> "preflight" "Check provider availability and list owned guests." Schemas.preflight (guarded preflight)
          McpAdapter.tool<PrepareArguments> "prepare" "Build or reuse the Hyper-V base disk." Schemas.prepare (guarded prepare)
          McpAdapter.tool<CreateArguments> "create" "Create a sandbox." Schemas.create (guarded create)
          McpAdapter.tool<StartArguments> "start" "Start an owned guest." Schemas.start (guarded start)
          McpAdapter.tool<ExecuteArguments> "execute" "Run a command in an owned guest." Schemas.execute (guarded execute)
          McpAdapter.tool<IdArguments> "status" "Read an owned guest's status." Schemas.id (guarded (handleId status))
          McpAdapter.tool<StartArguments> "connect" "Connect to an owned guest." Schemas.start (guarded connect)
          McpAdapter.tool<IdArguments> "stop" "Stop an owned guest." Schemas.id (guarded (handleId (stopOrDestroy false)))
          McpAdapter.tool<IdArguments> "destroy" "Stop and remove an owned guest." Schemas.id (guarded (handleId (stopOrDestroy true))) ]

    let cleanup () =
        task {
            use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 60.0)
            let clock = Diagnostics.Stopwatch.StartNew()
            let remaining () = max TimeSpan.Zero (TimeSpan.FromSeconds 60.0 - clock.Elapsed)
            for entry in created do
                if not deadline.IsCancellationRequested && Sandbox.readRecord entry.Key |> Option.isSome then
                    let! listed = membership entry.Key (remaining ()) deadline.Token
                    match listed with
                    | Ok true ->
                        let! _ = Sandbox.stop entry.Key (remaining ()) deadline.Token
                        ()
                    | _ -> ()
        }

module Program =
    [<EntryPoint>]
    let main _ =
        try
            task {
                let mutable failed = false
                try do! McpAdapter.runStdio "mcp-store-vm" "1" None Host.tools
                with
                | :? OperationCanceledException -> ()
                | error ->
                    failed <- true
                    Console.Error.WriteLine("vm MCP host failed: " + error.Message)
                do! Host.cleanup ()
                return if failed then 1 else 0
            }
            |> Async.AwaitTask
            |> Async.RunSynchronously
        with error ->
            Console.Error.WriteLine("vm MCP host failed: " + error.Message)
            1
