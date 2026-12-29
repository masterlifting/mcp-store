namespace Mcp.Vm

open System
open System.IO
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks

type HyperVBase = { State: string; Created: string option; Credential: bool }

type HyperVGuestRecord = { Id: string; State: string; Created: string }

type HyperVGuestStatus = { Record: string; State: string; Created: string; Heartbeat: bool }

type HyperVStatus = {
    Available: bool
    Reason: string option
    Base: HyperVBase
    Guests: HyperVGuestRecord list
}

type HyperVExecution = {
    Status: string
    Staged: bool
    ExitCode: int option
    Stdout: byte array
    StdoutBytes: int64
    Stderr: byte array
    StderrBytes: int64
}

[<RequireQualifiedAccess>]
type HyperVExecuteOutcome =
    | Success of HyperVExecution
    | Failure of error: VmError * mayHaveStarted: bool
    | InvalidResponse
    | Interrupted of cancelled: bool * launched: bool
    | ExitUnconfirmed
    | StartFailed of VmError

module HyperV =
    type private Reply = { Ok: bool; Code: string; Step: string; Data: JsonObject }

    type private Call =
        | Replied of Reply
        | Broken of string
        | Interrupted of cancelled: bool * launched: bool
        | Unconfirmed
        | Missing of string

    let defaultBasePath () =
        Path.Combine(Environment.GetFolderPath Environment.SpecialFolder.LocalApplicationData, "Mcp.Vm", "hyper-v", "base")

    let defaultGuestRoot () =
        Path.Combine(Environment.GetFolderPath Environment.SpecialFolder.LocalApplicationData, "Mcp.Vm", "hyper-v", "guests")

    let guestDirectory (id: Guid) = Path.Combine(defaultGuestRoot (), id.ToString "D")

    let private powershell =
        Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")
    let private script () = Path.Combine(AppContext.BaseDirectory, "HyperV.ps1")
    let private codes =
        set [
            "OK"
            "INVALID_INPUT"
            "NOT_OWNED"
            "NOT_RUNNING"
            "UNSUPPORTED"
            "PREREQUISITE_MISSING"
            "NATIVE_FAILED"
            "CONNECT_REQUIRED"
            "BASE_REQUIRED"
            "BUSY"
        ]
    let private states = set [ "absent"; "ready"; "incomplete"; "damaged" ]
    let private runStates = set [ "ready"; "unknown" ]
    let private vmStates =
        set [ "running"; "off"; "paused"; "saved"; "starting"; "stopping"; "reset"; "other"; "absent" ]
    let private recordStates = set [ "pending"; "created" ]
    let private reasons = set [ "module"; "service"; "host"; "membership" ]
    let private outcomes = set [ "committed"; "removed"; "retained" ]

    // Only the allowlisted shape is read; the script's stderr and exceptions never reach a result.
    let private parse operation (output: string) =
        try
            let steps =
                match operation with
                | "preflight" -> set [ "request"; "environment"; "path"; "inspect"; "preflight" ]
                | "reconcile" -> set [ "request"; "path"; "inspect"; "lock"; "reconcile" ]
                | "prepare" ->
                    set [
                        "request"
                        "environment"
                        "path"
                        "iso-required"
                        "iso"
                        "work-required"
                        "work"
                        "inspect"
                        "lock"
                        "reconcile"
                        "reuse"
                        "space"
                        "journal"
                        "copy-iso"
                        "builder"
                        "tpm"
                        "answer"
                        "boot"
                        "install"
                        "verify"
                        "shutdown"
                        "seal"
                        "commit"
                    ]
                | "create" ->
                    set [
                        "request"
                        "environment"
                        "base"
                        "directory"
                        "lock"
                        "record"
                        "disk"
                        "vm"
                        "configure"
                        "start"
                        "commit"
                        "probe"
                    ]
                | "start" -> set [ "request"; "environment"; "directory"; "lock"; "record"; "base"; "vm"; "start"; "probe" ]
                | "stop" -> set [ "request"; "environment"; "directory"; "lock"; "record"; "vm"; "stop" ]
                | "status" -> set [ "request"; "environment"; "directory"; "record"; "vm"; "status" ]
                | "connect" -> set [ "request"; "environment"; "directory"; "lock"; "record"; "vm"; "console" ]
                | "destroy" ->
                    set [
                        "request"
                        "environment"
                        "directory"
                        "lock"
                        "record"
                        "inspect"
                        "vm"
                        "stop"
                        "files"
                        "removed"
                    ]
                | "reconcile-guest" -> set [ "request"; "directory"; "lock"; "reconcile" ]
                | "execute" ->
                    set [
                        "request"
                        "environment"
                        "directory"
                        "lock"
                        "record"
                        "base"
                        "vm"
                        "session"
                        "inputs"
                        "run"
                        "output"
                    ]
                | _ -> Set.empty
            let validLine =
                output.Length <= (if operation = "execute" then 65536 else 16384)
                && output.EndsWith("\n")
                && output.IndexOf('\n') = output.Length - 1
                && (output.IndexOf('\r') = -1
                    || output.IndexOf('\r') = output.Length - 2 && output.LastIndexOf('\r') = output.Length - 2)
            let text (obj: JsonObject) (name: string) =
                match obj[name] with
                | :? JsonValue as value ->
                    match value.TryGetValue<string>() with
                    | true, text -> Some text
                    | _ -> None
                | _ -> None
            let boolean (obj: JsonObject) (name: string) =
                match obj[name] with
                | :? JsonValue as value ->
                    match value.TryGetValue<bool>() with
                    | true, flag -> Some flag
                    | _ -> None
                | _ -> None
            let optionalText (obj: JsonObject) (name: string) predicate = isNull obj[name] || (text obj name |> Option.exists predicate)
            let validData ok code step (data: JsonObject) =
                let optionalNumber (name: string) =
                    not (data.ContainsKey name)
                    || (match data[name] with
                        | :? JsonValue as value ->
                            match value.TryGetValue<int64>() with
                            | true, n -> n >= 0L
                            | _ -> false
                        | _ -> false)
                let common =
                    (not (data.ContainsKey "reason")
                     || (operation = "preflight" && isNull data["reason"])
                     || (text data "reason" |> Option.exists reasons.Contains))
                    && (not (data.ContainsKey "outcome") || (text data "outcome" |> Option.exists outcomes.Contains))
                    && (not (data.ContainsKey "attemptId")
                        || (text data "attemptId" |> Option.exists (fun value -> fst (Guid.TryParseExact(value, "D")))))
                    && optionalNumber "requiredBytes"
                    && optionalNumber "availableBytes"
                    && (not (data.ContainsKey "timeout") || (boolean data "timeout").IsSome)
                let keys = data |> Seq.map (fun pair -> pair.Key) |> Set.ofSeq
                common
                && if not ok then
                       let empty = Set.empty
                       let timeoutSteps =
                           match operation with
                           | "prepare" -> set [ "copy-iso"; "answer"; "boot"; "install"; "shutdown"; "seal" ]
                           | "reconcile" -> set [ "reconcile" ]
                           | _ -> Set.empty
                       let nativeSteps =
                           match operation with
                           | "preflight" -> set [ "request"; "environment"; "path"; "inspect" ]
                           | "reconcile" -> set [ "request"; "path"; "inspect"; "lock"; "reconcile" ]
                           | "prepare" ->
                               set [
                                   "request"
                                   "environment"
                                   "path"
                                   "iso"
                                   "work"
                                   "inspect"
                                   "lock"
                                   "reconcile"
                                   "space"
                                   "journal"
                                   "copy-iso"
                                   "builder"
                                   "tpm"
                                   "answer"
                                   "boot"
                                   "install"
                                   "verify"
                                   "shutdown"
                                   "seal"
                                   "commit"
                               ]
                           | _ -> Set.empty
                       let guestOperations =
                           set [ "create"; "start"; "stop"; "status"; "connect"; "destroy"; "reconcile-guest"; "execute" ]
                       let guestNativeSteps =
                           match operation with
                           | "create" -> set [ "lock"; "record"; "disk"; "vm"; "configure"; "start"; "commit"; "probe" ]
                           | "start" -> set [ "lock"; "vm"; "start"; "probe" ]
                           | "stop" -> set [ "lock"; "vm"; "stop" ]
                           | "status" -> set [ "vm" ]
                           | "connect" -> set [ "lock"; "vm"; "console" ]
                           | "destroy" -> set [ "lock"; "inspect"; "vm"; "stop"; "files" ]
                           | "execute" -> set [ "lock"; "vm"; "session"; "inputs"; "run"; "output" ]
                           | _ -> Set.empty
                       match code, step with
                       | "INVALID_INPUT", "request" -> keys = empty
                       | "INVALID_INPUT", "path" -> keys = empty
                       | "INVALID_INPUT", ("base" | "directory") when guestOperations.Contains operation -> keys = empty
                       | "INVALID_INPUT", ("iso-required" | "iso" | "work-required" | "work" | "inspect") when operation = "prepare" -> keys = empty
                       | "BUSY", "lock" when operation = "prepare" || operation = "reconcile" -> keys = empty
                       | "BUSY", "lock" when guestOperations.Contains operation && operation <> "status" -> keys = empty
                       | "BASE_REQUIRED", "inspect" when operation = "prepare" -> keys = empty
                       | "BASE_REQUIRED", "base" when operation = "create" || operation = "start" || operation = "execute" -> keys = empty
                       | "NOT_RUNNING", "vm" when operation = "execute" -> keys = empty
                       | "PREREQUISITE_MISSING", "environment" when operation = "prepare" ->
                           keys = set [ "reason" ] && (text data "reason" |> Option.exists reasons.Contains)
                       | "PREREQUISITE_MISSING", "environment" when guestOperations.Contains operation && operation <> "reconcile-guest" ->
                           keys = set [ "reason" ] && (text data "reason" |> Option.exists reasons.Contains)
                       | "PREREQUISITE_MISSING", "space" when operation = "prepare" ->
                           keys = set [ "requiredBytes"; "availableBytes" ]
                           && optionalNumber "requiredBytes"
                           && optionalNumber "availableBytes"
                       | "NOT_OWNED", ("record" | "vm") when
                           operation = "start"
                           || operation = "stop"
                           || operation = "status"
                           || operation = "connect"
                           || operation = "execute"
                           ->
                           keys = empty
                       | "NOT_OWNED", "record" when operation = "destroy" -> keys = empty
                       | "NATIVE_FAILED", "reconcile" when operation = "prepare" ->
                           keys = empty
                           || ((keys = set [ "outcome"; "attemptId" ]
                                || (keys = set [ "outcome" ] && text data "outcome" <> Some "committed"))
                               && (text data "outcome" |> Option.exists outcomes.Contains))
                       | "NATIVE_FAILED", _ when nativeSteps.Contains step ->
                           keys = empty
                           || (timeoutSteps.Contains step && keys = set [ "timeout" ] && boolean data "timeout" = Some true)
                       | "NATIVE_FAILED", _ when guestNativeSteps.Contains step ->
                           keys = empty
                           || (operation = "destroy" && keys = set [ "outcome" ] && text data "outcome" = Some "retained")
                       | _ -> false
                   else
                       code = "OK"
                       && match operation with
                          | "prepare" ->
                              keys = set [ "reused" ]
                              && ((step = "reuse" && boolean data "reused" = Some true)
                                  || (step = "commit" && boolean data "reused" = Some false))
                          | "reconcile" ->
                              step = "reconcile"
                              && (keys = set [ "outcome" ] || keys = set [ "outcome"; "attemptId" ])
                              && (text data "outcome" |> Option.exists outcomes.Contains)
                          | "create"
                          | "start" -> step = "probe" && keys = set [ "state" ] && (text data "state" |> Option.exists runStates.Contains)
                          | "stop" -> step = "stop" && keys = Set.empty
                          | "status" ->
                              step = "status"
                              && keys = set [ "record"; "state"; "created"; "heartbeat" ]
                              && (text data "record" |> Option.exists recordStates.Contains)
                              && (text data "state" |> Option.exists vmStates.Contains)
                              && (text data "created"
                                  |> Option.exists (fun value -> value.Length <= 40 && fst (DateTimeOffset.TryParse value)))
                              && (boolean data "heartbeat").IsSome
                          | "connect" -> step = "console" && keys = set [ "console" ] && text data "console" = Some "launched"
                          | "destroy" -> step = "removed" && keys = Set.empty
                          | "execute" ->
                              let snapshot name =
                                  match text data name, data[name + "Bytes"] with
                                  | Some encoded, (:? JsonValue as count) ->
                                      match count.TryGetValue<int64>() with
                                      | true, length when length >= 0L ->
                                          try
                                              let bytes = Convert.FromBase64String encoded
                                              bytes.Length <= 16385 && int64 bytes.Length <= length
                                          with :? FormatException ->
                                              false
                                      | _ -> false
                                  | _ -> false
                              let status = text data "status"
                              let exitValid =
                                  if status = Some "exited" then
                                      match data["exitCode"] with
                                      | :? JsonValue as value -> fst (value.TryGetValue<int>())
                                      | _ -> false
                                  else
                                      isNull data["exitCode"]
                              step = "output"
                              && keys = set [ "status"; "staged"; "exitCode"; "stdout"; "stdoutBytes"; "stderr"; "stderrBytes" ]
                              && (status = Some "exited" || status = Some "timedOut")
                              && (boolean data "staged").IsSome
                              && (status <> Some "exited" || boolean data "staged" = Some true)
                              && exitValid
                              && snapshot "stdout"
                              && snapshot "stderr"
                          | "reconcile-guest" ->
                              step = "reconcile"
                              && keys = set [ "outcome" ]
                              && (text data "outcome" |> Option.exists outcomes.Contains)
                          | "preflight" when step = "preflight" ->
                              match data["base"], data["guests"] with
                              | (:? JsonObject as baseData), (:? JsonArray as guests) ->
                                  let validGuest (guest: JsonNode) =
                                      match guest with
                                      | :? JsonObject as record ->
                                          (record |> Seq.map (fun pair -> pair.Key) |> Set.ofSeq) = set [ "id"; "state"; "created" ]
                                          && (text record "id" |> Option.exists (fun value -> fst (Guid.TryParseExact(value, "D"))))
                                          && (text record "state" |> Option.exists (fun value -> value = "pending" || value = "created"))
                                          && (text record "created"
                                              |> Option.exists (fun value -> value.Length <= 40 && fst (DateTimeOffset.TryParse value)))
                                      | _ -> false
                                  keys = set [ "available"; "reason"; "base"; "guests" ]
                                  && guests.Count <= 64
                                  && (guests |> Seq.forall validGuest)
                                  && (baseData |> Seq.map (fun pair -> pair.Key) |> Set.ofSeq) = set [ "state"; "created"; "credential" ]
                                  && (boolean data "available").IsSome
                                  && data.ContainsKey "reason"
                                  && optionalText data "reason" reasons.Contains
                                  && (text baseData "state" |> Option.exists states.Contains)
                                  && baseData.ContainsKey "created"
                                  && optionalText baseData "created" (fun value -> value.Length <= 40 && fst (DateTimeOffset.TryParse value))
                                  && (boolean baseData "credential").IsSome
                              | _ -> false
                          | _ -> false
            match
                if validLine then
                    JsonNode.Parse(output.Substring(0, output.Length - 1).TrimEnd('\r'))
                else
                    null
            with
            | :? JsonObject as root ->
                match boolean root "ok", text root "code", text root "step", root["data"] with
                | Some ok, Some code, Some step, (:? JsonObject as data) when codes.Contains code && steps.Contains step && validData ok code step data ->
                    Some { Ok = ok; Code = code; Step = step; Data = data }
                | _ -> None
            | _ -> None
        with
        | :? Text.Json.JsonException
        | :? ArgumentException
        | :? InvalidOperationException -> None

    let private call operation (request: JsonObject) (timeout: TimeSpan) token = task {
        let command = {
            FileName = powershell
            Arguments = [
                "-NoProfile"
                "-NonInteractive"
                "-ExecutionPolicy"
                "Bypass"
                "-File"
                script ()
                "-Operation"
                operation
            ]
            Stdin = Some(request.ToJsonString() + "\n")
            MaxOutputChars = if operation = "execute" then 65537 else 16385
            Timeout = timeout
        }
        let! result = NativeProcess.run command token
        return
            match result with
            | Exited(0, output, _) ->
                match parse operation output with
                | Some reply -> Replied reply
                | None -> Broken "no valid response"
            | Exited _ -> Broken "native host exited abnormally"
            | StartFailed _ -> Missing "powershell.exe could not be started"
            | TimedOut -> Interrupted(false, true)
            | Cancelled -> Interrupted(true, true)
            | CancelledBeforeLaunch -> Interrupted(true, false)
            | ExitUnconfirmed -> Unconfirmed
    }

    let private field (data: JsonObject) (name: string) =
        match data[name] with
        | :? JsonValue as value ->
            match value.TryGetValue<string>() with
            | true, text -> Some text
            | _ -> None
        | _ -> None

    let recordExists (id: Guid) : bool = File.Exists(Path.Combine(guestDirectory id, "guest.json"))

    let private flag (data: JsonObject) (name: string) =
        match data[name] with
        | :? JsonValue as value ->
            match value.TryGetValue<bool>() with
            | true, flag -> flag
            | _ -> false
        | _ -> false

    let private number (data: JsonObject) (name: string) =
        match data[name] with
        | :? JsonValue as value ->
            match value.TryGetValue<int64>() with
            | true, number when number >= 0L -> Some number
            | _ -> None
        | _ -> None

    let private request (fields: (string * JsonNode) list) =
        JsonObject(
            fields
            |> List.map (fun (key, value) -> Collections.Generic.KeyValuePair<string, JsonNode>(key, value))
        )

    let private text (value: string) : JsonNode = JsonValue.Create value

    let private guid (value: string option) = value |> Option.filter (fun text -> fst (Guid.TryParseExact(text, "D")))

    let private failed operation (reply: Reply) =
        let step = reply.Step
        match reply.Code with
        | "INVALID_INPUT" ->
            match operation, step with
            | "prepare", "iso-required" -> InvalidInput "iso is required to build a base"
            | "prepare", "iso" -> InvalidInput "iso does not exist"
            | "prepare", "work-required" -> InvalidInput "workPath is required to build a base"
            | "prepare", "work" -> InvalidInput "workPath is not a usable directory"
            | "prepare", "inspect" -> InvalidInput "the base directory contains entries that prepare does not own"
            | _, "base" -> InvalidInput "base must be an absolute directory path without a trailing separator"
            | _, "directory" -> InvalidInput "the guest directory is not usable"
            | _ -> InvalidInput $"hyper-v request was rejected at {step}"
        | "PREREQUISITE_MISSING" ->
            match field reply.Data "reason", number reply.Data "requiredBytes", number reply.Data "availableBytes" with
            | Some reason, _, _ when reasons.Contains reason -> PrerequisiteMissing $"hyper-v is unavailable ({reason})"
            | _, Some required, Some available -> PrerequisiteMissing $"the base or work volume needs {required} free bytes; {available} are available"
            | _ -> PrerequisiteMissing $"hyper-v prerequisite is missing at {step}"
        | "BUSY" when operation <> "prepare" && operation <> "reconcile" -> Busy "another operation holds the guest"
        | "BUSY" -> Busy "another prepare holds the base directory"
        | "BASE_REQUIRED" when operation = "create" || operation = "start" || operation = "execute" -> BaseRequired "the Hyper-V base is missing or not ready"
        | "BASE_REQUIRED" -> BaseRequired "the base directory is damaged; a clean base path is required"
        | "NOT_OWNED" -> NotOwned "guest is not owned"
        | "NOT_RUNNING" -> NotRunning "guest is not running"
        | "NATIVE_FAILED" when operation = "execute" && step = "session" -> NativeFailed "guest is not ready for PowerShell Direct; run start and retry"
        | "NATIVE_FAILED" when operation = "stop" && step = "stop" -> NativeFailed "guest stop was not confirmed"
        | _ -> NativeFailed $"hyper-v operation failed at {step}"
    let preflight (path: string) token : Task<Result<HyperVStatus, VmError>> = task {
        let! result =
            call "preflight" (request [ "path", text path; "guestRoot", text (defaultGuestRoot ()) ]) (TimeSpan.FromSeconds 90.0) token
        return
            match result with
            | Replied reply when reply.Ok ->
                let baseObject =
                    match reply.Data["base"] with
                    | :? JsonObject as value -> value
                    | _ -> JsonObject()
                let state = field baseObject "state" |> Option.filter states.Contains |> Option.defaultValue "damaged"
                let created =
                    field baseObject "created"
                    |> Option.filter (fun value -> value.Length <= 40 && fst (DateTimeOffset.TryParse value))
                let reason = field reply.Data "reason" |> Option.filter reasons.Contains
                let guests =
                    match reply.Data["guests"] with
                    | :? JsonArray as values ->
                        values
                        |> Seq.choose (fun value ->
                            match value with
                            | :? JsonObject as record ->
                                match field record "id", field record "state", field record "created" with
                                | Some id, Some state, Some created -> Some { Id = id; State = state; Created = created }
                                | _ -> None
                            | _ -> None)
                        |> Seq.toList
                    | _ -> []
                Ok {
                    Available = flag reply.Data "available"
                    Reason = reason
                    Base = { State = state; Created = created; Credential = flag baseObject "credential" }
                    Guests = guests
                }
            | Replied reply -> Error(failed "preflight" reply)
            | Missing message -> Error(PrerequisiteMissing message)
            | Broken _ -> Error(NativeFailed "hyper-v preflight failed at response")
            | Interrupted _ -> Error(NativeFailed "hyper-v preflight timed out")
            | Unconfirmed -> Error(NativeFailed "hyper-v preflight exit was not confirmed")
    }

    // The recovery window is fixed; the process boundary enforces it, and a kill's exit confirmation is accounted separately.
    let private recoveryWindow = TimeSpan.FromSeconds 120.0

    type private Recovery =
        | Settled of string * string option
        | RecoveryBusy
        | RecoveryUnknown

    // Runs only after a confirmed native exit, so the reconciliation never races a live prepare.
    let private reconcile path attempt = task {
        let fields = [ "path", text path; "attemptId", text attempt; "budgetSeconds", JsonValue.Create 120 :> JsonNode ]
        let! result = call "reconcile" (request fields) recoveryWindow CancellationToken.None
        return
            match result with
            | Replied reply when reply.Ok ->
                match field reply.Data "outcome" with
                | Some outcome when outcomes.Contains outcome -> Settled(outcome, guid (field reply.Data "attemptId"))
                | _ -> RecoveryUnknown
            | Replied reply when reply.Code = "BUSY" -> RecoveryBusy
            | _ -> RecoveryUnknown
    }

    let private guestFields (id: Guid) = [ "id", text (id.ToString "D"); "directory", text (guestDirectory id) ]

    let private reconcileGuest (id: Guid) = task {
        let fields = guestFields id @ [ "budgetSeconds", JsonValue.Create 60 :> JsonNode ]
        let! result = call "reconcile-guest" (request fields) (TimeSpan.FromSeconds 60.0) CancellationToken.None
        return
            match result with
            | Replied reply when reply.Ok ->
                match field reply.Data "outcome" with
                | Some outcome when outcomes.Contains outcome -> Settled(outcome, None)
                | _ -> RecoveryUnknown
            | Replied reply when reply.Code = "BUSY" -> RecoveryBusy
            | _ -> RecoveryUnknown
    }

    let create (basePath: string) (startup: TimeSpan) token : Task<Result<Guid * string, VmError>> = task {
        let id = Guid.NewGuid()
        let directory = guestDirectory id
        let budget = startup + TimeSpan.FromSeconds 120.0
        let fields =
            guestFields id
            @ [
                "base", text basePath
                "startupTimeoutMs", JsonValue.Create(int startup.TotalMilliseconds) :> JsonNode
                "budgetSeconds", JsonValue.Create(int (Math.Ceiling budget.TotalSeconds)) :> JsonNode
            ]
        let! result = call "create" (request fields) budget token
        let withCleanup reason = task {
            let! recovery = reconcileGuest id
            return
                match recovery with
                | Settled("committed", _) ->
                    Error(
                        NativeFailed
                            $"{reason}; cleanup committed for guest {id}; the VM and its disk exist, readiness is not confirmed; use status, start or connect"
                    )
                | Settled("removed", _) -> Error(NativeFailed $"{reason}; cleanup removed for guest {id}; run create again")
                | RecoveryBusy -> Error(Busy $"another operation holds the guest; cleanup did not run for guest {id}")
                | Settled(outcome, _) ->
                    Error(
                        NativeFailed
                            $"{reason}; cleanup {outcome} for guest {id}; operator action: inspect the VM mcp-vm-{id} and the guest directory {directory} before running create again"
                    )
                | RecoveryUnknown ->
                    Error(
                        NativeFailed
                            $"{reason}; cleanup unknown for guest {id}; operator action: inspect the VM mcp-vm-{id} and the guest directory {directory} before running create again"
                    )
        }
        match result with
        | Replied reply when reply.Ok -> return Ok(id, field reply.Data "state" |> Option.defaultValue "unknown")
        | Replied reply when reply.Code = "NATIVE_FAILED" -> return! withCleanup $"hyper-v create failed at {reply.Step}"
        | Replied reply -> return Error(failed "create" reply)
        | Missing message -> return Error(PrerequisiteMissing message)
        | Broken _ -> return! withCleanup "hyper-v create failed at response"
        | Interrupted _ -> return! withCleanup "hyper-v create was interrupted"
        | Unconfirmed ->
            return
                Error(
                    NativeFailed
                        $"hyper-v create was interrupted; exit was not confirmed; a native process may still run; cleanup did not run for guest {id}; operator action: confirm that no powershell.exe child of the server still runs and inspect the VM mcp-vm-{id} and the guest directory {directory} before running create again"
                )
    }

    let private guestCall operation fields budget token value = task {
        let! result = call operation (request fields) budget token
        return
            match result with
            | Replied reply when reply.Ok -> Ok(value reply.Data)
            | Replied reply -> Error(failed operation reply)
            | Missing message -> Error(PrerequisiteMissing message)
            | Broken _ -> Error(NativeFailed $"hyper-v {operation} failed at response")
            | Interrupted _ -> Error(NativeFailed $"hyper-v {operation} timed out")
            | Unconfirmed -> Error(NativeFailed $"hyper-v {operation} exit was not confirmed")
    }

    let execute
        (id: Guid)
        (name: string)
        (command: string)
        (inputs: (string * string) list)
        (timeoutMs: int)
        (budgetSeconds: int)
        (token: CancellationToken)
        : Task<HyperVExecuteOutcome> = task {
        let inputArray = JsonArray()
        for host, leaf in inputs do
            inputArray.Add(request [ "host", text host; "leaf", text leaf ])
        let fields =
            guestFields id
            @ [
                "name", text name
                "command", text command
                "inputs", inputArray :> JsonNode
                "timeoutMs", JsonValue.Create timeoutMs :> JsonNode
                "budgetSeconds", JsonValue.Create budgetSeconds :> JsonNode
            ]
        let! result = call "execute" (request fields) (TimeSpan.FromSeconds(float budgetSeconds)) token
        return
            match result with
            | Replied reply when reply.Ok ->
                let data = reply.Data
                let exitCode =
                    match data["exitCode"] with
                    | :? JsonValue as value -> Some(value.GetValue<int>())
                    | _ -> None
                HyperVExecuteOutcome.Success {
                    Status = field data "status" |> Option.get
                    Staged = flag data "staged"
                    ExitCode = exitCode
                    Stdout = Convert.FromBase64String(field data "stdout" |> Option.get)
                    StdoutBytes = number data "stdoutBytes" |> Option.get
                    Stderr = Convert.FromBase64String(field data "stderr" |> Option.get)
                    StderrBytes = number data "stderrBytes" |> Option.get
                }
            | Replied reply -> HyperVExecuteOutcome.Failure(failed "execute" reply, reply.Step = "run" || reply.Step = "output")
            | Broken _ -> HyperVExecuteOutcome.InvalidResponse
            | Interrupted(cancelled, launched) -> HyperVExecuteOutcome.Interrupted(cancelled, launched)
            | Unconfirmed -> HyperVExecuteOutcome.ExitUnconfirmed
            | Missing message -> HyperVExecuteOutcome.StartFailed(PrerequisiteMissing message)
    }

    let start (id: Guid) (startup: TimeSpan) token : Task<Result<string, VmError>> =
        let budget = startup + TimeSpan.FromSeconds 60.0
        let fields =
            guestFields id
            @ [
                "startupTimeoutMs", JsonValue.Create(int startup.TotalMilliseconds) :> JsonNode
                "budgetSeconds", JsonValue.Create(int (Math.Ceiling budget.TotalSeconds)) :> JsonNode
            ]
        guestCall "start" fields budget token (fun data -> field data "state" |> Option.defaultValue "unknown")

    let stop (id: Guid) token : Task<Result<unit, VmError>> =
        let fields = guestFields id @ [ "budgetSeconds", JsonValue.Create 120 :> JsonNode ]
        guestCall "stop" fields (TimeSpan.FromSeconds 120.0) token (fun _ -> ())

    let status (id: Guid) token : Task<Result<HyperVGuestStatus, VmError>> =
        guestCall "status" (guestFields id) (TimeSpan.FromSeconds 90.0) token (fun data -> {
            Record = field data "record" |> Option.defaultValue ""
            State = field data "state" |> Option.defaultValue ""
            Created = field data "created" |> Option.defaultValue ""
            Heartbeat = flag data "heartbeat"
        })

    let connect (id: Guid) token : Task<Result<unit, VmError>> =
        guestCall "connect" (guestFields id) (TimeSpan.FromSeconds 60.0) token (fun _ -> ())

    let destroy (id: Guid) token : Task<Result<unit, VmError>> = task {
        let directory = guestDirectory id
        let fields = guestFields id @ [ "budgetSeconds", JsonValue.Create 180 :> JsonNode ]
        let! result = call "destroy" (request fields) (TimeSpan.FromSeconds 180.0) token
        return
            match result with
            | Replied reply when reply.Ok -> Ok()
            | Replied reply when reply.Code = "NATIVE_FAILED" ->
                Error(
                    NativeFailed
                        $"hyper-v destroy failed at {reply.Step}; guest {id} retained; operator action: inspect the VM mcp-vm-{id} and the guest directory {directory}"
                )
            | Replied reply -> Error(failed "destroy" reply)
            | Missing message -> Error(PrerequisiteMissing message)
            | Broken _ ->
                Error(
                    NativeFailed
                        $"hyper-v destroy failed at response; guest {id} retained; operator action: inspect the VM mcp-vm-{id} and the guest directory {directory}"
                )
            | Interrupted _ ->
                Error(
                    NativeFailed
                        $"hyper-v destroy timed out; guest {id} retained; operator action: inspect the VM mcp-vm-{id} and the guest directory {directory}"
                )
            | Unconfirmed ->
                Error(
                    NativeFailed
                        $"hyper-v destroy exit was not confirmed; a native process may still run; guest {id} retained; operator action: confirm that no powershell.exe child of the server still runs and inspect the VM mcp-vm-{id} and the guest directory {directory}"
                )
    }

    // Ok true: an existing base was reused; Ok false: a new base was built.
    let prepare (iso: string option) (path: string) (workPath: string option) (budget: TimeSpan) token : Task<Result<bool, VmError>> = task {
        let attempt = Guid.NewGuid().ToString "D"
        let seconds = int (Math.Ceiling budget.TotalSeconds)
        let fields = [
            "iso", (iso |> Option.map text |> Option.defaultValue null)
            "workPath", (workPath |> Option.map text |> Option.defaultValue null)
            "path", text path
            "attemptId", text attempt
            "budgetSeconds", JsonValue.Create seconds :> JsonNode
        ]
        let! result = call "prepare" (request fields) budget token
        let workDirectory =
            match workPath with
            | Some work -> $"the work directory {work}\\mcp-vm-base-{attempt}"
            | None -> "the work directory named in the journal, when one exists"
        let withCleanup (reason: string) = task {
            let! recovery = reconcile path attempt
            return
                match recovery with
                | Settled("committed", _) ->
                    Error(NativeFailed $"{reason}; cleanup committed for attempt {attempt}; the base is usable and the next prepare on this path returns it")
                | Settled("removed", _) -> Error(NativeFailed $"{reason}; cleanup removed for attempt {attempt}; run prepare again")
                | RecoveryBusy -> Error(Busy $"another prepare holds the base directory; cleanup did not run for attempt {attempt}")
                | Settled(outcome, journalAttempt) ->
                    let inspected = journalAttempt |> Option.defaultValue attempt
                    let directories =
                        if inspected = attempt then
                            $"the base directory {path} and {workDirectory}"
                        else
                            "the base directory and the work directory recorded in its journal"
                    Error(
                        NativeFailed
                            $"{reason}; cleanup {outcome} for attempt {attempt}; operator action: inspect the builder VM mcp-vm-base-{inspected}, {directories} before running prepare again"
                    )
                | RecoveryUnknown ->
                    Error(
                        NativeFailed
                            $"{reason}; cleanup unknown for attempt {attempt}; operator action: inspect the builder VM mcp-vm-base-{attempt}, the base directory {path} and {workDirectory} before running prepare again"
                    )
        }
        match result with
        | Replied reply when reply.Ok -> return Ok(flag reply.Data "reused")
        // The entry reconciliation belongs to an earlier attempt and keeps its own outcome and attempt id.
        | Replied reply when reply.Code = "NATIVE_FAILED" && reply.Step = "reconcile" && (field reply.Data "outcome").IsSome ->
            let outcome =
                field reply.Data "outcome" |> Option.filter outcomes.Contains |> Option.defaultValue "unknown"
            match guid (field reply.Data "attemptId") with
            | Some earlier ->
                return
                    Error(
                        NativeFailed
                            $"hyper-v prepare failed at reconcile; cleanup of the earlier attempt {earlier} was {outcome}; operator action: inspect the builder VM mcp-vm-base-{earlier}, the base directory and the work directory named in the journal, when one exists, before running prepare again"
                    )
            | None ->
                return
                    Error(
                        NativeFailed
                            $"hyper-v prepare failed at reconcile; cleanup of an earlier attempt was {outcome}; operator action: inspect the builder VM, the base directory and the work directory named in the journal, when one exists, before running prepare again"
                    )
        | Replied reply when reply.Code = "NATIVE_FAILED" -> return! withCleanup $"hyper-v prepare failed at {reply.Step}"
        | Replied reply -> return Error(failed "prepare" reply)
        | Missing message -> return Error(PrerequisiteMissing message)
        | Broken _ -> return! withCleanup "hyper-v prepare failed at response"
        | Interrupted _ -> return! withCleanup "hyper-v prepare was interrupted"
        | Unconfirmed ->
            return
                Error(
                    NativeFailed
                        $"hyper-v prepare was interrupted; exit was not confirmed; a native process may still run; cleanup did not run for attempt {attempt}; operator action: confirm that no powershell.exe child of the server still runs and inspect the builder VM mcp-vm-base-{attempt}, the base directory {path} and {workDirectory} before running prepare again"
                )
    }
