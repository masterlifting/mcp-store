namespace Mcp.Dotnet

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks

module ProcessRunner =
    let private copyToFile (source: Stream) path maximumBytes =
        task {
            use output =
                new FileStream(
                    path,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.Read,
                    81920,
                    FileOptions.Asynchronous
                )

            let buffer = Array.zeroCreate<byte> 81920
            let mutable written = 0L
            let mutable total = 0L
            let mutable reading = true

            // Keep draining after the cap so redirected pipes cannot block the child.
            while reading do
                let! read = source.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None)

                if read = 0 then
                    reading <- false
                else
                    total <- total + int64 read
                    let remaining = maximumBytes - written
                    let copyCount = int (min (int64 read) (max 0L remaining))

                    if copyCount > 0 then
                        do! output.WriteAsync(buffer, 0, copyCount, CancellationToken.None)
                        written <- written + int64 copyCount

            do! output.FlushAsync(CancellationToken.None)
            return total
        }

    let private writeInput (child: Process) (text: string) =
        task {
            try
                try
                    let bytes = Encoding.UTF8.GetBytes text
                    do! child.StandardInput.BaseStream.WriteAsync(bytes, 0, bytes.Length, CancellationToken.None)
                    do! child.StandardInput.BaseStream.FlushAsync(CancellationToken.None)
                with
                | :? IOException -> ()
                | :? ObjectDisposedException -> ()
            finally
                try
                    child.StandardInput.Close()
                with
                | :? IOException -> ()
                | :? ObjectDisposedException -> ()
        }

    let private terminate (child: Process) =
        try
            if not child.HasExited then
                child.Kill(true)
        with
        | :? InvalidOperationException -> ()
        | :? System.ComponentModel.Win32Exception -> ()
        | :? NotSupportedException -> ()

    let runWithQuotas invocation paths cancellationToken quotas (quotaCheck: unit -> Result<unit, VerificationError>) : Task<Result<CapturedProcess, VerificationError>> =
        task {
            match AuthorizedInvocation.revalidate invocation with
            | Error error -> return Error error
            | Ok() ->
                let startInfo = ProcessStartInfo()
                startInfo.FileName <- AuthorizedInvocation.executable invocation
                startInfo.WorkingDirectory <- AuthorizedInvocation.workingDirectory invocation
                startInfo.UseShellExecute <- false
                startInfo.CreateNoWindow <- true
                startInfo.RedirectStandardOutput <- true
                startInfo.RedirectStandardError <- true
                startInfo.RedirectStandardInput <- true

                for argument in AuthorizedInvocation.arguments invocation do
                    startInfo.ArgumentList.Add argument

                use child = new Process(StartInfo = startInfo)
                let stopwatch = Stopwatch.StartNew()
                let mutable started = false
                let mutable streams: Task list = []

                let cleanup () =
                    task {
                        if started then
                            terminate child
                            do! child.WaitForExitAsync()
                            try
                                do! Task.WhenAll(streams |> List.toArray)
                            with _ ->
                                ()
                    }

                try
                    match AuthorizedInvocation.revalidate invocation with
                    | Error error -> return Error error
                    | Ok() ->
                        if not (child.Start()) then
                            return Error(ProcessStartFailure "dotnet process could not be started")
                        else
                            started <- true
                            let stdoutTask = copyToFile child.StandardOutput.BaseStream paths.Stdout quotas.MaxStdoutBytes
                            streams <- [ stdoutTask :> Task ]
                            let stderrTask = copyToFile child.StandardError.BaseStream paths.Stderr quotas.MaxStderrBytes
                            streams <- (stderrTask :> Task) :: streams
                            let inputTask = writeInput child (AuthorizedInvocation.stdin invocation)
                            streams <- (inputTask :> Task) :: streams

                            use timeoutSource =
                                new CancellationTokenSource(AuthorizedInvocation.timeout invocation)

                            use linkedSource =
                                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token)

                            let mutable status = None
                            let mutable quotaFailure = None
                            use monitorStop = new CancellationTokenSource()

                            let monitorQuota () =
                                task {
                                    let mutable finished = false

                                    while not finished && not monitorStop.IsCancellationRequested do
                                        if child.HasExited then
                                            finished <- true
                                        else
                                            match quotaCheck () with
                                            | Error error ->
                                                quotaFailure <- Some error
                                                terminate child
                                                finished <- true
                                            | Ok() -> do! Task.Delay(25)
                                }

                            let waitTask = child.WaitForExitAsync(linkedSource.Token)
                            let quotaTask = monitorQuota ()
                            let! winner = Task.WhenAny(waitTask, quotaTask)

                            if obj.ReferenceEquals(winner, quotaTask) && quotaFailure.IsSome then
                                try
                                    do! waitTask
                                with :? OperationCanceledException ->
                                    ()
                            else
                                try
                                    do! waitTask
                                    match quotaCheck () with
                                    | Error error ->
                                        quotaFailure <- Some error
                                        terminate child
                                    | Ok() -> ()
                                with
                                | :? OperationCanceledException when cancellationToken.IsCancellationRequested ->
                                    terminate child
                                    status <- Some ProcessStatus.Cancelled
                                | :? OperationCanceledException ->
                                    terminate child
                                    status <- Some ProcessStatus.TimedOut

                            monitorStop.Cancel()
                            if not child.HasExited then
                                do! child.WaitForExitAsync()
                            do! inputTask

                            try
                                do! quotaTask
                            with :? OperationCanceledException ->
                                ()

                            if quotaFailure.IsSome then
                                let! _ = Task.WhenAll [| stdoutTask; stderrTask |]
                                return Error quotaFailure.Value

                            else
                                if status.IsNone then
                                    status <- Some(ProcessStatus.Completed child.ExitCode)

                                let! byteCounts = Task.WhenAll [| stdoutTask; stderrTask |]
                                stopwatch.Stop()

                                return
                                    Ok
                                        { Status = status.Value
                                          Duration = stopwatch.Elapsed
                                          StdoutPath = paths.Stdout
                                          StderrPath = paths.Stderr
                                          StdoutBytes = byteCounts.[0]
                                          StderrBytes = byteCounts.[1] }
                with
                | :? OperationCanceledException when cancellationToken.IsCancellationRequested ->
                    // Cancellation is not an operational failure, and incomplete output is discarded.
                    do! cleanup ()

                    return
                        Ok
                            { Status = ProcessStatus.Cancelled
                              Duration = stopwatch.Elapsed
                              StdoutPath = paths.Stdout
                              StderrPath = paths.Stderr
                              StdoutBytes = 0L
                              StderrBytes = 0L }
                | error ->
                    do! cleanup ()
                    return Error(ProcessStartFailure $"dotnet process execution failed: {error.Message}")
        }
