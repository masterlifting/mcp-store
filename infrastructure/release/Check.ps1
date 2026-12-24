# role: entrypoint/command
# The three workflow jobs, the action pins, the artifact-id bindings, the transfer roots, the CLI paths and the roster must describe the same participants.
# Marker checks are anchored and fail closed, so a hand-edited list, a renamed output, a re-enabled credential or a re-nested root cannot pass silently.

[CmdletBinding()]
param(
    [string]$Root = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path,
    [string]$Workflow = "",
    [string]$UnixWorkflow = "",
    [string]$Components = ""
)

$ErrorActionPreference = "Stop"

. (Join-Path $PSScriptRoot "Roster.ps1")
. (Join-Path $PSScriptRoot "Toolchain.ps1")

$roster = Get-ReleaseRoster -Root $Root
$componentIds = @($roster | ForEach-Object { $_.componentId })
$workflowPath = if ($Workflow) { $Workflow } else { Join-Path $Root ".github\workflows\release.yml" }
$unixWorkflowPath = if ($UnixWorkflow) { $UnixWorkflow } else { Join-Path $Root ".github\workflows\unix.yml" }

if (-not (Test-Path -LiteralPath $workflowPath)) {
    throw "release workflow not found: $workflowPath"
}

if (-not (Test-Path -LiteralPath $unixWorkflowPath)) {
    throw "unix qualification workflow not found: $unixWorkflowPath"
}

$text = Get-Content -LiteralPath $workflowPath -Raw
$unixText = Get-Content -LiteralPath $unixWorkflowPath -Raw
$checked = 0

function Assert-Count {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][string]$Pattern,
        [Parameter(Mandatory = $true)][int]$Expected
    )

    $script:checked = $script:checked + 1
    $found = [regex]::Matches($text, $Pattern, [System.Text.RegularExpressions.RegexOptions]::Multiline).Count

    if ($found -ne $Expected) {
        throw "cross-stage coherence failed [$Name]: expected $Expected match(es) of '$Pattern' in $workflowPath; found $found"
    }
}

# A job body runs from its two-space key to the next two-space key, so a nested `steps:`/`concurrency:` key is never
# mistaken for a job boundary.
function Get-JobBlock {
    param([Parameter(Mandatory = $true)][string]$Name)

    $match = [regex]::Match($text, ('(?ms)^  ' + [regex]::Escape($Name) + ':\r?\n(?<body>.*?)(?=^  \S|\z)'))
    if (-not $match.Success) {
        throw "cross-stage coherence failed [job block]: the workflow declares no '$Name' job"
    }

    return $match.Groups['body'].Value
}

# Per-job assertions keep a rule scoped to the job that must obey it; a global count cannot prove that.
function Assert-JobCount {
    param(
        [Parameter(Mandatory = $true)][string]$Job,
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][string]$Pattern,
        [Parameter(Mandatory = $true)][int]$Expected
    )

    $script:checked = $script:checked + 1
    $body = Get-JobBlock -Name $Job
    $found = [regex]::Matches($body, $Pattern, [System.Text.RegularExpressions.RegexOptions]::Multiline).Count

    if ($found -ne $Expected) {
        throw "cross-stage coherence failed [$Name] in job '$Job': expected $Expected match(es) of '$Pattern'; found $found"
    }
}

function Assert-Before {
    param(
        [Parameter(Mandatory = $true)][string]$Job,
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][string]$First,
        [Parameter(Mandatory = $true)][string]$Second
    )

    $script:checked = $script:checked + 1
    $body = Get-JobBlock -Name $Job
    $firstIndex = $body.IndexOf($First, [System.StringComparison]::Ordinal)
    $secondIndex = $body.IndexOf($Second, [System.StringComparison]::Ordinal)

    if ($firstIndex -lt 0 -or $secondIndex -lt 0) {
        throw "cross-stage coherence failed [$Name] in job '$Job': '$First' or '$Second' is absent"
    }
    if ($firstIndex -gt $secondIndex) {
        throw "cross-stage coherence failed [$Name] in job '$Job': '$First' must precede '$Second'"
    }
}

# Telegram is a verified non-input to the .NET release, so the only filter allowed is the exact Telegram exclusion; no filter may skip a
# .NET-affecting revision. This is the enforcing point for BOTH workflows (the unix.yml pre-merge subset is advisory).
function Get-TriggerBlock {
    param([Parameter(Mandatory = $true)][string]$Text, [Parameter(Mandatory = $true)][string]$Label)

    $lines = @($Text -split '\r?\n' | ForEach-Object { $_.TrimEnd() })
    $start = [array]::IndexOf($lines, 'on:')
    if ($start -lt 0) {
        throw "cross-stage coherence failed [trigger block]: $Label declares no top-level on: block"
    }

    $block = New-Object System.Collections.Generic.List[string]
    for ($index = $start + 1; $index -lt $lines.Count; $index++) {
        $line = $lines[$index]
        if ([string]::IsNullOrWhiteSpace($line) -or $line.TrimStart().StartsWith('#')) { continue }
        if (-not $line.StartsWith(' ')) { break }
        $block.Add($line)
    }

    return $block.ToArray()
}

function Assert-TriggerShape {
    param(
        [Parameter(Mandatory = $true)][string]$Label,
        [Parameter(Mandatory = $true)][string]$Text,
        [Parameter(Mandatory = $true)][string]$Event,
        [Parameter(Mandatory = $true)][string[]]$Expected
    )

    $script:checked = $script:checked + 1
    $block = @(Get-TriggerBlock -Text $Text -Label $Label)
    $faults = New-Object System.Collections.Generic.List[string]

    $events = @($block | Where-Object { $_ -match '^  [^\s#][^:]*:' } | ForEach-Object { ($_ -replace '^  ([^:]+):.*$', '$1') })
    if (($events -join ',') -cne $Event) {
        $faults.Add("no event other than '$Event' is allowed under on: (found [$($events -join ', ')])")
    }
    foreach ($key in @('paths', 'branches-ignore', 'tags', 'tags-ignore')) {
        if (@($block | Where-Object { $_ -match ('^\s+' + $key + ':') }).Count -ne 0) {
            $faults.Add("the '$key' filter is forbidden")
        }
    }

    $index = [array]::IndexOf($block, '    paths-ignore:')
    if (@($block | Where-Object { $_ -match '^\s+paths-ignore:' }).Count -ne 1 -or $index -lt 0) {
        $faults.Add('exactly one paths-ignore block is required')
    }
    else {
        $items = @()
        for ($next = $index + 1; $next -lt $block.Count; $next++) {
            if ($block[$next].StartsWith('      ')) { $items += $block[$next] } else { break }
        }
        if ($items.Count -ne 1 -or $items[0] -cne "      - 'telegram/**'") {
            $faults.Add("paths-ignore must carry exactly the one item 'telegram/**'")
        }
    }

    if (($block -join "`n") -cne ($Expected -join "`n")) {
        $faults.Add('the trigger block is not the exact expected shape')
    }

    if ($faults.Count -ne 0) {
        throw "cross-stage coherence failed [exact trigger shape] in ${Label}: $($faults -join '; ')"
    }
}

