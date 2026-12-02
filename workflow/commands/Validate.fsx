// role: entrypoint/command
#load "../domain/Computation.fs"
#load "../domain/Integrity.fs"
#load "../domain/Workflow.fs"
#load "../protocol/Git.fs"
#load "../protocol/Adapter.fs"

open System
open Workflow
open WorkflowAdapter

let args = fsi.CommandLineArgs |> Array.skip 1
if args.Length <> 2 then
    eprintfn "usage: workflow/commands/Validate.fsx <project-root> <TASK-ID>"
    exit 2

// Standalone entry bridge: the only synchronous wait in this CLI's flow.
match execute (ValidateTask { Root = args.[0]; TaskId = args.[1] }) |> Async.RunSynchronously with
| Ok task ->
    printfn "OK %s stateRevision=%d" task.Id task.StateRevision
| Error error ->
    eprintfn "%s" (renderError error)
    exit 1
