// role: release/build entrypoint
#load "../../infrastructure/Distribution.fsx"

open System.IO
open SharedFailure
open BuildProvenance

let root = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", ".."))

let run () : Async<Result<DistributionBuild.DistributionResult, ReleaseError>> =
    releaseResult {
        let! config = DistributionBuild.loadConfig (Path.Combine(__SOURCE_DIRECTORY__, "Config.json"))

        return!
            DistributionBuild.build
                { Root = root
                  ProjectPath = "vm/Vm.fsproj"
                  OutputRoot = Path.Combine(root, "vm", "dist")
                  ComponentId = config.ComponentId
                  Version = config.Version
                  SdkVersion = config.SdkVersion
                  Platform = config.Platform
                  EntryDll = config.EntryDll
                  ArchiveName = config.ArchiveName
                  PublishedFiles = config.PublishedFiles
                  LaunchKind = config.LaunchKind
                  LaunchArguments = config.LaunchArguments
                  ExtraPublishProperties = []
                  Notice = "mcp-store VM MCP distribution\n" }
    }

let result =
    match run () |> Async.RunSynchronously with
    | Ok value -> value
    | Error error -> failwith (ReleaseError.message error)

printfn "vm archive=%s sha256=%s manifest=%s" result.ArchiveName result.ArchiveSha256 result.ManifestSha256