Assert-TriggerShape -Label $workflowPath -Text $text -Event 'push' -Expected @('  push:', '    branches:', '      - main', '    paths-ignore:', "      - 'telegram/**'")
Assert-TriggerShape -Label $unixWorkflowPath -Text $unixText -Event 'pull_request' -Expected @('  pull_request:', '    paths-ignore:', "      - 'telegram/**'")
Assert-Count -Name "no manual dispatch bypasses the push gate" -Pattern 'workflow_dispatch' -Expected 0
$script:checked = $script:checked + 1
if ($unixText -match 'workflow_dispatch') {
    throw "cross-stage coherence failed [no manual dispatch in the qualification workflow]: $unixWorkflowPath declares workflow_dispatch"
}

# One authored version for the .NET toolchain. The SDK selection is owned by `global.json`, the framework, the language
# version by `Directory.Build.props`, and the runtime is derived from the pinned SDK. This runs at
# step 2 of the publisher job, BEFORE the SDK is installed, so it only reads files: it must not run `dotnet`, which
# fails under `rollForward: disable` on a runner without the exact SDK. `Update.ps1 -Verify` runs the one native evaluation
# through `Toolchain.fsx`.
function Assert-Toolchain {
    param([Parameter(Mandatory = $true)][string]$Name, [Parameter(Mandatory = $true)][scriptblock]$Check)

    $script:checked = $script:checked + 1
    try {
        & $Check
    } catch {
        throw "cross-stage coherence failed [$Name]: $($_.Exception.Message)"
    }
}

# A missing owner fails closed; it is never skipped.
Assert-Toolchain -Name "global.json is the strict SDK owner" -Check { $null = Get-OwnedSdkVersion -Root $Root }
# The post-SDK query and its decoder live only in the shared F# evaluator; the PowerShell side holds no second copy.
Assert-Toolchain -Name "the F# evaluator is the only post-SDK toolchain query" -Check {
    $update = [System.IO.File]::ReadAllText((Join-Path $PSScriptRoot "Update.ps1"))
    $pre = [System.IO.File]::ReadAllText((Join-Path $PSScriptRoot "Toolchain.ps1"))
    $entry = [System.IO.File]::ReadAllText((Join-Path $PSScriptRoot "Toolchain.fsx"))
    if ($update -match 'dotnet\s+msbuild' -or $pre -match 'dotnet\s+msbuild') { throw "no PowerShell script may run its own MSBuild toolchain query" }
    if ([regex]::Matches($update, 'dotnet fsi --nologo \(Join-Path \$PSScriptRoot "Toolchain\.fsx"\)').Count -ne 1) { throw "Update.ps1 must invoke Toolchain.fsx exactly once" }
    if ([regex]::Matches($entry, 'Async\.RunSynchronously').Count -ne 1) { throw "Toolchain.fsx must hold exactly one synchronous entry bridge" }
    if ($entry -notmatch 'ReleaseToolchain\.verifyLocal') { throw "Toolchain.fsx must use the shared ReleaseToolchain evaluator" }
}

$ignoredDirectories = @(".git", "bin", "obj", "node_modules", ".venv")
function Get-RepositoryFiles {
    $pending = New-Object System.Collections.Generic.Stack[string]
    $pending.Push($Root)
    while ($pending.Count -gt 0) {
        $directory = $pending.Pop()
        foreach ($entry in [System.IO.Directory]::EnumerateFileSystemEntries($directory)) {
            $name = [System.IO.Path]::GetFileName($entry)
            if ([System.IO.Directory]::Exists($entry)) {
                if ($ignoredDirectories -cnotcontains $name -and -not ((Get-Item -LiteralPath $entry -Force).Attributes -band [System.IO.FileAttributes]::ReparsePoint)) { $pending.Push($entry) }
            } else {
                $entry
            }
        }
    }
}

