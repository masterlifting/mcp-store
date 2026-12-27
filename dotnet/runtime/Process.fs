namespace Mcp.Dotnet

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks

module ProcessRunner =
    let private copyToFile (source: Stream) path maximumBytes (cancellationToken: CancellationToken) =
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
            let mutable reachedEnd = false

            // Keep draining after the cap so redirected pipes cannot block the child.
            while reading do
                let! read =
                    task {
                        try
                            return! source.ReadAsync(buffer, 0, buffer.Length, cancellationToken)
                        with :? OperationCanceledException when cancellationToken.IsCancellationRequested ->
                            return -1
                    }

                if read < 0 then
                    reading <- false
                elif read = 0 then
                    reading <- false
                    reachedEnd <- true
                else
                    total <- total + int64 read
                    let remaining = maximumBytes - written
                    let copyCount = int (min (int64 read) (max 0L remaining))

                    if copyCount > 0 then
                        do! output.WriteAsync(buffer, 0, copyCount, CancellationToken.None)
                        written <- written + int64 copyCount

            do! output.FlushAsync(CancellationToken.None)
            return total, reachedEnd
        }

    let private writeInput (child: Process) (text: string) (cancellationToken: CancellationToken) =
        task {
            try
                try
                    if text = "" then
                        return StdinOutcome.None
                    else
                        let bytes = Encoding.UTF8.GetBytes text
                        do! child.StandardInput.BaseStream.WriteAsync(bytes, 0, bytes.Length, cancellationToken)
                        do! child.StandardInput.BaseStream.FlushAsync(cancellationToken)
                        return StdinOutcome.Written
                with
                | :? IOException as error when
                    (error.HResult &&& 0xffff) = 109 || (error.HResult &&& 0xffff) = 232
                    || (not (OperatingSystem.IsWindows()) && (error.HResult &&& 0xffff) = 32) ->
                    return StdinOutcome.ClosedEarly
                | :? IOException -> return StdinOutcome.Failed
                | :? ObjectDisposedException -> return StdinOutcome.Failed
                | :? OperationCanceledException when cancellationToken.IsCancellationRequested -> return StdinOutcome.Timeout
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

    let runWithQuotas invocation paths cancellationToken (remaining: unit -> TimeSpan) queueTimeout quotas (quotaCheck: unit -> Result<unit, VerificationError>) : Task<Result<CapturedProcess, VerificationError>> =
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

                for KeyValue(name, value) in AuthorizedInvocation.environment invocation do
                    startInfo.Environment[name] <- value

                use child = new Process(StartInfo = startInfo)
                let stopwatch = Stopwatch.StartNew()
                let mutable started = false
                let mutable streams: Task list = []
                let timeout = max TimeSpan.Zero (remaining ())
                use timeoutSource = new CancellationTokenSource(timeout)
                if timeout <= TimeSpan.Zero then timeoutSource.Cancel()
                use linkedSource =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token)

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
                    | Ok() when Option.isSome queueTimeout && cancellationToken.IsCancellationRequested ->
                        return Error(ProcessStartFailure "run cancelled before process launch")
                    | Ok() when Option.isSome queueTimeout && remaining () <= TimeSpan.Zero ->
                        return Error queueTimeout.Value
                    | Ok() ->
                        if not (child.Start()) then
                            return Error(ProcessStartFailure "dotnet process could not be started")
                        else
                            started <- true
                            let stdoutTask = copyToFile child.StandardOutput.BaseStream paths.Stdout quotas.MaxStdoutBytes linkedSource.Token
                            streams <- [ stdoutTask :> Task ]
                            let stderrTask = copyToFile child.StandardError.BaseStream paths.Stderr quotas.MaxStderrBytes linkedSource.Token
                            streams <- (stderrTask :> Task) :: streams
                            let inputTask = writeInput child (AuthorizedInvocation.stdin invocation) linkedSource.Token
                            streams <- (inputTask :> Task) :: streams

                            if Option.isSome queueTimeout && remaining () <= TimeSpan.Zero then
                                timeoutSource.Cancel()

                            let mutable status =
                                if timeoutSource.IsCancellationRequested then Some ProcessStatus.TimedOut else None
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
                            let! stdin = inputTask

                            try
                                do! quotaTask
                            with :? OperationCanceledException ->
                                ()

                            if quotaFailure.IsSome then
                                let! _ = Task.WhenAll [| stdoutTask; stderrTask |]
                                return Error quotaFailure.Value

                            else
                                let! drainResults = Task.WhenAll [| stdoutTask; stderrTask |]
                                let stdoutBytes, stdoutEnded = drainResults.[0]
                                let stderrBytes, stderrEnded = drainResults.[1]

                                if status.IsNone then
                                    if stdin = StdinOutcome.Timeout || not (stdoutEnded && stderrEnded) then
                                        status <-
                                            Some(
                                                if cancellationToken.IsCancellationRequested then
                                                    ProcessStatus.Cancelled
                                                else
                                                    ProcessStatus.TimedOut
                                            )
                                    else
                                        status <- Some(ProcessStatus.Completed child.ExitCode)

                                stopwatch.Stop()

                                return
                                    Ok
                                        { Status = status.Value
                                          Duration = stopwatch.Elapsed
                                          StdoutPath = paths.Stdout
                                          StderrPath = paths.Stderr
                                          StdoutBytes = stdoutBytes
                                          StderrBytes = stderrBytes
                                          StdoutEnded = stdoutEnded
                                          StderrEnded = stderrEnded
                                          Stdin = stdin }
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
                              StderrBytes = 0L
                              StdoutEnded = false
                              StderrEnded = false
                              Stdin = StdinOutcome.Timeout }
                | error ->
                    do! cleanup ()
                    return Error(ProcessStartFailure $"dotnet process execution failed: {error.Message}")
        }
