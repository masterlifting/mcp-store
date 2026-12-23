// role: release/build entrypoint
#load "../../infrastructure/Distribution.fsx"

open System.IO
open SharedFailure
open BuildProvenance

let root = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", ".."))

// The allowlist defines runtime output and rejects extra publish files.
let run () : Async<Result<DistributionBuild.DistributionResult, ReleaseError>> =
    releaseResult {
        let! config = DistributionBuild.loadConfig (Path.Combine(__SOURCE_DIRECTORY__, "Config.json"))

        return!
            DistributionBuild.build
                { Root = root
                  ProjectPath = "dotnet/Dotnet.fsproj"
                  OutputRoot = Path.Combine(root, "dotnet", "dist")
                  ComponentId = config.ComponentId
                  Version = config.Version
                  SdkVersion = config.SdkVersion
                  Platform = config.Platform
                  EntryDll = config.EntryDll
                  ArchiveName = config.ArchiveName
                  PublishedFiles = config.PublishedFiles
                  LaunchKind = config.LaunchKind
                  LaunchArguments = config.LaunchArguments
                  ExtraPublishProperties = [ "-p:GenerateDocumentationFile=false" ]
                  Notice =
                    "mcp-store dotnet MCP distribution\n\n"
                    + "Bundled third-party components and license expressions:\n"
                    + "MSBuild.StructuredLogger 2.3.269: MIT\n"
                    + "Microsoft.Build.Framework 18.13.1: MIT\n"
                    + "Microsoft.Build.Utilities.Core 18.13.1: MIT\n"
                    + "Microsoft.NET.StringTools 18.13.1: MIT\n"
                    + "FSharp.Core 11.0.102: MIT\n"
                    + "ModelContextProtocol.Core 2.4.1: Apache-2.0\n"
                    + "Microsoft.Extensions.AI.Abstractions 10.11.0: MIT\n" }
    }

// Standalone entry bridge: release work is asynchronous.
let result =
    match run () |> Async.RunSynchronously with
    | Ok value -> value
    | Error error -> failwith (ReleaseError.message error)

printfn "dotnet archive=%s sha256=%s manifest=%s" result.ArchiveName result.ArchiveSha256 result.ManifestSha256
