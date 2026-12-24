// role: release/build entrypoint
#load "../../infrastructure/Pins.fsx"

open System.IO
open SharedFailure

let root = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", ".."))
let configPath = Path.Combine(__SOURCE_DIRECTORY__, "Config.json")
let dist = Path.Combine(root, "vm", "dist")
let output = Path.Combine(dist, "consumer-pins.json")

let run () : Async<Result<DistributionPin.Pin, ReleaseError>> =
    ReleasePins.writeConsumerPins
        root
        configPath
        dist
        output
        "run vm/release/Build.fsx before preparing the vm consumer pin"

let pin =
    match run () |> Async.RunSynchronously with
    | Ok value -> value
    | Error error -> failwith (ReleaseError.message error)

printfn "vm pin id=%s version=%s digest=%s" pin.Id pin.Version pin.Digest
