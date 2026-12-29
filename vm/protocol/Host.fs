namespace Mcp.Vm

open System
open System.Collections.Generic
open System.IO
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks

type PreflightArguments = { Provider: string option }

type CreateArguments = { Provider: string option; Base: string option; StartupTimeoutMs: int option }

type StartArguments = { Id: string; StartupTimeoutMs: int option }

type ExecuteArguments = {
    Id: string
    Command: string
    Inputs: string list option
    RunAs: string option
    TimeoutMs: int option
}

type IdArguments = { Id: string }

type PrepareArguments = {
    Iso: string option
    Path: string option
    WorkPath: string option
    TimeoutMs: int option
}

module Schemas =
    let prepare =
        """{"type":"object","additionalProperties":false,"properties":{"iso":{"type":"string","minLength":1,"maxLength":400},"path":{"type":"string","minLength":1,"maxLength":160},"workPath":{"type":"string","minLength":1,"maxLength":160,"description":"Work directory for attempt files, required only when a base is built."},"timeoutMs":{"type":"integer","minimum":600000,"maximum":10800000,"default":3600000}}}"""

    let preflight =
        """{"type":"object","additionalProperties":false,"properties":{"provider":{"type":"string","enum":["sandbox","hyper-v"]}}}"""

    let create =
        """{"type":"object","additionalProperties":false,"properties":{"provider":{"type":"string","enum":["sandbox","hyper-v"]},"base":{"type":"string","minLength":1,"maxLength":160},"startupTimeoutMs":{"type":"integer","minimum":10000,"maximum":600000,"default":120000}}}"""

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

    let executing = Collections.Concurrent.ConcurrentDictionary<Guid, unit>()

    let withHyperVGate id action = task {
        if not (executing.TryAdd(id, ())) then
            return failure (Busy "another operation holds the guest")
        else
            try
                return! action ()
            finally
                executing.TryRemove id |> ignore
    }

    type Owned =
        | SandboxGuest of Guest
        | HyperVGuest of Guid

    let owned text =
        match Guid.TryParseExact(text, "D") with
        | false, _ -> Error(InvalidInput "id must be a GUID")
        | true, id ->
            match Sandbox.recordExists id, HyperV.recordExists id with
            | true, true -> Error(NativeFailed "guest record is ambiguous")
            | true, false ->
                match Sandbox.readRecord id with
                | Some guest -> Ok(SandboxGuest guest)
                | None -> Error(NotOwned "guest is not owned")
            | false, true -> Ok(HyperVGuest id)
            | false, false -> Error(NotOwned "guest is not owned")

    let rooted (limit: int) (value: string) =
        try
            not (isNull value)
            && value.Length <= limit
            && value.IndexOfAny(Path.GetInvalidPathChars()) < 0
            && value.Length >= 3
            && Char.IsAsciiLetter value[0]
            && value[1] = ':'
            && value[2] = '\\'
            && Path.IsPathFullyQualified value
            && Path.GetFullPath value = value
        with _ ->
            false

    let startupTimeout value =
        match value with
        | Some value when value < 10000 || value > 600000 -> Error(InvalidInput "startupTimeoutMs is out of range")
        | _ -> Ok(TimeSpan.FromMilliseconds(float (Option.defaultValue 120000 value)))

    let recordFields (guest: Guest) = [
        "id", node (string guest.Id)
        "provider", node (Vm.providerName guest.Provider)
        "created", node (guest.Created.ToString("O"))
        "connected", node guest.Connected
    ]

    let membership id timeout token = task {
        let! result = Sandbox.list timeout token
        return
            match result with
            | Exited(0, output, _) -> Vm.listed id output
            | StartFailed message -> Error(PrerequisiteMissing message)
            | Exited(_, _, error) -> Error(NativeFailed error)
            | TimedOut -> Error(NativeFailed "wsb list timed out")
            | Cancelled
            | CancelledBeforeLaunch
            | ExitUnconfirmed -> Error(NativeFailed "wsb list was cancelled")
    }

    let stop id = task {
        let clock = Diagnostics.Stopwatch.StartNew()
        let timeout = TimeSpan.FromSeconds 30.0
        let! result = Sandbox.stop id timeout CancellationToken.None
        match result with
        | Exited(0, _, _) -> return Ok()
        | StartFailed message -> return Error(PrerequisiteMissing message)
        | _ when clock.Elapsed < timeout ->
            let! after = membership id (timeout - clock.Elapsed) CancellationToken.None
            return
                match after with
                | Ok false -> Ok()
                | _ -> Error(NativeFailed "guest stop was not confirmed")
        | _ -> return Error(NativeFailed "guest stop was not confirmed")
    }

    let handleId sandboxAction hyperVAction args token = task {
        match args with
        | Error message -> return failure (InvalidInput message)
        | Ok(args: IdArguments) ->
            match owned args.Id with
            | Error error -> return failure error
            | Ok(HyperVGuest id) -> return! hyperVAction id token
            | Ok(SandboxGuest guest) ->
                match guest.Provider with
                | HyperV -> return failure (Unsupported "hyper-v is not supported")
                | Sandbox -> return! sandboxAction guest token
    }

    let status (guest: Guest) token = task {
        let! running = membership guest.Id (TimeSpan.FromSeconds 30.0) token
        return
            match running with
            | Error error -> failure error
            | Ok running -> success (recordFields guest @ [ "running", node running ])
    }

    let stopOrDestroy destroy (guest: Guest) _ = task {
        let! stopped = stop guest.Id
        match stopped with
        | Error error ->
            return
                failure (
                    if destroy then
                        NativeFailed "guest stop was not confirmed; directory retained"
                    else
                        error
                )
        | Ok() ->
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

    let hyperVStatus id token = task {
        let! result = HyperV.status id token
        return
            match result with
            | Error error -> failure error
            | Ok status ->
                success [
                    "id", node (string id)
                    "provider", node "hyper-v"
                    "created", node status.Created
                    "record", node status.Record
                    "state", node status.State
                    "heartbeat", node status.Heartbeat
                ]
    }

    let hyperVStopOrDestroy destroy id token =
        withHyperVGate id (fun () -> task {
            let! result = if destroy then HyperV.destroy id token else HyperV.stop id token
            return
                match result with
                | Error error -> failure error
                | Ok() ->
                    if destroy then
                        success [ "id", node (string id); "removed", node true ]
                    else
                        success [ "id", node (string id); "running", node false ]
        })

    let start args token = task {
        match args with
        | Error message -> return failure (InvalidInput message)
        | Ok(args: StartArguments) ->
            match owned args.Id with
            | Error error -> return failure error
            | Ok(HyperVGuest id) ->
                match startupTimeout args.StartupTimeoutMs with
                | Error error -> return failure error
                | Ok timeout ->
                    return!
                        withHyperVGate id (fun () -> task {
                            let! result = HyperV.start id timeout token
                            return
                                match result with
                                | Error error -> failure error
                                | Ok state -> success [ "id", node (string id); "state", node state ]
                        })
            | Ok(SandboxGuest guest) ->
                match guest.Provider with
                | HyperV -> return failure (Unsupported "hyper-v is not supported")
                | Sandbox ->
                    match args.StartupTimeoutMs with
                    | Some value when value < 10000 || value > 600000 -> return failure (InvalidInput "startupTimeoutMs is out of range")
                    | _ -> return failure (Unsupported "sandbox cannot restart")
    }

    let preflight args token = task {
        match args with
        | Error message -> return failure (InvalidInput message)
        | Ok(args: PreflightArguments) ->
            match Vm.provider args.Provider with
            | Error error -> return failure error
            | Ok HyperV ->
                let! status = HyperV.preflight (HyperV.defaultBasePath ()) token
                match status with
                | Error error -> return failure error
                | Ok status ->
                    let optional (value: string option) =
                        match value with
                        | Some text -> node text
                        | None -> null
                    let baseState =
                        payload [
                            "state", node status.Base.State
                            "created", optional status.Base.Created
                            "credential", node status.Base.Credential
                            "path", node (HyperV.defaultBasePath ())
                        ]
                    let provider =
                        match status.Reason with
                        | Some reason when not status.Available -> [ "available", node false; "reason", node reason ]
                        | _ -> [ "available", node status.Available ]
                    let guests =
                        status.Guests
                        |> List.map (fun guest -> payload [ "id", node guest.Id; "state", node guest.State; "created", node guest.Created ] :> JsonNode)
                        |> Array.ofList
                        |> JsonArray
                    return success [ "providers", payload [ "hyper-v", payload (provider @ [ "base", baseState ]) ]; "owned", guests ]
            | Ok Sandbox ->
                let! version = Sandbox.version (TimeSpan.FromSeconds 30.0) token
                let available, text, reason =
                    match version with
                    | Exited(0, output, _) -> true, output.Trim(), ""
                    | StartFailed message -> false, "", message
                    | Exited(_, _, error) -> false, "", error
                    | _ -> false, "", "wsb version unavailable"
                let sandbox =
                    if available then
                        payload [ "available", node true; "version", node text ]
                    else
                        payload [ "available", node false; "reason", node reason ]
                let ids = Sandbox.owned () |> List.map (string >> node) |> Array.ofList |> JsonArray
                return success [ "providers", payload [ "sandbox", sandbox ]; "owned", ids ]
    }

    let created = Collections.Concurrent.ConcurrentDictionary<Guid, unit>()

    let create args token = task {
        match args with
        | Error message -> return failure (InvalidInput message)
        | Ok(args: CreateArguments) ->
            match Vm.provider args.Provider, startupTimeout args.StartupTimeoutMs with
            | Error error, _
            | _, Error error -> return failure error
            | Ok HyperV, Ok timeout ->
                let basePath = Option.defaultWith HyperV.defaultBasePath args.Base
                if not (rooted 160 basePath) || basePath.EndsWith "\\" || File.Exists basePath then
                    return failure (InvalidInput "base must be an absolute directory path without a trailing separator")
                else
                    let! result = HyperV.create basePath timeout token
                    return
                        match result with
                        | Error error -> failure error
                        | Ok(id, state) -> success [ "id", node (string id); "state", node state ]
            | Ok Sandbox, Ok timeout ->
                try
                    let guest = {
                        Provider = Sandbox
                        Id = Guid.NewGuid()
                        Created = DateTimeOffset.UtcNow
                        Connected = false
                    }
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
                            if ready then
                                state <- Ready
                        | Error _ -> ()
                    | _ -> ()
                    if state <> Ready && not token.IsCancellationRequested then
                        let grace = TimeSpan.FromSeconds 15.0
                        let reconciliation = Diagnostics.Stopwatch.StartNew()
                        let! listed = membership guest.Id grace token
                        let! finalReady = task {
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
                    return
                        success [
                            "id", node (string guest.Id)
                            "state",
                            node (
                                match state with
                                | Ready -> "ready"
                                | Failed -> "failed"
                                | Unknown -> "unknown"
                            )
                            "inPath", node (Sandbox.inputPath guest.Id)
                            "outPath", node (Sandbox.outputPath guest.Id)
                            "guestInPath", node Vm.guestInPath
                            "guestOutPath", node Vm.guestOutPath
                        ]
                with
                | :? IOException as error -> return failure (NativeFailed error.Message)
                | :? UnauthorizedAccessException as error -> return failure (NativeFailed error.Message)
    }

    let connect args token = task {
        match args with
        | Error message -> return failure (InvalidInput message)
        | Ok(args: StartArguments) ->
            match owned args.Id with
            | Error error -> return failure error
            | Ok(HyperVGuest id) ->
                return!
                    withHyperVGate id (fun () -> task {
                        let! result = HyperV.connect id token
                        return
                            match result with
                            | Error error -> failure error
                            | Ok() -> success [ "id", node (string id); "console", node "launched" ]
                    })
            | Ok(SandboxGuest guest) ->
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
                            let! ready, probe =
                                Sandbox.readiness guest.Id "ExistingLogin" (max TimeSpan.Zero (timeout - clock.Elapsed)) token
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

    let checkHyperVInput (total: int64 ref) (source: string) =
        let entries = Stack<IEnumerator<string>>()
        let mutable next = Some source
        let mutable error = None
        try
            while error.IsNone && (next.IsSome || entries.Count > 0) do
                match next with
                | Some path ->
                    next <- None
                    let attributes = File.GetAttributes path
                    if attributes.HasFlag FileAttributes.ReparsePoint then
                        error <- Some(InvalidInput $"input is a reparse point: {path}")
                    elif attributes.HasFlag FileAttributes.Directory then
                        entries.Push((Directory.EnumerateFileSystemEntries path).GetEnumerator())
                    else
                        use file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
                        if file.Length > 256L * 1024L * 1024L - total.Value then
                            error <- Some(InvalidInput $"input exceeds total size limit: {path}")
                        else
                            total.Value <- total.Value + file.Length
                | None ->
                    let current = entries.Peek()
                    if current.MoveNext() then
                        next <- Some current.Current
                    else
                        entries.Pop().Dispose()
            match error with
            | Some e -> Error e
            | None -> Ok()
        finally
            while entries.Count > 0 do
                entries.Pop().Dispose()

    let hyperVExecute id (args: ExecuteArguments) token = task {
        let inputs = Option.defaultValue [] args.Inputs
        let timeout = Option.defaultValue 900000 args.TimeoutMs
        if isNull args.Command || args.Command.Length < 1 || args.Command.Length > 8000 then
            return failure (InvalidInput "command must have 1 to 8000 characters")
        elif timeout < 1000 || timeout > 43200000 then
            return failure (InvalidInput "timeoutMs is out of range")
        elif inputs.Length > 32 || inputs |> List.exists (fun path -> isNull path || path.Length > 1024) then
            return failure (InvalidInput "inputs are invalid")
        elif args.RunAs.IsSome then
            return failure (Unsupported "runAs is not supported for hyper-v")
        else
            let names = HashSet<string>(StringComparer.OrdinalIgnoreCase)
            let total = ref 0L
            let mutable checkedInputs = []
            let mutable inputError = None
            for source in inputs do
                if inputError.IsNone then
                    try
                        let full = Path.GetFullPath source
                        let leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator full)
                        let originalLeaf = Path.GetFileName(Path.TrimEndingDirectorySeparator source)
                        if
                            String.IsNullOrWhiteSpace originalLeaf
                            || originalLeaf = "."
                            || originalLeaf = ".."
                            || String.IsNullOrWhiteSpace leaf
                            || leaf = "."
                            || leaf = ".."
                            || not (names.Add leaf)
                        then
                            inputError <- Some(InvalidInput $"invalid or duplicate input: {source}")
                        else
                            match checkHyperVInput total full with
                            | Error error -> inputError <- Some error
                            | Ok() -> checkedInputs <- (source, full, leaf) :: checkedInputs
                    with
                    | :? IOException as error -> inputError <- Some(InvalidInput $"input {source}: {error.Message}")
                    | :? UnauthorizedAccessException as error -> inputError <- Some(InvalidInput $"input {source}: {error.Message}")
                    | :? ArgumentException as error -> inputError <- Some(InvalidInput $"input {source}: {error.Message}")
                    | :? NotSupportedException as error -> inputError <- Some(InvalidInput $"input {source}: {error.Message}")
            match inputError with
            | Some error -> return failure error
            | None when not (executing.TryAdd(id, ())) -> return failure (Busy "another operation holds the guest")
            | None ->
                try
                    let checkedInputs = List.rev checkedInputs
                    let name = Guid.NewGuid().ToString("N")
                    let budget = max 30 ((timeout + 999) / 1000 + 20)
                    let nativeInputs = checkedInputs |> List.map (fun (_, full, leaf) -> full, leaf)
                    let! outcome =
                        HyperV.execute id name (Vm.commandArguments name args.Command) nativeInputs timeout budget token
                    let shouldStop =
                        match outcome with
                        | HyperVExecuteOutcome.Success result -> result.Status = "timedOut" && result.Staged
                        | HyperVExecuteOutcome.Failure(_, true)
                        | HyperVExecuteOutcome.InvalidResponse
                        | HyperVExecuteOutcome.Interrupted(_, true) -> true
                        | _ -> false
                    let! stopped = task {
                        if shouldStop then
                            let! result = HyperV.stop id CancellationToken.None
                            return Some(Result.isOk result)
                        else
                            return None
                    }
                    let appendStop error =
                        let suffix =
                            if stopped = Some true then
                                "; the guest was stopped"
                            else
                                "; the guest stop was not confirmed; stop the guest"
                        match error with
                        | InvalidInput m -> InvalidInput(m + suffix)
                        | NotOwned m -> NotOwned(m + suffix)
                        | NotRunning m -> NotRunning(m + suffix)
                        | Unsupported m -> Unsupported(m + suffix)
                        | PrerequisiteMissing m -> PrerequisiteMissing(m + suffix)
                        | NativeFailed m -> NativeFailed(m + suffix)
                        | ConnectRequired m -> ConnectRequired(m + suffix)
                        | BaseRequired m -> BaseRequired(m + suffix)
                        | Busy m -> Busy(m + suffix)
                    let result status staged exitCode stdout stderr =
                        let values =
                            (if staged then checkedInputs else [])
                            |> List.map (fun (host, _, leaf) ->
                                payload [ "host", node host; "guest", node (Vm.guestInPath + @"\" + name + @"\" + leaf) ] :> JsonNode)
                            |> Array.ofList
                            |> JsonArray
                        let fields = [
                            "status", node status
                            "guest",
                            node (
                                match stopped with
                                | Some true -> "stopped"
                                | Some false -> "stopUnconfirmed"
                                | None -> "running"
                            )
                            "stdout", node stdout.Text
                            "stdoutBytes", node stdout.Bytes
                            "stdoutTruncated", node stdout.Truncated
                            "stderr", node stderr.Text
                            "stderrBytes", node stderr.Bytes
                            "stderrTruncated", node stderr.Truncated
                            "inputs", values
                            "outputPath", node (Vm.guestOutPath + @"\" + name)
                        ]
                        success (
                            fields
                            @ (exitCode |> Option.map (fun value -> [ "exitCode", node value ]) |> Option.defaultValue [])
                        )
                    return
                        match outcome with
                        | HyperVExecuteOutcome.Success execution ->
                            result
                                execution.Status
                                execution.Staged
                                execution.ExitCode
                                (Sandbox.decodeOutput execution.StdoutBytes execution.Stdout execution.Stdout.Length)
                                (Sandbox.decodeOutput execution.StderrBytes execution.Stderr execution.Stderr.Length)
                        | HyperVExecuteOutcome.Interrupted(cancelled, _) ->
                            let empty = Sandbox.decodeOutput 0L [||] 0
                            result (if cancelled then "cancelled" else "timedOut") false None empty empty
                        | HyperVExecuteOutcome.ExitUnconfirmed ->
                            failure (NativeFailed "confirm that no powershell.exe child of the server runs, then stop the guest")
                        | HyperVExecuteOutcome.InvalidResponse -> failure (appendStop (NativeFailed "hyper-v execute failed at response"))
                        | HyperVExecuteOutcome.Failure(error, _) -> failure (if shouldStop then appendStop error else error)
                        | HyperVExecuteOutcome.StartFailed error -> failure error
                finally
                    executing.TryRemove id |> ignore
    }

    let execute args token = task {
        match args with
        | Error message -> return failure (InvalidInput message)
        | Ok(args: ExecuteArguments) ->
            match owned args.Id with
            | Error error -> return failure error
            | Ok(HyperVGuest id) -> return! hyperVExecute id args token
            | Ok(SandboxGuest guest) ->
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
                        let! checkedRunning =
                            membership guest.Id (max TimeSpan.Zero (TimeSpan.FromMilliseconds(float timeout) - clock.Elapsed)) linked.Token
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
                                | Error _ when linked.IsCancellationRequested -> result <- if token.IsCancellationRequested then Cancelled else TimedOut
                                | Error error -> stagingError <- Some error
                                | Ok values ->
                                    staged <- values
                                    let budgetLeft () = max TimeSpan.Zero (TimeSpan.FromMilliseconds(float timeout) - clock.Elapsed)
                                    let nativeRunAs = if runAs = "system" then "System" else "ExistingLogin"
                                    let interrupted () = if token.IsCancellationRequested then Cancelled else TimedOut
                                    let ended () = linked.IsCancellationRequested || budgetLeft () = TimeSpan.Zero
                                    let! shared = task {
                                        if values.IsEmpty then
                                            return Exited(0, "", "")
                                        elif ended () then
                                            return Cancelled
                                        else
                                            return!
                                                Sandbox.share
                                                    guest.Id
                                                    (Path.Combine(Sandbox.inputPath guest.Id, name))
                                                    (Vm.guestInPath + @"\" + name)
                                                    (budgetLeft ())
                                                    linked.Token
                                    }
                                    match shared with
                                    | _ when ended () -> result <- interrupted ()
                                    | Exited(0, _, _) ->
                                        let! execution =
                                            Sandbox.exec guest.Id (Some Vm.guestOutPath) (Vm.command name args.Command) nativeRunAs (budgetLeft ()) linked.Token
                                        result <-
                                            if execution = Cancelled && not token.IsCancellationRequested then
                                                TimedOut
                                            else
                                                execution
                                    | Exited(code, _, error) -> stagingError <- Some(NativeFailed $"wsb share failed with exit code {code}: {error}")
                                    | StartFailed message -> stagingError <- Some(PrerequisiteMissing message)
                                    | TimedOut -> result <- TimedOut
                                    | ExitUnconfirmed
                                    | CancelledBeforeLaunch
                                    | Cancelled -> result <- if token.IsCancellationRequested then Cancelled else TimedOut
                            with
                            | :? OperationCanceledException -> result <- if token.IsCancellationRequested then Cancelled else TimedOut
                            | :? IOException as error -> stagingError <- Some(NativeFailed error.Message)
                            | :? UnauthorizedAccessException as error -> stagingError <- Some(NativeFailed error.Message)
                            match stagingError with
                            | Some error -> return failure error
                            | None ->
                                let interrupted = result = TimedOut || result = Cancelled
                                let! guestState = task {
                                    if interrupted then
                                        let! stopped = stop guest.Id
                                        return
                                            match stopped with
                                            | Ok() -> "stopped"
                                            | Error _ -> "stopUnconfirmed"
                                    else
                                        return "running"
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
                                            Some(
                                                match stillRunning with
                                                | Ok false -> NotRunning "guest is not running"
                                                | Ok true -> error
                                                | Error problem -> problem
                                            )
                                | StartFailed message -> executionError <- Some(PrerequisiteMissing message)
                                | Exited(_, _, error) ->
                                    let! stillRunning = membership guest.Id (TimeSpan.FromSeconds 30.0) CancellationToken.None
                                    executionError <-
                                        Some(
                                            match stillRunning with
                                            | Ok false -> NotRunning "guest is not running"
                                            | Ok true -> NativeFailed error
                                            | Error problem -> problem
                                        )
                                | TimedOut
                                | ExitUnconfirmed
                                | CancelledBeforeLaunch
                                | Cancelled -> ()
                                match executionError with
                                | Some error -> return failure error
                                | None ->
                                    let output name =
                                        if path = "" then
                                            Ok { Text = ""; Bytes = 0L; Truncated = false }
                                        else
                                            Sandbox.readOutput (Path.Combine(path, name))
                                    match output "stdout", output "stderr" with
                                    | Error error, _
                                    | _, Error error -> return failure error
                                    | Ok stdout, Ok stderr ->
                                        let values =
                                            staged
                                            |> List.map (fun (host, guest) -> payload [ "host", node host; "guest", node guest ] :> JsonNode)
                                            |> Array.ofList
                                            |> JsonArray
                                        let fields = [
                                            "status",
                                            node (
                                                match result with
                                                | TimedOut -> "timedOut"
                                                | Cancelled -> "cancelled"
                                                | _ -> "exited"
                                            )
                                            "guest", node guestState
                                            "stdout", node stdout.Text
                                            "stdoutBytes", node stdout.Bytes
                                            "stdoutTruncated", node stdout.Truncated
                                            "stderr", node stderr.Text
                                            "stderrBytes", node stderr.Bytes
                                            "stderrTruncated", node stderr.Truncated
                                            "inputs", values
                                            "outputPath", node path
                                        ]
                                        return
                                            success (
                                                fields
                                                @ (exitCode |> Option.map (fun value -> [ "exitCode", node value ]) |> Option.defaultValue [])
                                            )
    }

    let prepare args token = task {
        match args with
        | Error message -> return failure (InvalidInput message)
        | Ok(args: PrepareArguments) ->
            let path = Option.defaultWith HyperV.defaultBasePath args.Path
            let timeoutMs = Option.defaultValue 3600000 args.TimeoutMs
            if timeoutMs < 600000 || timeoutMs > 10800000 then
                return failure (InvalidInput "timeoutMs is out of range")
            elif
                args.Iso
                |> Option.exists (fun iso -> not (rooted 400 iso) || not (iso.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)))
            then
                return failure (InvalidInput "iso must be a drive-letter absolute .iso path")
            elif not (rooted 160 path) || path.EndsWith "\\" || File.Exists path then
                return failure (InvalidInput "path must be an absolute directory path without a trailing separator")
            elif
                args.WorkPath
                |> Option.exists (fun work ->
                    not (rooted 160 work)
                    || work.EndsWith "\\"
                    || File.Exists work
                    || work.Equals(path, StringComparison.OrdinalIgnoreCase)
                    || work.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith(work + "\\", StringComparison.OrdinalIgnoreCase))
            then
                return failure (InvalidInput "workPath must be an absolute directory path separate from the base directory without a trailing separator")
            else
                let clock = Diagnostics.Stopwatch.StartNew()
                let! prepared =
                    HyperV.prepare args.Iso path args.WorkPath (TimeSpan.FromMilliseconds(float timeoutMs)) token
                return
                    match prepared with
                    | Error error -> failure error
                    | Ok reused ->
                        success [
                            "base", node path
                            "reused", node reused
                            "durationMs", node (int64 clock.Elapsed.TotalMilliseconds)
                        ]
    }

    let guarded handler args token = task {
        try
            return! handler args token
        with
        | :? IOException as error -> return failure (NativeFailed error.Message)
        | :? UnauthorizedAccessException as error -> return failure (NativeFailed error.Message)
    }

    let tools = [
        McpAdapter.tool<PreflightArguments> "preflight" "Check provider availability and list owned guests." Schemas.preflight (guarded preflight)
        McpAdapter.tool<PrepareArguments> "prepare" "Build or reuse the Hyper-V base disk." Schemas.prepare (guarded prepare)
        McpAdapter.tool<CreateArguments> "create" "Create a guest." Schemas.create (guarded create)
        McpAdapter.tool<StartArguments> "start" "Start an owned guest." Schemas.start (guarded start)
        McpAdapter.tool<ExecuteArguments> "execute" "Run a command in an owned guest." Schemas.execute (guarded execute)
        McpAdapter.tool<IdArguments> "status" "Read an owned guest's status." Schemas.id (guarded (handleId status hyperVStatus))
        McpAdapter.tool<StartArguments> "connect" "Connect to an owned guest." Schemas.start (guarded connect)
        McpAdapter.tool<IdArguments> "stop" "Stop an owned guest." Schemas.id (guarded (handleId (stopOrDestroy false) (hyperVStopOrDestroy false)))
        McpAdapter.tool<IdArguments> "destroy" "Stop and remove an owned guest." Schemas.id (guarded (handleId (stopOrDestroy true) (hyperVStopOrDestroy true)))
    ]

    let cleanup () = task {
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
                try
                    do! McpAdapter.runStdio "mcp-store-vm" "1" None Host.tools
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
