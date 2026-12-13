// role: reusable module/helper
// The host enforces the packaged runtime prerequisite, so the resolver needs no selector.
module ResolverRuntime

open SharedFailure

// The packaged runtime configuration is authoritative; the manifest carries no runtime claim.
let requirement
    (manifest: DistributionContract.DistributionManifest)
    (configBytes: byte[])
    : Result<DistributionContract.RuntimeRequirement, ReleaseError> =
    let configName = DistributionContract.runtimeConfigNameFor manifest.Launch.Entrypoint

    match DistributionContract.runtimeRequirementFromConfig configName configBytes with
    | Error error -> Error error
    | Ok derived when derived.Framework <> DistributionContract.runtimeFramework ->
        Error(IdentityMismatch("runtime.framework", DistributionContract.runtimeFramework, derived.Framework))
    | Ok derived -> Ok derived
