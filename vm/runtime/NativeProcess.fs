namespace Mcp.Vm

open System
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks

type NativeResult =
    | Exited of exitCode: int * stdout: string * stderr: string
    | TimedOut
    | Cancelled
    | CancelledBeforeLaunch
    | StartFailed of string
    | ExitUnconfirmed

type NativeCommand =
    { FileName: string
      Arguments: string list
      Stdin: string option
      MaxOutputChars: int
      Timeout: TimeSpan }

module NativeProcess =
    let private exitConfirmation = TimeSpan.FromSeconds 10.0

    let private drain (limit: int) (reader: StreamReader) =
        task {
            try
                let buffer = Array.zeroCreate<char> 4096
                let text = StringBuilder()
                let mutable reading = true
                while reading do
                    let! count = reader.ReadAsync(buffer, 0, buffer.Length)
                    if count = 0 then
                        reading <- false
                    else
                        let take = min count (max 0 (limit - text.Length))
                        if take > 0 then text.Append(buffer, 0, take) |> ignore
                return text.ToString()
            with
            | :? IOException
            | :? ObjectDisposedException
            | :? InvalidOperationException -> return ""
        }

    let private writeStdin (child: Process) (text: string) (cancellationToken: CancellationToken) =
        task {
            try
                do! child.StandardInput.WriteAsync(text.AsMemory(), cancellationToken)
                do! child.StandardInput.FlushAsync cancellationToken
            finally
                try
                    child.StandardInput.Close()
                with
                | :? IOException
                | :? ObjectDisposedException -> ()
        }

    let private kill (child: Process) =
        task {
            try
                child.Kill(true)
            with
            | :? InvalidOperationException
            | :? Win32Exception
            | :? NotSupportedException -> ()
            try
                use confirmation = new CancellationTokenSource(exitConfirmation)
                do! child.WaitForExitAsync(confirmation.Token)
                return true
            with
            | :? OperationCanceledException -> return false
            | :? InvalidOperationException -> return child.HasExited
        }

    let private launch (command: NativeCommand) (cancellationToken: CancellationToken) =
        task {
            let info = ProcessStartInfo(command.FileName)
            info.UseShellExecute <- false
            info.CreateNoWindow <- true
            info.RedirectStandardOutput <- true
            info.RedirectStandardError <- true
            if command.Stdin.IsSome then
                info.RedirectStandardInput <- true
                info.StandardInputEncoding <- UTF8Encoding(false)
            for argument in command.Arguments do
                info.ArgumentList.Add argument
            use child = new Process(StartInfo = info)
            try
                if not (child.Start()) then
                    return StartFailed $"{Path.GetFileName command.FileName} could not be started"
                else
                    let stdout = drain command.MaxOutputChars child.StandardOutput
                    let stderr = drain command.MaxOutputChars child.StandardError
                    use deadline = new CancellationTokenSource(max TimeSpan.Zero command.Timeout)
                    use linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token)
                    let mutable interrupted = false
                    try
                        match command.Stdin with
                        | Some text ->
                            try
                                do! writeStdin child text linked.Token
                            // A closed pipe is not a result; the exit wait below observes cancellation and the deadline.
                            with :? IOException -> ()
                        | None -> ()
                        do! child.WaitForExitAsync(linked.Token)
                        let! _ = Task.WhenAll([| stdout; stderr |]).WaitAsync(linked.Token)
                        ()
                    with
                    | :? OperationCanceledException -> interrupted <- true
                    if interrupted then
                        let! exited = kill child
                        if not exited then return ExitUnconfirmed
                        elif cancellationToken.IsCancellationRequested then return Cancelled
                        else return TimedOut
                    else
                        let! output = stdout
                        let! errors = stderr
                        return Exited(child.ExitCode, output, errors)
            with
            | :? Win32Exception as error -> return StartFailed error.Message
            | :? InvalidOperationException as error -> return StartFailed error.Message
        }

    let run (command: NativeCommand) (cancellationToken: CancellationToken) =
        if cancellationToken.IsCancellationRequested then Task.FromResult CancelledBeforeLaunch
        elif command.Timeout <= TimeSpan.Zero then Task.FromResult TimedOut
        else launch command cancellationToken
