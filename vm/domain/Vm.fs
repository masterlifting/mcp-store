namespace Mcp.Vm

open System
open System.Security
open System.Text.Json

type Provider =
    | Sandbox
    | HyperV

type VmError =
    | InvalidInput of string
    | NotOwned of string
    | NotRunning of string
    | Unsupported of string
    | PrerequisiteMissing of string
    | NativeFailed of string
    | ConnectRequired of string

type Guest =
    { Provider: Provider
      Id: Guid
      Created: DateTimeOffset
      Connected: bool }

type Reconciliation =
    | Ready
    | Failed
    | Unknown

module Vm =
    let guestInPath = @"C:\vm\in"
    let guestOutPath = @"C:\vm\out"

    let providerName provider =
        match provider with
        | Sandbox -> "sandbox"
        | HyperV -> "hyper-v"

    let provider value =
        match value with
        | None
        | Some "sandbox" -> Ok Sandbox
        | Some "hyper-v" -> Ok HyperV
        | Some _ -> Error(InvalidInput "provider must be sandbox or hyper-v")

    let listed (id: Guid) (text: string) =
        try
            use document = JsonDocument.Parse text
            let entries = document.RootElement.GetProperty("WindowsSandboxEnvironments")
            if entries.ValueKind <> JsonValueKind.Array then
                Error(NativeFailed "invalid wsb list response")
            else
                entries.EnumerateArray()
                |> Seq.map (fun entry -> Guid.Parse(entry.GetProperty("Id").GetString()))
                |> Seq.contains id
                |> Ok
        with
        | :? JsonException
        | :? InvalidOperationException
        | :? Collections.Generic.KeyNotFoundException
        | :? FormatException
        | :? ArgumentNullException -> Error(NativeFailed "invalid wsb list response")

    let reconcile membership readiness =
        match membership, readiness with
        | Ok false, _ -> Failed
        | Ok true, Some true -> Ready
        | _ -> Unknown

    let command name (value: string) =
        $"cmd.exe /d /s /c \"md {name} && cd {name} && {value} 1>stdout 2>stderr\""

    let private responseProperty (name: string) (text: string) (parse: JsonElement -> Result<'a, VmError>) =
        try
            use document = JsonDocument.Parse text
            parse (document.RootElement.GetProperty(name))
        with
        | :? JsonException
        | :? InvalidOperationException
        | :? Collections.Generic.KeyNotFoundException
        | :? FormatException
        | :? ArgumentNullException -> Error(NativeFailed $"invalid wsb {name} response")

    let startedId text =
        responseProperty "Id" text (fun value ->
            match Guid.TryParse(value.GetString()) with
            | true, id -> Ok id
            | _ -> Error(NativeFailed "invalid wsb Id response"))

    let exitCode text =
        responseProperty "ExitCode" text (fun value ->
            match value.TryGetInt32() with
            | true, code -> Ok code
            | _ -> Error(NativeFailed "invalid wsb ExitCode response"))

    let configuration inputPath outputPath =
        let input = SecurityElement.Escape inputPath
        let output = SecurityElement.Escape outputPath
        $"""<Configuration><vGPU>Disable</vGPU><Networking>Disable</Networking><AudioInput>Disable</AudioInput><VideoInput>Disable</VideoInput><PrinterRedirection>Disable</PrinterRedirection><ClipboardRedirection>Disable</ClipboardRedirection><MappedFolders><MappedFolder><HostFolder>{input}</HostFolder><SandboxFolder>{guestInPath}</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder><MappedFolder><HostFolder>{output}</HostFolder><SandboxFolder>{guestOutPath}</SandboxFolder><ReadOnly>false</ReadOnly></MappedFolder></MappedFolders></Configuration>"""
