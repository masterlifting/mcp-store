namespace Mcp.Vm

open System
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

type GuestOutput =
    { Text: string
      Bytes: int64
      Truncated: bool }

module Sandbox =
    let root =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mcp.Vm", "guests")

    let directory (id: Guid) = Path.Combine(root, id.ToString("D"))
    let inputPath id = Path.Combine(directory id, "in")
    let outputPath id = Path.Combine(directory id, "out")
    let private recordPath id = Path.Combine(directory id, "guest.json")

    let private jsonOptions = JsonSerializerOptions(PropertyNamingPolicy = JsonNamingPolicy.CamelCase)

    let writeRecord (guest: Guest) =
        let record = {| Provider = Vm.providerName guest.Provider; Id = guest.Id; Created = guest.Created; Connected = guest.Connected |}
        File.WriteAllText(recordPath guest.Id, JsonSerializer.Serialize(record, jsonOptions))

    let recordExists id = File.Exists(recordPath id)

    let readRecord id =
        try
            let text = File.ReadAllText(recordPath id)
            use document = JsonDocument.Parse text
            let root = document.RootElement
            let storedId = root.GetProperty("id")
            let created = root.GetProperty("created")
            let mutable date = DateTimeOffset.MinValue
            let connected = root.GetProperty("connected")
            let provider = root.GetProperty("provider")
            let mutable parsedId = Guid.Empty
            if provider.ValueKind <> JsonValueKind.String
               || storedId.ValueKind <> JsonValueKind.String || not (storedId.TryGetGuid(&parsedId)) || parsedId <> id
               || created.ValueKind <> JsonValueKind.String || not (created.TryGetDateTimeOffset(&date))
               || (connected.ValueKind <> JsonValueKind.True && connected.ValueKind <> JsonValueKind.False) then
                None
            else
                match Vm.provider (Some(provider.GetString())) with
                | Ok provider -> Some { Provider = provider; Id = parsedId; Created = date; Connected = connected.GetBoolean() }
                | Error _ -> None
        with
        | :? IOException
        | :? UnauthorizedAccessException
        | :? InvalidOperationException
        | :? Collections.Generic.KeyNotFoundException
        | :? JsonException -> None

    let owned () =
        if Directory.Exists root then
            Directory.EnumerateDirectories root
            |> Seq.choose (fun path ->
                match Guid.TryParse(Path.GetFileName path) with
                | true, id -> readRecord id |> Option.map _.Id
                | _ -> None)
            |> Seq.toList
        else
            []

    let createDirectory (guest: Guest) =
        Directory.CreateDirectory(inputPath guest.Id) |> ignore
        Directory.CreateDirectory(outputPath guest.Id) |> ignore
        writeRecord guest

    let deleteDirectory id =
        Directory.Delete(directory id, true)

    let allocateOutput id =
        let name = Guid.NewGuid().ToString("N")
        let path = Path.Combine(outputPath id, name)
        name, path

    let stageInputs id name (inputs: string list) (cancellationToken: CancellationToken) =
            let names = Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)
            let mutable total = 0L
            let limit = 256L * 1024L * 1024L
            let rec copy (source: string) (target: string) =
                task {
                    cancellationToken.ThrowIfCancellationRequested()
                    let attributes = File.GetAttributes source
                    if attributes.HasFlag FileAttributes.ReparsePoint then
                        return Error(InvalidInput $"input is a reparse point: {source}")
                    elif attributes.HasFlag FileAttributes.Directory then
                        Directory.CreateDirectory target |> ignore
                        let mutable failure = None
                        use entries = (Directory.EnumerateFileSystemEntries source).GetEnumerator()
                        while failure.IsNone && entries.MoveNext() do
                            let path = entries.Current
                            let! result = copy path (Path.Combine(target, Path.GetFileName path))
                            match result with
                            | Error error -> failure <- Some error
                            | Ok () -> ()
                        return match failure with Some error -> Error error | None -> Ok()
                    else
                        use sourceFile = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read)
                        use targetFile = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None)
                        let buffer = Array.zeroCreate<byte> 65536
                        let mutable finished = false
                        let mutable failure = None
                        while not finished && failure.IsNone do
                            let! count = sourceFile.ReadAsync(buffer.AsMemory(), cancellationToken)
                            if count = 0 then
                                finished <- true
                            elif total + int64 count > limit then
                                failure <- Some(InvalidInput $"input exceeds total size limit: {source}")
                            else
                                total <- total + int64 count
                                do! targetFile.WriteAsync(buffer.AsMemory(0, count), cancellationToken)
                        return match failure with Some error -> Error error | None -> Ok()
                }
            task {
                if inputs.Length > 32 then
                    return Error(InvalidInput $"too many inputs: {inputs.[32]}")
                else
                    let mutable failure = None
                    let mutable staged = []
                    for source in inputs do
                        if failure.IsNone then
                            try
                                cancellationToken.ThrowIfCancellationRequested()
                                let leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator source)
                                if String.IsNullOrWhiteSpace leaf || leaf = "." || leaf = ".." || not (names.Add leaf) then
                                    failure <- Some(InvalidInput $"invalid or duplicate input: {source}")
                                else
                                    let folder = Path.Combine(inputPath id, name)
                                    Directory.CreateDirectory folder |> ignore
                                    let! result = copy source (Path.Combine(folder, leaf))
                                    match result with
                                    | Error error -> failure <- Some error
                                    | Ok () -> staged <- (source, Vm.guestInPath + @"\" + name + @"\" + leaf) :: staged
                            with
                            | :? IOException as error -> failure <- Some(InvalidInput $"input {source}: {error.Message}")
                            | :? UnauthorizedAccessException as error -> failure <- Some(InvalidInput $"input {source}: {error.Message}")
                            | :? ArgumentException as error -> failure <- Some(InvalidInput $"input {source}: {error.Message}")
                            | :? NotSupportedException as error -> failure <- Some(InvalidInput $"input {source}: {error.Message}")
                    return match failure with Some error -> Error error | None -> Ok(List.rev staged)
            }

    let decodeOutput length (bytes: byte array) count =
        let truncated = length > 16384L || count > 16384
        let decoder = Encoding.UTF8.GetDecoder()
        let chars = Array.zeroCreate<char> 16384
        let mutable usedBytes = 0
        let mutable usedChars = 0
        let mutable completed = false
        decoder.Convert(bytes, 0, min count 16384, chars, 0, chars.Length, not truncated, &usedBytes, &usedChars, &completed)
        { Text = String(chars, 0, usedChars); Bytes = length; Truncated = truncated }

    let readOutput (path: string) =
        try
            let attributes = File.GetAttributes path
            let parentAttributes = File.GetAttributes(Path.GetDirectoryName path)
            if attributes.HasFlag FileAttributes.ReparsePoint || attributes.HasFlag FileAttributes.Directory
               || parentAttributes.HasFlag FileAttributes.ReparsePoint then
                Error(NativeFailed $"output is not a regular file: {path}")
            else
                use file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)
                let length = file.Length
                let bytes = Array.zeroCreate<byte> 16385
                let mutable count = 0
                let mutable doneReading = false
                while count < bytes.Length && not doneReading do
                    let read = file.Read(bytes, count, bytes.Length - count)
                    if read = 0 then doneReading <- true else count <- count + read
                Ok(decodeOutput length bytes count)
        with
        | :? FileNotFoundException
        | :? DirectoryNotFoundException -> Ok { Text = ""; Bytes = 0L; Truncated = false }
        | :? IOException as error -> Error(NativeFailed $"output read failed: {error.Message}")
        | :? UnauthorizedAccessException as error -> Error(NativeFailed $"output read failed: {error.Message}")

    let private run (arguments: string list) (timeout: TimeSpan) (cancellationToken: CancellationToken) =
        task {
            let! result =
                NativeProcess.run
                    { FileName = "wsb.exe"
                      Arguments = arguments
                      Stdin = None
                      MaxOutputChars = 16384
                      Timeout = timeout }
                    cancellationToken
            return
                match result with
                | ExitUnconfirmed -> if cancellationToken.IsCancellationRequested then Cancelled else TimedOut
                | CancelledBeforeLaunch -> Cancelled
                | other -> other
        }

    let start id configuration timeout cancellationToken =
        run [ "start"; "--id"; string id; "--config"; configuration; "--raw" ] timeout cancellationToken

    let list timeout cancellationToken =
        run [ "list"; "--raw" ] timeout cancellationToken

    let version timeout cancellationToken =
        run [ "--version" ] timeout cancellationToken

    let stop id timeout cancellationToken =
        run [ "stop"; "--id"; string id ] timeout cancellationToken

    let exec id guestDirectory command runAs timeout cancellationToken =
        let directoryArgs = match guestDirectory with Some path -> [ "-d"; path ] | None -> []
        run ([ "exec"; "--id"; string id ] @ directoryArgs @ [ "-c"; command; "-r"; runAs; "--raw" ]) timeout cancellationToken

    let share id hostPath guestPath timeout cancellationToken =
        run [ "share"; "--id"; string id; "-f"; hostPath; "-s"; guestPath ] timeout cancellationToken

    let probe id runAs timeout cancellationToken =
        exec id None "cmd.exe /c exit 0" runAs timeout cancellationToken

    let probeSucceeded result =
        match result with
        | Exited(0, text, _) -> Vm.exitCode text = Ok 0
        | _ -> false

    let readiness id runAs timeout cancellationToken =
        task {
            let clock = Stopwatch.StartNew()
            let mutable result = TimedOut
            let mutable ready = false
            let mutable finished = false
            while not finished do
                let remaining = timeout - clock.Elapsed
                if remaining <= TimeSpan.Zero then
                    finished <- true
                else
                    let! attempt = probe id runAs remaining cancellationToken
                    match attempt with
                    | attempt when probeSucceeded attempt ->
                        result <- attempt
                        ready <- true
                        finished <- true
                    | StartFailed _
                    | Cancelled
                    | TimedOut ->
                        result <- attempt
                        finished <- true
                    | CancelledBeforeLaunch ->
                        result <- Cancelled
                        finished <- true
                    | _ ->
                        let delay = min (TimeSpan.FromMilliseconds 250.0) (max TimeSpan.Zero (timeout - clock.Elapsed))
                        try
                            do! Task.Delay(delay, cancellationToken)
                        with :? OperationCanceledException ->
                            result <- Cancelled
                            finished <- true
            return ready, result
        }

    let connect id =
        task {
            let info = ProcessStartInfo("wsb.exe")
            info.UseShellExecute <- false
            info.ArgumentList.Add "connect"
            info.ArgumentList.Add "--id"
            info.ArgumentList.Add(string id)
            use child = new Process(StartInfo = info)
            try
                if not (child.Start()) then
                    return StartFailed "wsb.exe could not be started"
                else
                    let! completed = Task.WhenAny(child.WaitForExitAsync(), Task.Delay(500))
                    if completed.IsCompleted && child.HasExited then
                        return Exited(child.ExitCode, "", "")
                    else
                        return Exited(0, "", "")
            with
            | :? Win32Exception as error -> return StartFailed error.Message
            | :? InvalidOperationException as error -> return StartFailed error.Message
        }
