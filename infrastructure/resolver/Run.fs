// role: reusable module/helper
// The lease protects the installed payload until a launched child exits.
module ResolverRun

open SharedFailure

let private root (overrideRoot: string option) : Result<string, ReleaseError> =
    match overrideRoot with
    | Some value -> Ok value
    | None -> ResolverStorage.canonicalRoot ()

let private read (path: string) : Async<Result<DistributionPin.Pin, ReleaseError>> = async {
    match! ResolverInput.pin path with
    | Error error -> return Error error
    | Ok text -> return DistributionPin.parse text
}

let private resolveTarget
    (transport: ResolverTransport.Transport)
    (pinPath: string)
    (storageRoot: string)
    : Async<Result<DistributionPin.Pin * ResolverInstall.Resolution, ReleaseError>> =
    async {
        match! read pinPath with
        | Error error -> return Error error
        | Ok pin ->
            match! ResolverInstall.resolve transport storageRoot pin with
            | Error error -> return Error error
            | Ok resolution -> return Ok(pin, resolution)
    }

// A resolve caller launches nothing of its own, so the lease ends with the snapshot.
let resolve
    (transport: ResolverTransport.Transport)
    (target: ResolverCli.Target)
    : Async<Result<string, ReleaseError>> =
    async {
        match root target.Root with
        | Error error -> return Error error
        | Ok storageRoot ->
            match! resolveTarget transport target.Pin storageRoot with
            | Error error -> return Error error
            | Ok(pin, resolution) ->
                use _lease = resolution.Lease
                return Ok(ResolverReport.render pin resolution)
    }

let run
    (transport: ResolverTransport.Transport)
    (options: ResolverCli.Run)
    : Async<Result<ResolverChild.Outcome, ReleaseError>> =
    async {
        match root options.Root with
        | Error error -> return Error error
        | Ok storageRoot ->
            match! ResolverInput.directory storageRoot "workspace" options.Workspace with
            | Error error -> return Error error
            | Ok () ->
                match! ResolverInput.file storageRoot "host" options.Host with
                | Error error -> return Error error
                | Ok () ->
                    match! resolveTarget transport options.Pin storageRoot with
                    | Error error -> return Error error
                    | Ok(_, resolution) ->
                        use _lease = resolution.Lease
                        let descriptor = resolution.Manifest.Launch

                        match ResolverLaunch.compose descriptor options.Inputs with
                        | Error error -> return Error error
                        | Ok arguments ->
                            match! ResolverInput.inputs storageRoot descriptor options.Inputs with
                            | Error error -> return Error error
                            | Ok () ->
                                match ResolverChild.start options.Host options.Workspace resolution.Entrypoint arguments with
                                | Error error -> return Error error
                                | Ok started ->
                                    use child = started
                                    let! outcome = ResolverChild.await child
                                    return Ok outcome
    }
