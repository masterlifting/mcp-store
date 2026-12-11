// role: reusable module/helper
// Publication-facing release-metadata adapter: asset naming plus file adapters over
// the canonical pin record. The schema itself is implemented once in
// `infrastructure/distribution/Pin.fs`, so this module never holds a second parser
// or renderer.
module ReleaseMetadata

open System
open System.IO
open System.Security.Cryptography
open System.Text
open SharedFailure
open BuildProvenance

// The filename encodes the version, so a re-publish reuses the slot and the transport refuses the overwrite.
let metadataAssetName (componentId: string) (version: string) : string =
    $"{componentId}-{version}-metadata.json"

// Returns the SHA-256 of the bytes written so the runner can cross-check against a remote observation.
let writeToFileAsync (path: string) (projection: DistributionPin.Pin) : Async<Result<string, ReleaseError>> =
    async {
        let rendered = DistributionPin.render projection
        let bytes = Encoding.UTF8.GetBytes rendered

        try
            do! awaitComplete (File.WriteAllBytesAsync(path, bytes))
            let digest = SHA256.HashData bytes |> Convert.ToHexString |> fun v -> v.ToLowerInvariant()
            return Ok digest
        with
        | :? OperationCanceledException as error -> return raise error
        | :? IOException as error -> return Error(FileFailure("write", path, error.Message))
        | :? UnauthorizedAccessException as error -> return Error(FileFailure("write", path, error.Message))
    }

let makeProjection (componentId: string) (version: string) (archiveSha256: string) : DistributionPin.Pin =
    { Id = componentId
      Version = version
      Digest = DistributionPin.digestFor archiveSha256 }