$repositoryFiles = @(Get-RepositoryFiles)
$relativeOf = { param($path) [System.IO.Path]::GetRelativePath($Root, $path).Replace('\', '/') }
Assert-Toolchain -Name "exactly one Directory.Build.props and no competing build or package owner" -Check {
    $found = @($repositoryFiles | ForEach-Object { & $relativeOf $_ })
    $props = @($found | Where-Object { ([System.IO.Path]::GetFileName($_)) -ieq "Directory.Build.props" })
    if ($props.Count -ne 1 -or $props[0] -cne "Directory.Build.props") { throw "the repository must contain exactly one root Directory.Build.props; found [$($props -join ', ')]" }
    $competing = @($found | Where-Object {
            $leaf = [System.IO.Path]::GetFileName($_)
            ($leaf -like "Directory.Build.*" -and $_ -cne "Directory.Build.props") -or $leaf -ieq "Directory.Packages.props" -or $leaf -ieq "NuGet.config"
        })
    if ($competing.Count -gt 0) { throw "no Directory.Build.targets, nested Directory.Build.*, Directory.Packages.props or NuGet.config may exist; found [$($competing -join ', ')]" }
}

$projectFiles = @($repositoryFiles | Where-Object { $_ -like "*.fsproj" })
Assert-Toolchain -Name "no project re-declares the owned framework or language version" -Check {
    foreach ($project in $projectFiles) {
        $relative = & $relativeOf $project
        $content = [System.IO.File]::ReadAllText($project)
        if ($content -match '<TargetFrameworks?[\s>]') { throw "$relative re-declares TargetFramework or TargetFrameworks; Directory.Build.props owns it" }
        if ($content -match '<LangVersion[\s>]') { throw "$relative re-declares LangVersion; Directory.Build.props owns it" }
        if ($content -imatch '<OtherFlags>[^<]*--langversion') { throw "$relative re-declares the language version through OtherFlags; Directory.Build.props owns it" }
    }
}
Assert-Toolchain -Name "no producer config declares a toolchain version" -Check {
    foreach ($entry in $roster) {
        $names = @((Get-Content -LiteralPath (Join-Path $Root $entry.configPath) -Raw | ConvertFrom-Json).PSObject.Properties.Name)
        foreach ($forbidden in @("sdkVersion", "runtimeVersion")) {
            if ($names -ccontains $forbidden) { throw "$($entry.configPath) declares '$forbidden'; the toolchain owners supply it" }
        }
    }
}

# Exactly the three frozen jobs exist; no bootstrap, builder or legacy test/prepare/publish job survives.
Assert-Count -Name "the publisher job exists" -Pattern '^ {2}publisher:\s*$' -Expected 1
Assert-Count -Name "the preparation job exists" -Pattern '^ {2}preparation:\s*$' -Expected 1
Assert-Count -Name "the publication job exists" -Pattern '^ {2}publication:\s*$' -Expected 1
Assert-Count -Name "no retired job survives" -Pattern '^ {2}(bootstrap|builder|tests|prepare|publish):\s*$' -Expected 0
Assert-Count -Name "the three jobs are the only runners" -Pattern '^ {4}runs-on: windows-latest\s*$' -Expected 3
Assert-Count -Name "only the publication job depends on both other jobs" -Pattern '^ {4}needs:\s*$' -Expected 1

# Participation flows through the projection in every stage: a matrix leg or a literal participant list would drift.
Assert-Count -Name "no matrix leg survives" -Pattern 'matrix\.' -Expected 0
Assert-Count -Name "no matrix strategy survives" -Pattern '^ {4}strategy:' -Expected 0
Assert-Count -Name "no cross-job participation fallback" -Pattern 'fromJSON\(needs\.' -Expected 0
# The participant and policy-path literals are derived from the roster, so a later roster change cannot leave a stale literal list here.
$participantAlternation = ($componentIds | ForEach-Object { [regex]::Escape($_) }) -join '|'
$configPathAlternation = ($roster | ForEach-Object { [regex]::Escape("$($_.configPath)") }) -join '|'
Assert-Count -Name "no hardcoded participant list" -Pattern ('^\s*-\s*(' + $participantAlternation + ')\s*$') -Expected 0
Assert-Count -Name "no participant literal in a CLI or policy path" -Pattern ('(' + $configPathAlternation + ')') -Expected 0
Assert-Count -Name "no derived <componentId>/release path survives" -Pattern '\$component/release/' -Expected 0
Assert-Count -Name "no derived <componentId>/tests path survives" -Pattern '\$component/tests/' -Expected 0
# Every path is read from the projected componentId -> configPath map, which is the one canonical map `Update.ps1 -Project` emits from the roster.
Assert-Count -Name "every path consumer reads the projected config-path map" -Pattern '\$env:RELEASE_CONFIG_PATHS \| ConvertFrom-Json -AsHashtable' -Expected 3
Assert-JobCount -Job "publisher" -Name "publisher reads the projected config-path map" -Pattern '\$env:RELEASE_CONFIG_PATHS \| ConvertFrom-Json -AsHashtable' -Expected 1
Assert-JobCount -Job "preparation" -Name "preparation reads the projected config-path map" -Pattern '\$env:RELEASE_CONFIG_PATHS \| ConvertFrom-Json -AsHashtable' -Expected 1
Assert-JobCount -Job "publication" -Name "publication reads the projected config-path map" -Pattern '\$env:RELEASE_CONFIG_PATHS \| ConvertFrom-Json -AsHashtable' -Expected 1
Assert-Count -Name "each path consumer fails closed on a missing map entry" -Pattern 'the projection declares no canonical config path for' -Expected 3
Assert-Count -Name "every config path is addressed by the looped participant's map entry" -Pattern '\[string\]\$configPaths\[\$component\]\)' -Expected 3
Assert-JobCount -Job "publisher" -Name "publisher derives the release directory from the map entry" -Pattern '^ {12}\$releaseDirectory = Split-Path -Parent \(\[string\]\$configPaths\[\$component\]\)\s*$' -Expected 1
Assert-JobCount -Job "preparation" -Name "preparation derives no release directory outside the canonical prepare" -Pattern '\$releaseDirectory' -Expected 0
Assert-JobCount -Job "preparation" -Name "preparation addresses the candidate policy by the map entry" -Pattern '^ {12}\$configPath = Join-Path \(Get-Location\) \(\[string\]\$configPaths\[\$component\]\)\s*$' -Expected 1
Assert-JobCount -Job "publication" -Name "publication addresses the trusted policy by the map entry" -Pattern '^ {12}\$configPath = Join-Path \$workspace \(\[string\]\$configPaths\[\$component\]\)\s*$' -Expected 1

# Every job projects the canonical toolchain before the SDK exists and verifies the executing toolchain afterwards.
Assert-Count -Name "each job projects the canonical toolchain" -Pattern '^ {8}run: pwsh infrastructure/release/Update\.ps1 -Project\s*$' -Expected 3
Assert-Count -Name "each job verifies the executing toolchain" -Pattern '^ {8}run: pwsh infrastructure/release/Update\.ps1 -Verify\s*$' -Expected 3
Assert-JobCount -Job "publisher" -Name "publisher runs the coherence guard exactly once" -Pattern 'Check\.ps1 -Components \$env:PROJECTED_COMPONENTS\s*$' -Expected 1
Assert-Count -Name "the coherence guard receives the projection value" -Pattern '^ {10}PROJECTED_COMPONENTS: \$\{\{ steps\.project\.outputs\.components \}\}\s*$' -Expected 1
Assert-Count -Name "the coherence guard reads no step-local output file" -Pattern 'Check\.ps1 -OutputFile' -Expected 0
Assert-Count -Name "every SDK install is fed by the canonical projection" -Pattern '^ {10}dotnet-version: \$\{\{ steps\.project\.outputs\.sdk \}\}\s*$' -Expected 3
Assert-Count -Name "SDK installs never name a literal version" -Pattern 'dotnet-version: (?!\$\{\{)' -Expected 0
# One projection drives every job's participant list, so a hand-edited roster cannot drift from the enrolled components.
Assert-Count -Name "every stage reads the projection instead of a literal participant list" -Pattern 'ConvertFrom-Json \$env:RELEASE_COMPONENTS' -Expected 4
Assert-JobCount -Job "publisher" -Name "publisher reads the projected components" -Pattern 'ConvertFrom-Json \$env:RELEASE_COMPONENTS' -Expected 1
Assert-JobCount -Job "preparation" -Name "preparation reads the projected components" -Pattern 'ConvertFrom-Json \$env:RELEASE_COMPONENTS' -Expected 1
Assert-JobCount -Job "publication" -Name "publication reads the projected components" -Pattern 'ConvertFrom-Json \$env:RELEASE_COMPONENTS' -Expected 2

# Every action reference must be a reviewed 40-hex commit; a floating tag would let an upstream change reach the publication boundary.
Assert-Count -Name "all action references are pinned commits" -Pattern 'uses: [A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+@[0-9a-f]{40} ' -Expected 17
Assert-Count -Name "no action reference escapes the pinned-use count" -Pattern 'uses: [A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+@(?![0-9a-f]{40} )' -Expected 0
# The workflow owns each commit selection; the guard fixes only the approved action identities, their use counts and one commit per action.
$approvedActionUses = [ordered]@{ 'actions/checkout' = 3; 'actions/setup-dotnet' = 3; 'actions/upload-artifact' = 6; 'actions/download-artifact' = 5 }
foreach ($action in $approvedActionUses.Keys) {
    Assert-Count -Name "$action is used the approved number of times as a pinned commit" -Pattern ('uses: ' + [regex]::Escape($action) + '@[0-9a-f]{40} ') -Expected $approvedActionUses[$action]
    $script:checked = $script:checked + 1
    $commits = @([regex]::Matches($text, 'uses: ' + [regex]::Escape($action) + '@([0-9a-f]{40}) ') | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
    if ($commits.Count -ne 1) {
        throw "cross-stage coherence failed [one commit per action]: $action is pinned to $($commits.Count) distinct commits in $workflowPath; every use must share one"
    }
}
Assert-Count -Name "no floating artifact download reference exists" -Pattern 'uses: actions/download-artifact@(?![0-9a-f]{40} )' -Expected 0
Assert-Count -Name "no artifact is selected by a zip wildcard" -Pattern '\*\.zip' -Expected 0
Assert-Count -Name "no arbitrary artifact name lookup exists" -Pattern 'artifact-name' -Expected 0
# A transfer input other than the exact artifact id and its isolated destination would reintroduce a name, pattern,
# cross-run or merge lookup the frozen contract removed.
Assert-Count -Name "no artifact transfer selects by name, pattern, run id, repository, token or merge" -Pattern '^ {10}(pattern|run-id|repository|github-token|merge-multiple):' -Expected 0
Assert-Count -Name "the publisher runtime is transferred by the pinned action" -Pattern '^ {8}id: downloadPublisher\s*$' -Expected 1
Assert-Count -Name "the runtime transfer is bound to the publisher job's own artifact id" -Pattern '^ {10}artifact-ids: \$\{\{ needs\.publisher\.outputs\.runtimeArtifactId \}\}\s*$' -Expected 1
Assert-Count -Name "the runtime transfer lands in its own isolated root" -Pattern '^ {10}path: \$\{\{ runner\.temp \}\}/runtime\s*$' -Expected 1
# The pinned v8 transfer extracts a single artifact id directly into its declared path, so every verified root is the
# declared transfer root itself. The retired v4 single-directory discovery wrapper would silently accept a nested
# artifact-name layout, and an overridden digest or decompression input would weaken the transfer's documented default.
Assert-Count -Name "no single-directory artifact discovery wrapper survives" -Pattern 'Get-SingleArtifactRoot' -Expected 0
Assert-Count -Name "no helper scans a transfer root for one artifact directory" -Pattern 'Get-ChildItem -LiteralPath \$DownloadRoot -Directory' -Expected 0
Assert-Count -Name "no transfer weakens the documented digest check" -Pattern '^ {10}digest-mismatch:' -Expected 0
Assert-Count -Name "no transfer skips extraction of the declared artifact" -Pattern '^ {10}skip-decompress:' -Expected 0
Assert-Count -Name "every publication step binds its directories to the runner temp directory" -Pattern '^ {10}\$temp = \$env:RUNNER_TEMP\s*$' -Expected 2
Assert-Count -Name "the publisher runtime is verified from its own declared transfer root" -Pattern '^ {10}\$runtimeRoot = Join-Path \$temp "runtime"\s*$' -Expected 1
Assert-Count -Name "each candidate is verified from its own declared transfer root" -Pattern '^ {12}\$candidateRoot = Join-Path \$temp "candidate-\$component"\s*$' -Expected 1

# No repository secret is read: the platform workflow token is the only credential and it stays inside the one publication step.
Assert-Count -Name "no repository secret is read by the release workflow" -Pattern 'secrets\.' -Expected 0
Assert-Count -Name "the platform workflow token is the only credential value" -Pattern 'github\.token' -Expected 1
Assert-JobCount -Job "publisher" -Name "the publisher job holds no credential" -Pattern 'github\.token' -Expected 0
Assert-JobCount -Job "preparation" -Name "the preparation job holds no credential" -Pattern 'github\.token' -Expected 0
Assert-JobCount -Job "publication" -Name "only the publication job holds the credential" -Pattern 'github\.token' -Expected 1
Assert-Count -Name "write authority stays in the publication scope" -Pattern '^ {6}contents: write\s*$' -Expected 1
Assert-Count -Name "write authority is not granted at workflow scope" -Pattern '^permissions:\r?\n {2}contents: read\s*$' -Expected 1
Assert-Count -Name "artifact read authority stays in the publication job" -Pattern '^ {6}actions: read\s*$' -Expected 1
Assert-Count -Name "queue serialization is retained" -Pattern '^ {2}queue: max\s*$' -Expected 1
Assert-Count -Name "queue cancellation stays disabled" -Pattern '^ {2}cancel-in-progress: false\s*$' -Expected 1
Assert-Count -Name "the publication group serializes the component publications" -Pattern '^ {6}group: release-publication\s*$' -Expected 1
Assert-Count -Name "the publication group queues instead of replacing a pending run" -Pattern '^ {6}queue: max\s*$' -Expected 1
Assert-Count -Name "the publication group never cancels a pending run" -Pattern '^ {6}cancel-in-progress: false\s*$' -Expected 1

# The retired custom layers are deleted, not aliased: no bootstrap, build, resolve, closure, receipt or envelope path survives here.
Assert-Count -Name "the custom transport bootstrap is gone" -Pattern 'Bootstrap\.(ps1|fsx)' -Expected 0
Assert-Count -Name "the custom builder is gone" -Pattern 'Build\.ps1' -Expected 0
Assert-Count -Name "the uploader-job resolver is gone" -Pattern 'Resolve\.ps1' -Expected 0
Assert-Count -Name "the authored source closure is gone" -Pattern 'Sources\.json' -Expected 0
Assert-Count -Name "the publisher closure is gone" -Pattern 'Publisher\.(json|Closure)' -Expected 0
Assert-Count -Name "the F# policy config is gone" -Pattern 'Config\.fsx' -Expected 0
Assert-Count -Name "no preparation sidecar is transported" -Pattern 'preparation\.json' -Expected 0
# The published-baseline fixture descriptor and its download prerequisite are retired with the earlier archives they
# pinned: the retained baseline regression reads canonical fixtures, so no stage downloads or stages one.
Assert-Count -Name "no historical fixture download or descriptor survives" -Pattern '(Fixtures\.json|MCP_RELEASE_HISTORICAL_ROOT)' -Expected 0
Assert-Count -Name "no receipt document or receipt path survives" -Pattern '(?i)(trusted-receipt|receipt\.json|receiptPath|receiptRoot|InstallReceipt)' -Expected 0
Assert-Count -Name "no raw platform transport mode survives" -Pattern '(InstallRuntime|FetchCandidate|RawTransportPath|-Mode )' -Expected 0
Assert-Count -Name "the retired orchestration mode is gone" -Pattern 'orchestrate' -Expected 0
Assert-Count -Name "no retired publisher flag survives" -Pattern '(--role=|--component=|--trigger=|--builder-|--artifact-name|--transport-evidence)' -Expected 0
Assert-Count -Name "no attempt-scoped job lookup survives" -Pattern 'check_run_id' -Expected 0
# Behavioral test automation is retired; only the producer package gates and the compiled builds remain.
Assert-Count -Name "no retired behavioral test phase survives" -Pattern '(Expecto|workflow/tests/|tests/Tests\.fsproj|Test\.ps1|Run\.ps1 -Script)' -Expected 0

# Publisher job: it builds the trusted runtime from the project's own compile list and runs the release regression gates.
Assert-JobCount -Job "publisher" -Name "publisher job is read-only" -Pattern '^ {6}contents: read\s*$' -Expected 1
Assert-JobCount -Job "publisher" -Name "publisher checkout disables credential persistence" -Pattern 'persist-credentials: false\s*$' -Expected 1
Assert-JobCount -Job "publisher" -Name "publisher uploads the runtime transport" -Pattern '^ {10}name: release-publisher\s*$' -Expected 1
Assert-JobCount -Job "publisher" -Name "publisher declares the runtime artifact id from its own upload" -Pattern '^ {6}runtimeArtifactId: \$\{\{ steps\.upload\.outputs\.artifact-id \}\}\s*$' -Expected 1
Assert-JobCount -Job "publisher" -Name "publisher declares the runtime platform digest from its own upload" -Pattern '^ {6}runtimeArtifactDigest: \$\{\{ steps\.upload\.outputs\.artifact-digest \}\}\s*$' -Expected 1
Assert-JobCount -Job "publisher" -Name "publisher declares the runtime inventory as a job output" -Pattern '^ {6}runtimeInventory: \$\{\{ steps\.inventory\.outputs\.inventory \}\}\s*$' -Expected 1
Assert-JobCount -Job "publisher" -Name "publisher emits the complete file and SHA-256 inventory" -Pattern '^ {10}"inventory=\$inventoryJson" >> \$env:GITHUB_OUTPUT\s*$' -Expected 1
Assert-JobCount -Job "publisher" -Name "publisher stages from the project's explicit compile items" -Pattern 'SelectNodes\("//Compile\[@Include\]"\)' -Expected 1
# The compile list now includes shared sources outside the project directory but inside the checkout, so the stage step's
# containment guard is the invariant that keeps every staged item inside the checkout.
Assert-JobCount -Job "publisher" -Name "publisher stages only compile items that resolve inside the checkout" -Pattern 'resolves outside the checkout' -Expected 1
Assert-JobCount -Job "publisher" -Name "publisher publishes the staged project in isolation" -Pattern 'dotnet publish \$stageProject' -Expected 1
Assert-JobCount -Job "publisher" -Name "publisher suppresses repository-wide build imports" -Pattern 'p:ImportDirectoryBuildProps=false -p:ImportDirectoryBuildTargets=false' -Expected 2
Assert-JobCount -Job "publisher" -Name "publisher restores from the cleared isolated source list" -Pattern 'dotnet restore \$stageProject --configfile' -Expected 1
Assert-JobCount -Job "publisher" -Name "publisher builds the compiled resolver project" -Pattern 'dotnet build infrastructure/resolver/Resolver\.fsproj -c Release' -Expected 1
Assert-JobCount -Job "publisher" -Name "publisher builds each enrolled producer's canonical local distribution" -Pattern '^ {12}& dotnet fsi --nologo "\$releaseDirectory/Build\.fsx"\s*$' -Expected 1
Assert-JobCount -Job "publisher" -Name "publisher writes each enrolled producer's canonical consumer pin" -Pattern '^ {12}& dotnet fsi --nologo "\$releaseDirectory/Pin\.fsx"\s*$' -Expected 1
Assert-Before -Job "publisher" -Name "the canonical toolchain is verified before local packaging" -First 'run: pwsh infrastructure/release/Update.ps1 -Verify' -Second '& dotnet fsi --nologo "$releaseDirectory/Build.fsx"'
Assert-Before -Job "publisher" -Name "the canonical toolchain is verified before the isolated stage is generated" -First 'run: pwsh infrastructure/release/Update.ps1 -Verify' -Second 'id: stage'
Assert-JobCount -Job "publisher" -Name "the isolated stage takes the verified framework and language version" -Pattern '\$env:MCP_RELEASE_VERIFIED_(TARGET_FRAMEWORK|LANGUAGE_VERSION)' -Expected 2
Assert-Before -Job "publisher" -Name "each producer is packed before its consumer pin" -First '& dotnet fsi --nologo "$releaseDirectory/Build.fsx"' -Second '& dotnet fsi --nologo "$releaseDirectory/Pin.fsx"'
Assert-Before -Job "publisher" -Name "local packaging precedes the checkout build gates" -First '& dotnet fsi --nologo "$releaseDirectory/Pin.fsx"' -Second 'dotnet build dotnet/Dotnet.fsproj -c Release'
Assert-JobCount -Job "publisher" -Name "publisher typechecks the retained release scripts" -Pattern 'Typecheck\.ps1 -SdkVersion' -Expected 1

# Preparation job: each candidate's package gate runs inside the canonical prepare (build, pin, gate) before any transport is uploaded.
Assert-JobCount -Job "preparation" -Name "preparation job is read-only" -Pattern '^ {6}contents: read\s*$' -Expected 1
Assert-JobCount -Job "preparation" -Name "preparation checkout disables credential persistence" -Pattern 'persist-credentials: false\s*$' -Expected 1
Assert-JobCount -Job "preparation" -Name "preparation runs no standalone package gate outside the canonical prepare" -Pattern '(tests/distribution/Run\.fsx|producer package gate)' -Expected 0
Assert-JobCount -Job "preparation" -Name "preparation builds the release runner from the checkout" -Pattern 'dotnet build infrastructure/release/Release\.fsproj -c Release' -Expected 1
Assert-JobCount -Job "preparation" -Name "preparation prepares each enrolled candidate through the canonical CLI" -Pattern '& \$runner prepare \$configPath \$candidate\s*\|' -Expected 1
Assert-JobCount -Job "preparation" -Name "preparation writes each component's own archive key" -Pattern '^ {12}"archiveName_\$component=\$archiveName" >> \$env:GITHUB_OUTPUT\s*$' -Expected 1
Assert-JobCount -Job "preparation" -Name "preparation publishes each component's archive name in the job environment" -Pattern 'CANDIDATE_ARCHIVE_NAME_\$\(\(\$component\)\.ToUpperInvariant\(\)\)' -Expected 1
Assert-JobCount -Job "preparation" -Name "preparation accepts only the exact two-member candidate directory" -Pattern 'where exactly the archive' -Expected 1
# The resolver smoke reads the final regenerated distribution, so it follows every candidate preparation and precedes every upload; it never runs where a credential or publication exists.
Assert-JobCount -Job "preparation" -Name "preparation runs the resolver packaged smoke exactly once" -Pattern '^ {10}& dotnet fsi --nologo infrastructure/resolver/tests/distribution/Smoke\.fsx\s*$' -Expected 1
Assert-JobCount -Job "preparation" -Name "preparation propagates the resolver smoke native exit" -Pattern '^ {10}\$smokeCode = \$LASTEXITCODE\s*$' -Expected 1
Assert-JobCount -Job "preparation" -Name "preparation exits with the resolver smoke native code" -Pattern '^ {12}exit \$smokeCode\s*$' -Expected 1
Assert-JobCount -Job "preparation" -Name "preparation proves the resolver candidate archive equals the distribution archive the smoke reads" -Pattern 'differs from the distribution archive' -Expected 1
Assert-Before -Job "preparation" -Name "every candidate is prepared before the resolver smoke" -First 'id: prepare' -Second '& dotnet fsi --nologo infrastructure/resolver/tests/distribution/Smoke.fsx'
Assert-Before -Job "preparation" -Name "the resolver smoke precedes every candidate upload" -First '& dotnet fsi --nologo infrastructure/resolver/tests/distribution/Smoke.fsx' -Second 'uses: actions/upload-artifact@'
Assert-JobCount -Job "publisher" -Name "the publisher job runs no resolver smoke" -Pattern 'Smoke\.fsx' -Expected 0
Assert-JobCount -Job "publication" -Name "the publication job runs no resolver smoke" -Pattern 'Smoke\.fsx' -Expected 0
# Publication job text: it installs the canonical SDK, runs the pre-credential toolchain verification, verifies every downloaded member and carries no direct build, restore, test or run invocation.
Assert-JobCount -Job "publication" -Name "publish job alone holds write authority" -Pattern '^ {6}contents: write\s*$' -Expected 1
Assert-JobCount -Job "publication" -Name "publish job keeps platform artifact read" -Pattern '^ {6}actions: read\s*$' -Expected 1
Assert-JobCount -Job "publication" -Name "publication installs the canonical SDK exactly once" -Pattern 'uses: actions/setup-dotnet@' -Expected 1
Assert-JobCount -Job "publication" -Name "publication never builds" -Pattern 'dotnet build' -Expected 0
Assert-JobCount -Job "publication" -Name "publication never restores" -Pattern 'dotnet restore' -Expected 0
Assert-JobCount -Job "publication" -Name "the publication job text carries no direct dotnet fsi invocation" -Pattern 'dotnet fsi' -Expected 0
Assert-JobCount -Job "publication" -Name "publication never runs tests" -Pattern 'dotnet test' -Expected 0
Assert-JobCount -Job "publication" -Name "publication never runs a project" -Pattern 'dotnet run' -Expected 0
Assert-JobCount -Job "publication" -Name "publication rechecks the control plane" -Pattern 'git rev-parse HEAD' -Expected 2
Assert-JobCount -Job "publication" -Name "publication proves the ancestry through the API" -Pattern 'gh api "repos/\$repo' -Expected 2
# The pinned action treats a blank `artifact-ids` value as "every artifact in this run", so the declared ids are
# proven non-empty, positive decimal ids before any transfer action is entered.
Assert-JobCount -Job "publication" -Name "publication validates the declared artifact ids exactly once" -Pattern '^ {8}id: validateArtifacts\s*$' -Expected 1
Assert-JobCount -Job "publication" -Name "publication guards all five declared artifact ids" -Pattern '^ {10}Assert-ArtifactId ' -Expected 5
Assert-JobCount -Job "publication" -Name "the artifact id guard embeds no workflow expression in its own body" -Pattern 'Assert-ArtifactId [^\r\n]*\$\{\{' -Expected 0
Assert-JobCount -Job "publication" -Name "the runtime id guard reads the publisher job's own declared output" -Pattern '^ {10}RUNTIME_ARTIFACT_ID: \$\{\{ needs\.publisher\.outputs\.runtimeArtifactId \}\}\s*$' -Expected 1
Assert-JobCount -Job "publication" -Name "the dotnet id guard reads the preparation job's own declared output" -Pattern '^ {10}CANDIDATE_ARTIFACT_ID_DOTNET: \$\{\{ needs\.preparation\.outputs\.candidateArtifactId_dotnet \}\}\s*$' -Expected 1
Assert-JobCount -Job "publication" -Name "the workflow id guard reads the preparation job's own declared output" -Pattern '^ {10}CANDIDATE_ARTIFACT_ID_WORKFLOW: \$\{\{ needs\.preparation\.outputs\.candidateArtifactId_workflow \}\}\s*$' -Expected 1
Assert-JobCount -Job "publication" -Name "the vm id guard reads the preparation job's own declared output" -Pattern '^ {10}CANDIDATE_ARTIFACT_ID_VM: \$\{\{ needs\.preparation\.outputs\.candidateArtifactId_vm \}\}\s*$' -Expected 1
Assert-JobCount -Job "publication" -Name "the resolver id guard reads the preparation job's own declared output" -Pattern '^ {10}CANDIDATE_ARTIFACT_ID_RESOLVER: \$\{\{ needs\.preparation\.outputs\.candidateArtifactId_resolver \}\}\s*$' -Expected 1
Assert-JobCount -Job "publication" -Name "publication transfers every transport through the pinned official action" -Pattern '^ {8}uses: actions/download-artifact@[0-9a-f]{40} # v\S+\s*$' -Expected 5
Assert-JobCount -Job "publication" -Name "publication addresses every transfer by an exact declared artifact id" -Pattern '^ {10}artifact-ids: \$\{\{ needs\.' -Expected 5
Assert-JobCount -Job "publication" -Name "publication restates no artifact identity beyond the pinned action" -Pattern '^ {10}(pattern|run-id|repository|github-token|merge-multiple):' -Expected 0
Assert-JobCount -Job "publication" -Name "no publication step selects an artifact by name" -Pattern '^ {10}name: ' -Expected 1
Assert-JobCount -Job "publication" -Name "publication ships no hand-written artifact client" -Pattern '(Invoke-WebRequest|Invoke-RestMethod|Expand-Archive|Save-ArtifactTransport|Get-FileHash|api\.github\.com)' -Expected 0
Assert-JobCount -Job "publication" -Name "publication binds the runtime artifact id" -Pattern 'Read-DeclaredOutput \$publisher "runtimeArtifactId"' -Expected 1
Assert-JobCount -Job "publication" -Name "publication binds the runtime platform digest" -Pattern 'Read-DeclaredOutput \$publisher "runtimeArtifactDigest"' -Expected 1
Assert-JobCount -Job "publication" -Name "publication binds the independent runtime inventory" -Pattern 'Read-DeclaredOutput \$publisher "runtimeInventory"' -Expected 1
Assert-JobCount -Job "publication" -Name "publication binds only its own component keys" -Pattern 'Read-DeclaredOutput \$candidates "candidateArtifactId_\$component"' -Expected 1
Assert-JobCount -Job "publication" -Name "publication binds its own component digest" -Pattern 'Read-DeclaredOutput \$candidates "candidateArtifactDigest_\$component"' -Expected 1
Assert-JobCount -Job "publication" -Name "publication binds its own component archive name" -Pattern 'Read-DeclaredOutput \$candidates "candidateArchiveName_\$component"' -Expected 1
Assert-JobCount -Job "publication" -Name "publication verifies the complete runtime inventory" -Pattern '& pwsh -NoProfile -File \$verifier -Root \$runtimeRoot -InventoryJson \$runtimeInventory' -Expected 1
Assert-JobCount -Job "publication" -Name "publication verifies the exact candidate members" -Pattern '& pwsh -NoProfile -File \$verifier -Root \$candidateRoot -MembersJson \(ConvertTo-Json -Compress @\(\$archiveName, "distribution\.json"\)\)' -Expected 1
Assert-JobCount -Job "publication" -Name "publication requires both write authorities in the invoking step alone" -Pattern '^ {10}MCP_RELEASE_DO_UPLOAD: "true"\s*$' -Expected 1
Assert-JobCount -Job "publication" -Name "publication invokes the verified publisher once" -Pattern '& \$runner publish \$configPath \$candidateRoot "--workspace-root=\$workspace" "--event-sha=\$eventSha" "--repo=\$repo"' -Expected 1
Assert-JobCount -Job "publication" -Name "publication retains the runner log per component" -Pattern 'Tee-Object -FilePath \$statusLog' -Expected 1
Assert-JobCount -Job "publication" -Name "publication preserves the native component exit" -Pattern '^ {10}exit \$firstFailure\s*$' -Expected 1
Assert-JobCount -Job "publication" -Name "publication records its results unconditionally" -Pattern '^ {8}if: always\(\)\s*$' -Expected 2
Assert-JobCount -Job "publication" -Name "publication uploads one metadata evidence artifact" -Pattern '^ {10}name: release-metadata\s*$' -Expected 1

# Ordering: every transport arrives through the pinned action, and the downloaded member set is proven against the
# independent declaration before anything from it executes.
# The verification step hands the verified SDK and runtime over through MCP_RELEASE_VERIFIED_*, so it must run before the
# runner's publish invocation (otherwise `publish` has no handoff) and before the step that declares the credential (otherwise
# its evaluation would run with the token in the environment). The token stays step-scoped: a job-level env block would
# put it in every step, including the verification.
Assert-Before -Job "publication" -Name "the toolchain is verified before the verified publisher is invoked" -First 'run: pwsh infrastructure/release/Update.ps1 -Verify' -Second '& $runner publish $configPath $candidateRoot'
Assert-Before -Job "publication" -Name "the toolchain is verified before the step that declares the credential" -First 'run: pwsh infrastructure/release/Update.ps1 -Verify' -Second 'GITHUB_TOKEN: ${{ github.token }}'
Assert-JobCount -Job "publication" -Name "the credential is declared by exactly one step-level entry" -Pattern '^ {10}GITHUB_TOKEN: \$\{\{ github\.token \}\}\s*$' -Expected 1
Assert-JobCount -Job "publication" -Name "the publication job runs no SDK listing of its own" -Pattern '(--list-sdks|--list-runtimes)' -Expected 0
Assert-JobCount -Job "publication" -Name "no job-level environment block can carry the credential into the verification step" -Pattern '^ {4}env:' -Expected 0
Assert-Before -Job "publication" -Name "the declared artifact ids are validated before the first transfer" -First 'id: validateArtifacts' -Second 'uses: actions/download-artifact@'
Assert-Before -Job "publication" -Name "the runtime transport is transferred before it is verified" -First 'uses: actions/download-artifact@' -Second '& pwsh -NoProfile -File $verifier'
Assert-Before -Job "publication" -Name "the runtime inventory is verified before execution" -First '-InventoryJson $runtimeInventory' -Second '& $runner publish $configPath $candidateRoot'
Assert-Before -Job "publication" -Name "the candidate members are verified before the native call" -First '-MembersJson (ConvertTo-Json -Compress @($archiveName, "distribution.json"))' -Second '& $runner publish $configPath $candidateRoot'

# Static per-component output keys: a participant added to the roster without its declared upload and key fails here.
foreach ($entry in $roster) {
    $componentId = $entry.componentId
    $upperId = $componentId.ToUpperInvariant()

    $id = [regex]::Escape($componentId)
    $bindings = @(
        @{ Key = "candidateArtifactId_$componentId"; Pattern = '^ {6}candidateArtifactId_' + $id + ': \$\{\{ steps\.upload_' + $id + '\.outputs\.artifact-id \}\}\s*$' },
        @{ Key = "candidateArtifactDigest_$componentId"; Pattern = '^ {6}candidateArtifactDigest_' + $id + ': \$\{\{ steps\.upload_' + $id + '\.outputs\.artifact-digest \}\}\s*$' },
        @{ Key = "candidateArchiveName_$componentId"; Pattern = '^ {6}candidateArchiveName_' + $id + ': \$\{\{ steps\.prepare\.outputs\.archiveName_' + $id + ' \}\}\s*$' }
    )
    foreach ($binding in $bindings) {
        $script:checked = $script:checked + 1
        $declared = [regex]::Matches($text, $binding.Pattern, [System.Text.RegularExpressions.RegexOptions]::Multiline).Count

        if ($declared -ne 1) {
            throw "cross-stage coherence failed [static candidate output key]: expected exactly one declared output '$($binding.Key)'; found $declared"
        }
    }

    # The candidate transport is transferred by the pinned official action from this participant's own declared id.
    foreach ($transfer in @(
        @{ Key = "candidateArtifactId_$componentId transfer"; Pattern = '^ {10}artifact-ids: \$\{\{ needs\.preparation\.outputs\.candidateArtifactId_' + $id + ' \}\}\s*$' },
        @{ Key = "candidate-$componentId transfer root"; Pattern = '^ {10}path: \$\{\{ runner\.temp \}\}/candidate-' + $id + '\s*$' }
    )) {
        $script:checked = $script:checked + 1
        $declared = [regex]::Matches($text, $transfer.Pattern, [System.Text.RegularExpressions.RegexOptions]::Multiline).Count

        if ($declared -ne 1) {
            throw "cross-stage coherence failed [candidate transport binding]: expected exactly one '$($transfer.Key)'; found $declared"
        }
    }

    $script:checked = $script:checked + 1
    $capitalized = $componentId.Substring(0, 1).ToUpperInvariant() + $componentId.Substring(1)
    $transferSteps = [regex]::Matches($text, ('^ {8}id: downloadCandidate' + $capitalized + '\s*$'), [System.Text.RegularExpressions.RegexOptions]::Multiline).Count
    if ($transferSteps -ne 1) {
        throw "cross-stage coherence failed [candidate transfer step]: expected exactly one 'downloadCandidate$capitalized' step; found $transferSteps"
    }

    $script:checked = $script:checked + 1
    $uploadSteps = [regex]::Matches($text, ('^ {8}id: upload_' + $id + '\s*$'), [System.Text.RegularExpressions.RegexOptions]::Multiline).Count
    if ($uploadSteps -ne 1) {
        throw "cross-stage coherence failed [candidate upload step]: expected exactly one upload step for '$componentId'; found $uploadSteps"
    }

    $script:checked = $script:checked + 1
    $artifactNames = [regex]::Matches($text, ('^ {10}name: release-candidate-' + $id + '\s*$'), [System.Text.RegularExpressions.RegexOptions]::Multiline).Count
    if ($artifactNames -ne 1) {
        throw "cross-stage coherence failed [candidate artifact name]: expected exactly one 'release-candidate-$componentId' upload; found $artifactNames"
    }

    # Each candidate upload carries exactly two direct members: the policy-derived archive name and the distribution manifest.
    $archiveMember = '${{ env.CANDIDATE_ROOT }}/' + $componentId + '/${{ env.CANDIDATE_ARCHIVE_NAME_' + $upperId + ' }}'
    $manifestMember = '${{ env.CANDIDATE_ROOT }}/' + $componentId + '/distribution.json'
    foreach ($member in @($archiveMember, $manifestMember)) {
        $script:checked = $script:checked + 1
        $memberCount = [regex]::Matches($text, ('^ {12}' + [regex]::Escape($member) + '\s*$'), [System.Text.RegularExpressions.RegexOptions]::Multiline).Count
        if ($memberCount -ne 1) {
            throw "cross-stage coherence failed [candidate transport member]: expected exactly one upload path '$member'; found $memberCount"
        }
    }
}

# No participant may own a static candidate output key or upload that the roster does not declare.
foreach ($prefix in @("candidateArtifactId_", "candidateArtifactDigest_", "candidateArchiveName_")) {
    $script:checked = $script:checked + 1
    $declared = [regex]::Matches($text, ('^ {6}' + $prefix), [System.Text.RegularExpressions.RegexOptions]::Multiline).Count

    if ($declared -ne $componentIds.Count) {
        throw "cross-stage coherence failed [static candidate output inventory]: the workflow declares $declared '$prefix' outputs for $($componentIds.Count) roster participant(s)"
    }
}

$script:checked = $script:checked + 1
$candidateUploads = [regex]::Matches($text, '^ {10}name: release-candidate-', [System.Text.RegularExpressions.RegexOptions]::Multiline).Count
if ($candidateUploads -ne $componentIds.Count) {
    throw "cross-stage coherence failed [candidate upload inventory]: the workflow uploads $candidateUploads candidate transport(s) for $($componentIds.Count) roster participant(s)"
}

$script:checked = $script:checked + 1
$candidateTransfers = [regex]::Matches($text, '^ {8}id: downloadCandidate', [System.Text.RegularExpressions.RegexOptions]::Multiline).Count
if ($candidateTransfers -ne $componentIds.Count) {
    throw "cross-stage coherence failed [candidate transfer inventory]: the workflow transfers $candidateTransfers candidate transport(s) for $($componentIds.Count) roster participant(s)"
}

# The CLI receives the roster-registered canonical config path through the projected map. The workflow derives each release
# directory as the path's parent and each component root as that directory's parent, so every registered path must be a forward-slash
# `<component root>/release/Config.json` whose component root is non-empty; a nested root such as `infrastructure/resolver` is accepted.
foreach ($entry in $roster) {
    $checked = $checked + 1
    $registered = "$($entry.configPath)"

    if ($registered -cnotmatch '\A(?:[A-Za-z0-9_.-]+/)+release/Config\.json\z') {
        throw "cross-stage coherence failed [CLI entry registration]: participant '$($entry.componentId)' registers '$registered', which is not a forward-slash '<component root>/release/Config.json' path the workflow can derive its release directory and component root from"
    }
}

# unix.yml carries the same derivation and holds no participant or policy-path literal; it is read-only and never transfers or publishes.
function Assert-UnixCount {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][string]$Pattern,
        [Parameter(Mandatory = $true)][int]$Expected
    )

    $script:checked = $script:checked + 1
    $found = [regex]::Matches($unixText, $Pattern, [System.Text.RegularExpressions.RegexOptions]::Multiline).Count

    if ($found -ne $Expected) {
        throw "cross-stage coherence failed [$Name]: expected $Expected match(es) of '$Pattern' in $unixWorkflowPath; found $found"
    }
}

Assert-UnixCount -Name "unix qualification reads the projected config-path map" -Pattern '\$env:RELEASE_CONFIG_PATHS \| ConvertFrom-Json -AsHashtable' -Expected 1
Assert-UnixCount -Name "unix qualification fails closed on a missing map entry" -Pattern 'the projection declares no canonical config path for' -Expected 1
Assert-UnixCount -Name "unix qualification derives the release directory from the map entry" -Pattern '^ {12}\$releaseDirectory = Split-Path -Parent \(\[string\]\$configPaths\[\$component\]\)\s*$' -Expected 1
Assert-UnixCount -Name "unix qualification packs and pins from the derived release directory" -Pattern '^ {12}& dotnet fsi --nologo "\$releaseDirectory/(Build|Pin)\.fsx"\s*$' -Expected 2
Assert-UnixCount -Name "unix qualification carries no derived or literal participant path" -Pattern ('(\$component/(release|tests)/|' + $configPathAlternation + ')') -Expected 0
Assert-UnixCount -Name "unix qualification never publishes, transfers or holds a credential" -Pattern '(github\.token|secrets\.|contents: write|upload-artifact|download-artifact|MCP_RELEASE_DO_UPLOAD)' -Expected 0
Assert-UnixCount -Name "unix qualification reads the projected components once" -Pattern 'ConvertFrom-Json \$env:RELEASE_COMPONENTS' -Expected 1
Assert-UnixCount -Name "unix qualification runs the resolver packaged smoke exactly once" -Pattern '^ {10}& dotnet fsi --nologo infrastructure/resolver/tests/distribution/Smoke\.fsx\s*$' -Expected 1
Assert-UnixCount -Name "unix resolver smoke step disables native error-action handling when the preference exists" -Pattern '^ {10}if \(Test-Path variable:PSNativeCommandUseErrorActionPreference\) \{ \$PSNativeCommandUseErrorActionPreference = \$false \}\s*$' -Expected 2
Assert-UnixCount -Name "unix resolver smoke captures the native exit" -Pattern '^ {10}\$smokeCode = \$LASTEXITCODE\s*$' -Expected 1
Assert-UnixCount -Name "unix resolver smoke reports the native exit as a diagnostic" -Pattern '^ {12}Write-Host "::error::resolver packaged smoke failed \(exit \$smokeCode\)"\s*$' -Expected 1
Assert-UnixCount -Name "unix resolver smoke forwards the native exit" -Pattern '^ {12}exit \$smokeCode\s*$' -Expected 1
$script:checked = $script:checked + 1
$unixPackIndex = $unixText.IndexOf('& dotnet fsi --nologo "$releaseDirectory/Pin.fsx"', [System.StringComparison]::Ordinal)
$unixBuildIndex = $unixText.IndexOf('& dotnet build infrastructure/resolver/Resolver.fsproj -c Release', [System.StringComparison]::Ordinal)
$unixSmokeIndex = $unixText.IndexOf('& dotnet fsi --nologo infrastructure/resolver/tests/distribution/Smoke.fsx', [System.StringComparison]::Ordinal)
if ($unixPackIndex -lt 0 -or $unixBuildIndex -lt 0 -or $unixSmokeIndex -lt 0 -or $unixPackIndex -gt $unixBuildIndex -or $unixBuildIndex -gt $unixSmokeIndex) {
    throw "cross-stage coherence failed [unix smoke ordering]: the resolver smoke must follow the exact-head pack and pin and the resolver build in $unixWorkflowPath"
}

# The workflow passes the projection step's actual value; a step-local GITHUB_OUTPUT file belongs to a different step.
if ([string]::IsNullOrWhiteSpace($Components)) {
    throw "cross-stage coherence failed [projected components]: -Components must carry the projection value"
}

$checked = $checked + 1
$projected = @(ConvertFrom-Json $Components)
$expected = @($componentIds | Sort-Object)
$actual = @($projected | Sort-Object)

if (($expected -join ',') -ne ($actual -join ',')) {
    throw "cross-stage coherence failed [projection output]: projected participants [$($actual -join ', ')] do not equal the roster [$($expected -join ', ')]"
}

Write-Host "cross-stage coherence ok: $checked assertions; roster=[$($componentIds -join ', ')]"
exit 0
