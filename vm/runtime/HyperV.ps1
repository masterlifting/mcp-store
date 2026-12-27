param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('preflight', 'prepare', 'reconcile', 'create', 'start', 'stop', 'status', 'connect', 'destroy', 'reconcile-guest')]
    [string] $Operation
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$WarningPreference = 'SilentlyContinue'
$InformationPreference = 'SilentlyContinue'
$VerbosePreference = 'SilentlyContinue'
$ConfirmPreference = 'None'

# A PowerShell 7 parent leaves its module directories in the inherited path; Windows PowerShell cannot load their modules.
$env:PSModulePath = (Join-Path $env:ProgramFiles 'WindowsPowerShell\Modules') + ';' + (Join-Path $PSHOME 'Modules')

$script:Step = 'request'
$script:Secret = $null
$script:Response = $null
$script:Deadline = [DateTime]::MaxValue
$script:Dir = $null
$script:Journal = $null

$script:Names = @{
    Lock    = 'prepare.lock'
    Journal = 'prepare.json'
    Base    = 'base.json'
    Disk    = 'base.vhdx'
    Credential = 'credential.xml'
    InstallIso = 'install.iso'
    AnswerIso  = 'answer.iso'
}
$script:Account = 'mcp'
$script:ProKey = 'W269N-WFGWX-YVC9B-4J6C9-T83GX'
$script:ExtraSpaceBytes = 40GB

Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security;
using System.Text;

public static class McpVmNative
{
    public const string PasswordToken = "@@MCP-VM-PASSWORD@@";

    // The password leaves its SecureString only inside this call and is written straight into the binary ADODB.Stream.
    public static void WriteAnswer(object stream, string template, SecureString password)
    {
        IntPtr bstr = Marshal.SecureStringToBSTR(password);
        byte[] bytes = null;
        try
        {
            string xml = template.Replace(PasswordToken, SecurityElement.Escape(Marshal.PtrToStringBSTR(bstr)));
            bytes = new UTF8Encoding(false).GetBytes(xml);
            stream.GetType().InvokeMember("Write", BindingFlags.InvokeMethod, null, stream, new object[] { bytes });
        }
        finally
        {
            if (bytes != null) { Array.Clear(bytes, 0, bytes.Length); }
            Marshal.ZeroFreeBSTR(bstr);
        }
    }

    public static string Redact(string text, SecureString secret)
    {
        if (secret == null || secret.Length == 0) { return text; }
        IntPtr bstr = Marshal.SecureStringToBSTR(secret);
        try
        {
            return text.Replace(Marshal.PtrToStringBSTR(bstr), "[redacted]");
        }
        finally
        {
            Marshal.ZeroFreeBSTR(bstr);
        }
    }

    public static void WriteImage(object imageStream, string path)
    {
        IStream source = (IStream)imageStream;
        byte[] buffer = new byte[65536];
        IntPtr read = Marshal.AllocHGlobal(4);
        try
        {
            using (FileStream output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                while (true)
                {
                    source.Read(buffer, buffer.Length, read);
                    int count = Marshal.ReadInt32(read);
                    if (count <= 0) { break; }
                    output.Write(buffer, 0, count);
                }
                output.Flush(true);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(read);
        }
    }

}
'@

function Stop-With([string] $code, [string] $step, [hashtable] $data) {
    if ($null -eq $data) { $data = @{} }
    throw @{ mcpCode = $code; mcpStep = $step; mcpData = $data }
}

function Assert-Budget([string] $step) {
    if ([DateTime]::UtcNow -ge $script:Deadline) { Stop-With 'NATIVE_FAILED' $step @{ timeout = $true } }
}

function Test-Shape($object, [string[]] $names) {
    if ($null -eq $object -or $object -isnot [pscustomobject]) { return $false }
    $actual = @($object.PSObject.Properties | ForEach-Object { $_.Name } | Sort-Object)
    $expected = @($names | Sort-Object)
    if ($actual.Count -ne $expected.Count) { return $false }
    for ($i = 0; $i -lt $actual.Count; $i++) {
        if ($actual[$i] -cne $expected[$i]) { return $false }
    }
    return $true
}

function Test-Guid($value) {
    $parsed = [guid]::Empty
    return ($value -is [string]) -and [guid]::TryParseExact($value, 'D', [ref] $parsed)
}

function Read-Request {
    $stream = [Console]::OpenStandardInput()
    $buffer = New-Object byte[] 65536
    $count = 0
    $terminated = $false
    while ($true) {
        $byte = $stream.ReadByte()
        if ($byte -lt 0) { break }
        if ($byte -eq 10) { $terminated = $true; break }
        if ($count -ge $buffer.Length) { Stop-With 'INVALID_INPUT' 'request' }
        $buffer[$count++] = $byte
    }
    if (-not $terminated -or $count -eq 0 -or $stream.ReadByte() -ne -1) { Stop-With 'INVALID_INPUT' 'request' }
    if ($buffer[$count - 1] -eq 13) { $count-- }
    if ($count -eq 0) { Stop-With 'INVALID_INPUT' 'request' }
    for ($index = 0; $index -lt $count; $index++) {
        if ($buffer[$index] -eq 13) { Stop-With 'INVALID_INPUT' 'request' }
    }
    try {
        $text = (New-Object System.Text.UTF8Encoding($false, $true)).GetString($buffer, 0, $count)
        return (ConvertFrom-Json -InputObject $text)
    } catch {
        Stop-With 'INVALID_INPUT' 'request'
    }
}

function Assert-Request($request, [string[]] $names) {
    if (-not (Test-Shape $request $names)) { Stop-With 'INVALID_INPUT' 'request' }
    foreach ($name in $names) {
        $value = $request.$name
        if ($name -ceq 'budgetSeconds') {
            if ($value -isnot [int] -and $value -isnot [long]) { Stop-With 'INVALID_INPUT' 'request' }
            if ($value -lt 30 -or $value -gt 36000) { Stop-With 'INVALID_INPUT' 'request' }
        } elseif ($name -ceq 'attemptId') {
            if (-not (Test-Guid $value)) { Stop-With 'INVALID_INPUT' 'request' }
        } elseif ($Operation -ceq 'prepare' -and ($name -ceq 'iso' -or $name -ceq 'workPath' -or $name -ceq 'path')) {
            continue
        } elseif ($value -isnot [string] -or $value.Length -eq 0 -or $value.Length -gt 400) {
            Stop-With 'INVALID_INPUT' 'request'
        }
    }
}

function Assert-GuestRequest($request, [string[]] $names) {
    if (-not (Test-Shape $request $names)) { Stop-With 'INVALID_INPUT' 'request' }
    foreach ($name in $names) {
        $value = $request.$name
        switch -CaseSensitive ($name) {
            'id' {
                if (-not (Test-Guid $value)) { Stop-With 'INVALID_INPUT' 'request' }
            }
            'budgetSeconds' {
                if (($value -isnot [int] -and $value -isnot [long]) -or $value -lt 30 -or $value -gt 36000) {
                    Stop-With 'INVALID_INPUT' 'request'
                }
            }
            'startupTimeoutMs' {
                if (($value -isnot [int] -and $value -isnot [long]) -or $value -lt 10000 -or $value -gt 600000) {
                    Stop-With 'INVALID_INPUT' 'request'
                }
            }
            default {
                if ($value -isnot [string]) { Stop-With 'INVALID_INPUT' 'request' }
            }
        }
    }
}

function Assert-GuestDirectory($value, [string] $id) {
    try {
        if ($value -isnot [string] -or $value -notmatch '^[A-Za-z]:\\' -or
            $value.EndsWith('\') -or $value.Length -gt 200 -or
            [IO.Path]::GetFullPath($value) -cne $value -or
            [IO.Path]::GetFileName($value) -cne $id) {
            Stop-With 'INVALID_INPUT' 'directory'
        }
    } catch { Stop-With 'INVALID_INPUT' 'directory' }
    return $value
}

function Test-Inside([string] $root, [string] $path) {
    $trimmed = $root.TrimEnd('\')
    return $path.Equals($trimmed, [StringComparison]::OrdinalIgnoreCase) -or
        $path.StartsWith($trimmed + '\', [StringComparison]::OrdinalIgnoreCase)
}

function Get-VolumeSpace([string] $path, [object[]] $mounts) {
    $best = $null
    foreach ($mount in $mounts) {
        $name = [string]$mount.name
        if ((Test-Inside $name $path) -and ($null -eq $best -or $name.Length -gt $best.name.Length)) {
            $best = $mount
        }
    }
    if ($null -eq $best) { Stop-With 'NATIVE_FAILED' 'space' }
    return @{ identity = [string]$best.device; available = [long]$best.available }
}

function Get-Attributes([string] $path) {
    try {
        return [IO.File]::GetAttributes($path)
    } catch [IO.FileNotFoundException] {
        return $null
    } catch [IO.DirectoryNotFoundException] {
        return $null
    }
}

function Assert-DirectoryPath($value, [bool] $lexicalOnly = $false) {
    if ($value -isnot [string] -or $value.Length -eq 0) { Stop-With 'INVALID_INPUT' 'path' }
    $full = $null
    try { $full = [IO.Path]::GetFullPath($value) } catch { Stop-With 'INVALID_INPUT' 'path' }
    if ($value -notmatch '^[A-Za-z]:\\' -or $full -cne $value -or $value.EndsWith('\') -or $value.Length -gt 160) {
        Stop-With 'INVALID_INPUT' 'path'
    }
    if ($lexicalOnly) { return $value }
    $current = $value
    while (-not [string]::IsNullOrEmpty($current)) {
        $attributes = Get-Attributes $current
        if ($null -ne $attributes) {
            if (($attributes -band [IO.FileAttributes]::Directory) -eq 0) { Stop-With 'INVALID_INPUT' 'path' }
        }
        $current = [IO.Path]::GetDirectoryName($current)
    }
    return $value
}

function Assert-IsoPath($value) {
    if ($value -isnot [string] -or $value.Length -eq 0 -or $value.Length -gt 400) { Stop-With 'INVALID_INPUT' 'path' }
    $full = $null
    try { $full = [IO.Path]::GetFullPath($value) } catch { Stop-With 'INVALID_INPUT' 'path' }
    if ($value -notmatch '^[A-Za-z]:\\' -or $full -cne $value -or -not $value.EndsWith('.iso', [StringComparison]::OrdinalIgnoreCase)) {
        Stop-With 'INVALID_INPUT' 'path'
    }
    return $value
}

function Get-HyperVStatus {
    $reason = $null
    if (-not (Get-Module -ListAvailable -Name Hyper-V)) {
        $reason = 'module'
    } else {
        try {
            Import-Module Hyper-V -ErrorAction Stop
            $service = Get-Service -Name vmms -ErrorAction Stop
            if ($service.Status -ne 'Running') { $reason = 'service' }
        } catch {
            $reason = 'service'
        }
    }
    if ($null -eq $reason) {
        try {
            $null = Get-VMHost -ErrorAction Stop
        } catch {
            $administrators = New-Object Security.Principal.SecurityIdentifier('S-1-5-32-578')
            $member = [Security.Principal.WindowsIdentity]::GetCurrent().Groups -contains $administrators
            $reason = if ($member) { 'host' } else { 'membership' }
        }
    }
    return $reason
}

function Read-Record([string] $directory, [string] $name) {
    $path = Join-Path $directory $name
    if ($null -eq (Get-Attributes $path)) {
        return @{ state = 'absent'; value = $null }
    }
    try { $text = [IO.File]::ReadAllText($path) } catch { return @{ state = 'invalid'; value = $null } }
    try { return @{ state = 'ok'; value = (ConvertFrom-Json -InputObject $text) } } catch { return @{ state = 'invalid'; value = $null } }
}

function Save-Record([string] $directory, [string] $name, [string] $attempt, $object) {
    $target = Join-Path $directory $name
    $temp = Join-Path $directory (Get-TempName $name $attempt)
    [IO.File]::WriteAllText($temp, (ConvertTo-Json -InputObject $object -Depth 6 -Compress))
    if ([IO.File]::Exists($target)) {
        [IO.File]::Replace($temp, $target, [System.Management.Automation.Language.NullString]::Value)
    } else {
        [IO.File]::Move($temp, $target)
    }
}

function Get-TempName([string] $name, [string] $attempt) { return $name + '.' + $attempt + '.tmp' }

# Returns the one attempt id when the base directory holds only the lock and record temp files of that attempt.
function Get-TempAttempt([string] $directory) {
    $attempts = @()
    foreach ($entry in [IO.Directory]::GetFileSystemEntries($directory)) {
        $name = [IO.Path]::GetFileName($entry)
        if ($name -ceq $script:Names.Lock) { continue }
        $tempMatch = [regex]::Match($name, '^(?:prepare\.json|base\.json)\.([0-9a-fA-F-]+)\.tmp$')
        if (-not $tempMatch.Success) { return $null }
        $attempt = $tempMatch.Groups[1].Value
        if (-not (Test-Guid $attempt)) { return $null }
        if ($attempts -cnotcontains $attempt) { $attempts += $attempt }
    }
    if ($attempts.Count -ne 1) { return $null }
    return $attempts[0]
}

$script:TempPattern = '^(prepare|base)\.json\.[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\.tmp\z'

function Test-BaseRecord($value) {
    if (-not (Test-Shape $value @('kind', 'attemptId', 'created', 'tpm', 'account', 'iso', 'disk'))) { return $false }
    if ($value.kind -isnot [string] -or $value.kind -cne 'mcp-vm-base' -or -not (Test-Guid $value.attemptId)) { return $false }
    if ($value.tpm -isnot [bool] -or $value.account -isnot [string] -or $value.account -cne $script:Account -or $value.disk -isnot [string] -or $value.disk -cne $script:Names.Disk) { return $false }
    $created = [DateTimeOffset]::MinValue
    if ($value.created -isnot [string] -or -not [DateTimeOffset]::TryParseExact($value.created, 'o', [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::None, [ref] $created)) { return $false }
    if (-not (Test-Shape $value.iso @('name', 'size'))) { return $false }
    return ($value.iso.name -is [string]) -and ($value.iso.name.Length -gt 0) -and
        ($value.iso.size -is [int] -or $value.iso.size -is [long]) -and ($value.iso.size -ge 0)
}

function Test-GuestRecord($value, [string] $directory, [string] $id) {
    if (-not (Test-Shape $value @('kind', 'id', 'state', 'created', 'name', 'parent', 'disk'))) { return $false }
    if (-not (Test-Guid $id) -or $value.kind -isnot [string] -or $value.kind -cne 'mcp-vm-guest' -or
        $value.id -isnot [string] -or $value.id -cne $id -or
        $value.state -isnot [string] -or @('pending', 'created') -cnotcontains $value.state -or
        $value.name -isnot [string] -or $value.name -cne ('mcp-vm-' + $id) -or
        $value.disk -isnot [string] -or $value.disk -cne 'disk.vhdx' -or
        $value.parent -isnot [string] -or $value.created -isnot [string]) { return $false }
    $created = [DateTimeOffset]::MinValue
    if (-not [DateTimeOffset]::TryParseExact($value.created, 'o', [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::None, [ref] $created) -or
        $created.Offset -ne [TimeSpan]::Zero) { return $false }
    try {
        $parentDirectory = [IO.Path]::GetDirectoryName($value.parent)
        if ([IO.Path]::GetFileName($value.parent) -cne $script:Names.Disk) { return $false }
        $null = Assert-DirectoryPath $parentDirectory $true
        if ((Join-Path $parentDirectory $script:Names.Disk) -cne $value.parent) { return $false }
        if ((Test-Inside $directory $parentDirectory) -or (Test-Inside $parentDirectory $directory)) { return $false }
    } catch { return $false }
    return $true
}

function Get-GuestRecords([string] $root) {
    if (-not [IO.Directory]::Exists($root)) { return }
    $records = @(foreach ($directory in [IO.Directory]::GetDirectories($root)) {
        try {
            $id = [IO.Path]::GetFileName($directory)
            if (-not (Test-Guid $id) -or $directory.Length -gt 200) { continue }
            $record = Read-Record $directory 'guest.json'
            if ($record.state -eq 'ok' -and (Test-GuestRecord $record.value $directory $id)) {
                @{ id = $id; state = $record.value.state; created = $record.value.created }
            }
        } catch { continue }
    })
    $records | Sort-Object -Property { $_.created } -Descending | Select-Object -First 64
}

function Test-Credential([string] $directory) {
    if (-not [IO.File]::Exists((Join-Path $directory $script:Names.Credential))) { return $false }
    try {
        $credential = Import-Clixml -LiteralPath (Join-Path $directory $script:Names.Credential)
        return ($credential -is [pscredential]) -and $credential.UserName -ceq $script:Account
    } catch {
        return $false
    }
}

function Get-BaseState([string] $directory) {
    $result = @{ state = 'absent'; created = $null; credential = $false; foreign = $false }
    if (-not [IO.Directory]::Exists($directory)) { return $result }
    $entries = @([IO.Directory]::GetFileSystemEntries($directory))
    $names = @($entries | ForEach-Object { [IO.Path]::GetFileName($_) })
    $owned = @($script:Names.Lock, $script:Names.Journal, $script:Names.Base, $script:Names.Disk, $script:Names.Credential)
    foreach ($entry in $entries) {
        $name = [IO.Path]::GetFileName($entry)
        if (($owned -cnotcontains $name -and $name -cnotmatch $script:TempPattern) -or [IO.Directory]::Exists($entry)) {
            $result.state = 'unknown'
            $result.foreign = $true
            return $result
        }
    }
    $content = @($names | Where-Object { $_ -cne $script:Names.Lock })
    if ($content.Count -eq 0) { return $result }
    $result.state = 'damaged'
    $result.credential = Test-Credential $directory
    $base = Read-Record $directory $script:Names.Base
    if ($base.state -eq 'ok') {
        $disk = Join-Path $directory $script:Names.Disk
        $diskAttributes = Get-Attributes $disk
        if ((Test-BaseRecord $base.value) -and $null -ne $diskAttributes -and ($diskAttributes -band [IO.FileAttributes]::ReadOnly) -ne 0 -and $result.credential) {
            $result.state = 'ready'
            $result.created = $base.value.created
        } else {
            $result.state = 'damaged'
        }
        return $result
    }
    if ($base.state -eq 'invalid') {
        $result.state = 'damaged'
        return $result
    }
    if ($names -ccontains $script:Names.Journal -or @($names | Where-Object { $_ -cmatch $script:TempPattern }).Count -gt 0) {
        $result.state = 'incomplete'
    } else {
        $result.state = 'damaged'
    }
    return $result
}

function Open-Lock([string] $directory) {
    $path = Join-Path $directory $script:Names.Lock
    try {
        $stream = New-Object IO.FileStream($path, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    } catch [IO.IOException] {
        # New-Object wraps the constructor failure; the Win32 code is on the inner IOException.
        $failure = if ($null -ne $_.Exception.InnerException) { $_.Exception.InnerException } else { $_.Exception }
        $code = $failure.HResult -band 0xFFFF
        if ($code -eq 32 -or $code -eq 33) { Stop-With 'BUSY' 'lock' }
        Stop-With 'NATIVE_FAILED' 'lock'
    }
    return $stream
}

function Open-GuestLock([string] $root, [string] $id) {
    $path = Join-Path $root ($id + '.lock')
    try {
        return (New-Object IO.FileStream($path, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite,
            [IO.FileShare]::None, 4096, [IO.FileOptions]::DeleteOnClose))
    } catch {
        $failure = $_.Exception
        while ($null -ne $failure.InnerException) { $failure = $failure.InnerException }
        if ($failure -is [IO.IOException]) {
            $code = $failure.HResult -band 0xFFFF
            if ($code -eq 32 -or $code -eq 33) { Stop-With 'BUSY' 'lock' }
        }
        Stop-With 'NATIVE_FAILED' 'lock'
    }
}

function Remove-EmptyTree([string] $path) {
    foreach ($entry in @([IO.Directory]::GetDirectories($path))) {
        $attributes = Get-Attributes $entry
        if ($null -eq $attributes) { continue }
        Remove-EmptyTree $entry
        try { [IO.Directory]::Delete($entry) } catch [IO.IOException] { $null = $_ }
    }
}

# Removes only empty Hyper-V folders under the builder's own configuration directory; true when that directory is gone.
function Remove-BuilderDirectory([string] $root) {
    $attributes = Get-Attributes $root
    if ($null -eq $attributes) { return $true }
    if (($attributes -band [IO.FileAttributes]::Directory) -eq 0) { return $false }
    Remove-EmptyTree $root
    try { [IO.Directory]::Delete($root) } catch [IO.IOException] { $null = $_ }
    return $null -eq (Get-Attributes $root)
}

# Returns the VM, or $null only when a successful listing confirms it does not exist; any other failure throws.
function Find-Vm([guid] $id) {
    try {
        return (Get-VM -Id $id -ErrorAction Stop)
    } catch {
        $listed = @(Get-VM -ErrorAction Stop)
        if (@($listed | Where-Object { $_.Id -eq $id }).Count -ne 0) { throw }
        return $null
    }
}

# True only when a successful listing shows no VM with the attempt's builder name.
function Test-BuilderNameFree([string] $attempt) {
    try {
        return @(Get-VM -ErrorAction Stop | Where-Object { $_.Name -ceq ('mcp-vm-base-' + $attempt) }).Count -eq 0
    } catch {
        return $false
    }
}

function Test-BuilderVm($vm, $journal) {
    return $vm.Name -ceq $journal.builderName
}

# Returns the validated builder VM, 'none' when it is confirmed absent, or 'doubt' when ownership or absence is not proven.
function Resolve-BuilderVm($journal) {
    try {
        $vm = $null
        if ($null -ne $journal.vmId) {
            $vm = Find-Vm ([guid]$journal.vmId)
            if ($null -eq $vm) { return 'none' }
        } else {
            $found = @(Get-VM -ErrorAction Stop | Where-Object { $_.Name -ceq $journal.builderName })
            if ($found.Count -eq 0) { return 'none' }
            if ($found.Count -gt 1) { return 'doubt' }
            $vm = $found[0]
        }
        if (-not (Test-BuilderVm $vm $journal)) { return 'doubt' }
        return $vm
    } catch {
        return 'doubt'
    }
}

function Remove-BuilderVm($journal) {
    $vm = Resolve-BuilderVm $journal
    if ($vm -is [string]) { return $vm -ceq 'none' }
    $id = $vm.Id
    if ($vm.State -ne 'Off') {
        Stop-VM -VM $vm -TurnOff -Force -ErrorAction Stop
        $limit = [DateTime]::UtcNow.AddSeconds(60)
        while ((Get-VM -Id $id -ErrorAction Stop).State -ne 'Off') {
            Assert-Budget $script:Step
            if ([DateTime]::UtcNow -ge $limit) { return $false }
            Start-Sleep -Seconds 1
        }
    }
    $vm = Find-Vm $id
    if ($null -eq $vm) { return $true }
    if ($vm.Name -cne $journal.builderName -or $vm.State -ne 'Off') { return $false }
    $vm | Remove-VM -Force -ErrorAction Stop
    try { return $null -eq (Find-Vm $id) } catch { return $false }
}
function Test-JournalRecord($value, [string] $directory) {
    if (-not (Test-Shape $value @('kind', 'attemptId', 'phase', 'builderName', 'vmId', 'tpm', 'iso', 'workPath'))) { return $false }
    if ($value.kind -isnot [string] -or $value.kind -cne 'mcp-vm-prepare' -or -not (Test-Guid $value.attemptId)) { return $false }
    if ($value.phase -isnot [string] -or @('started', 'builder', 'secret', 'attached', 'sealing') -cnotcontains $value.phase) { return $false }
    if ($value.builderName -isnot [string] -or $value.builderName -cne ('mcp-vm-base-' + $value.attemptId)) { return $false }
    if ($value.phase -ceq 'started') {
        if ($null -ne $value.vmId) { return $false }
    } elseif (-not (Test-Guid $value.vmId)) { return $false }
    if ($null -ne $value.tpm -and $value.tpm -isnot [bool]) { return $false }
    if (-not (Test-Shape $value.iso @('name', 'size'))) { return $false }
    if ($value.iso.name -isnot [string] -or $value.iso.name.Length -eq 0) { return $false }
    if (($value.iso.size -isnot [int] -and $value.iso.size -isnot [long]) -or $value.iso.size -lt 0) { return $false }
    $workPath = $value.workPath
    if ($workPath -isnot [string] -or $workPath -notmatch '^[A-Za-z]:\\' -or $workPath.Length -gt 160 -or $workPath.EndsWith('\')) { return $false }
    try {
        if ([IO.Path]::GetFullPath($workPath) -cne $workPath) { return $false }
    } catch { return $false }
    return -not (Test-Inside $directory $workPath) -and -not (Test-Inside $workPath $directory)
}

# Outcomes: committed, removed, retained. The caller holds the directory lock. Only entries of the expected attempt are deleted.
function Invoke-Reconcile([string] $directory, [string] $expectedAttempt) {
    $base = Read-Record $directory $script:Names.Base
    $journal = Read-Record $directory $script:Names.Journal
    if ($base.state -eq 'invalid' -or $journal.state -eq 'invalid') { return 'retained' }
    if ($journal.state -eq 'ok' -and -not (Test-JournalRecord $journal.value $directory)) { return 'retained' }
    if ($base.state -eq 'ok') {
        if (-not (Test-BaseRecord $base.value) -or $base.value.attemptId -cne $expectedAttempt -or (Get-BaseState $directory).state -cne 'ready') { return 'retained' }
        if ($journal.state -eq 'ok') {
            if ($journal.value.attemptId -cne $expectedAttempt) { return 'retained' }
            try { [IO.File]::Delete((Join-Path $directory $script:Names.Journal)) } catch { return 'retained' }
        }
        return 'committed'
    }
    if ($journal.state -ne 'ok') {
        $allowed = @($script:Names.Lock, (Get-TempName $script:Names.Journal $expectedAttempt), (Get-TempName $script:Names.Base $expectedAttempt))
        $names = @([IO.Directory]::GetFileSystemEntries($directory) | ForEach-Object { [IO.Path]::GetFileName($_) })
        if (@($names | Where-Object { $allowed -cnotcontains $_ }).Count -gt 0) { return 'retained' }
        if (-not (Test-BuilderNameFree $expectedAttempt)) { return 'retained' }
    }
    $clean = $true
    if ($journal.state -eq 'ok') {
        $record = $journal.value
        if ($record.attemptId -cne $expectedAttempt) { return 'retained' }
        $own = @($script:Names.Lock, $script:Names.Journal, $script:Names.Credential, $script:Names.Disk, (Get-TempName $script:Names.Journal $expectedAttempt), (Get-TempName $script:Names.Base $expectedAttempt))
        $entries = @([IO.Directory]::GetFileSystemEntries($directory) | ForEach-Object { [IO.Path]::GetFileName($_) })
        if (@($entries | Where-Object { $own -cnotcontains $_ }).Count -gt 0) { return 'retained' }
        $attemptDir = Join-Path $record.workPath $record.builderName
        # A retained builder VM keeps every file it may use.
        try {
            if (-not (Remove-BuilderVm $record)) { return 'retained' }
        } catch { return 'retained' }
        $order = @(
            (Join-Path $attemptDir $script:Names.AnswerIso),
            (Join-Path $directory $script:Names.Credential),
            (Join-Path $attemptDir $script:Names.InstallIso),
            (Join-Path $directory $script:Names.Disk)
        )
        foreach ($path in $order) {
            Assert-Budget $script:Step
            try {
                $attributes = Get-Attributes $path
                if ($null -ne $attributes) {
                    if (($attributes -band [IO.FileAttributes]::ReadOnly) -ne 0) {
                        [IO.File]::SetAttributes($path, ($attributes -band (-bnot [IO.FileAttributes]::ReadOnly)))
                    }
                    [IO.File]::Delete($path)
                }
            } catch { $clean = $false }
        }
        if ($clean) {
            try {
                if (-not (Remove-BuilderDirectory $attemptDir)) { $clean = $false }
            } catch { $clean = $false }
        }
    }
    foreach ($name in @($script:Names.Journal, $script:Names.Base)) {
        try { [IO.File]::Delete((Join-Path $directory (Get-TempName $name $expectedAttempt))) } catch { $clean = $false }
    }
    if (-not $clean) { return 'retained' }
    if ($journal.state -eq 'ok') {
        try { [IO.File]::Delete((Join-Path $directory $script:Names.Journal)) } catch { return 'retained' }
    }
    return 'removed'
}

function Save-Journal { Save-Record $script:Dir $script:Names.Journal $script:Journal.attemptId $script:Journal }

function Set-JournalPhase([string] $phase) {
    $script:Journal.phase = $phase
    Save-Journal
}

function New-Password {
    $alphabet = 'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789-_=+.'
    $limit = 256 - (256 % $alphabet.Length)
    $generator = [Security.Cryptography.RandomNumberGenerator]::Create()
    $password = New-Object Security.SecureString
    foreach ($character in 'Aa2.'.ToCharArray()) { $password.AppendChar($character) }
    $bytes = New-Object byte[] 64
    while ($password.Length -lt 28) {
        $generator.GetBytes($bytes)
        foreach ($value in $bytes) {
            if ($value -lt $limit -and $password.Length -lt 28) { $password.AppendChar($alphabet[$value % $alphabet.Length]) }
        }
    }
    $generator.Dispose()
    $password.MakeReadOnly()
    return $password
}

# The template carries a placeholder; the password is substituted inside McpVmNative.WriteAnswer.
function New-AnswerXml([bool] $bypass) {
    $component = 'processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS"'
    $commands = ''
    if ($bypass) {
        $order = 0
        $commands = '<RunSynchronous>'
        foreach ($entry in @('BypassTPMCheck', 'BypassSecureBootCheck', 'BypassRAMCheck')) {
            $order++
            $commands += '<RunSynchronousCommand wcm:action="add"><Order>' + $order + '</Order><Path>reg.exe add HKLM\SYSTEM\Setup\LabConfig /v ' + $entry + ' /t REG_DWORD /d 1 /f</Path></RunSynchronousCommand>'
        }
        $commands += '</RunSynchronous>'
    }
    $locale = '<InputLocale>en-US</InputLocale><SystemLocale>en-US</SystemLocale><UILanguage>en-US</UILanguage><UserLocale>en-US</UserLocale>'
    return @"
<?xml version="1.0" encoding="utf-8"?>
<unattend xmlns="urn:schemas-microsoft-com:unattend" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State">
<settings pass="windowsPE">
<component name="Microsoft-Windows-International-Core-WinPE" $component><SetupUILanguage><UILanguage>en-US</UILanguage></SetupUILanguage>$locale</component>
<component name="Microsoft-Windows-Setup" $component>$commands
<DiskConfiguration><Disk wcm:action="add"><DiskID>0</DiskID><WillWipeDisk>true</WillWipeDisk>
<CreatePartitions>
<CreatePartition wcm:action="add"><Order>1</Order><Type>EFI</Type><Size>260</Size></CreatePartition>
<CreatePartition wcm:action="add"><Order>2</Order><Type>MSR</Type><Size>16</Size></CreatePartition>
<CreatePartition wcm:action="add"><Order>3</Order><Type>Primary</Type><Extend>true</Extend></CreatePartition>
</CreatePartitions>
<ModifyPartitions>
<ModifyPartition wcm:action="add"><Order>1</Order><PartitionID>1</PartitionID><Format>FAT32</Format><Label>System</Label></ModifyPartition>
<ModifyPartition wcm:action="add"><Order>2</Order><PartitionID>2</PartitionID></ModifyPartition>
<ModifyPartition wcm:action="add"><Order>3</Order><PartitionID>3</PartitionID><Format>NTFS</Format><Label>Windows</Label><Letter>C</Letter></ModifyPartition>
</ModifyPartitions></Disk></DiskConfiguration>
<ImageInstall><OSImage><InstallFrom><MetaData wcm:action="add"><Key>/IMAGE/NAME</Key><Value>Windows 11 Pro</Value></MetaData></InstallFrom>
<InstallTo><DiskID>0</DiskID><PartitionID>3</PartitionID></InstallTo></OSImage></ImageInstall>
<UserData><AcceptEula>true</AcceptEula><ProductKey><Key>$($script:ProKey)</Key></ProductKey></UserData>
</component>
</settings>
<settings pass="specialize">
<component name="Microsoft-Windows-Deployment" $component><RunSynchronous><RunSynchronousCommand wcm:action="add"><Order>1</Order><Path>reg.exe add HKLM\SYSTEM\CurrentControlSet\Control\BitLocker /v PreventDeviceEncryption /t REG_DWORD /d 1 /f</Path></RunSynchronousCommand></RunSynchronous></component>
</settings>
<settings pass="oobeSystem">
<component name="Microsoft-Windows-International-Core" $component>$locale</component>
<component name="Microsoft-Windows-Shell-Setup" $component>
<OOBE><HideEULAPage>true</HideEULAPage><HideOEMRegistrationScreen>true</HideOEMRegistrationScreen><HideOnlineAccountScreens>true</HideOnlineAccountScreens><HideWirelessSetupInOOBE>true</HideWirelessSetupInOOBE><HideLocalAccountScreen>true</HideLocalAccountScreen><ProtectYourPC>3</ProtectYourPC></OOBE>
<UserAccounts><LocalAccounts><LocalAccount wcm:action="add"><Name>$($script:Account)</Name><Group>Administrators</Group><Password><Value>$([McpVmNative]::PasswordToken)</Value><PlainText>true</PlainText></Password></LocalAccount></LocalAccounts></UserAccounts>
<TimeZone>UTC</TimeZone>
</component>
</settings>
</unattend>
"@
}

# The answer file is only ever held in memory and handed to IMAPI2FS through an ADODB.Stream IStream.
function Write-AnswerIso([string] $template, [securestring] $password, [string] $directory, [string] $name) {
    $stream = $null
    $image = $null
    try {
        $stream = New-Object -ComObject ADODB.Stream
        $stream.Type = 1
        $stream.Open()
        [McpVmNative]::WriteAnswer($stream, $template, $password)
        $stream.Position = 0
        $image = New-Object -ComObject IMAPI2FS.MsftFileSystemImage
        $image.FileSystemsToCreate = 3
        $image.VolumeName = 'UNATTEND'
        $image.Root.AddFile('Autounattend.xml', $stream)
        $result = $image.CreateResultImage()
        [McpVmNative]::WriteImage($result.ImageStream, (Join-Path $directory $name))
    } finally {
        if ($null -ne $stream) { try { $stream.Close() } catch { $null = $_ } ; [void][Runtime.InteropServices.Marshal]::ReleaseComObject($stream) }
        if ($null -ne $image) { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($image) }
    }
}

function Send-BootKeys($vm) {
    $namespace = 'root\virtualization\v2'
    $system = Get-CimInstance -Namespace $namespace -ClassName Msvm_ComputerSystem -Filter ("Name='" + $vm.Id.ToString() + "'")
    $keyboard = $null
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($clock.Elapsed.TotalSeconds -lt 25) {
        Assert-Budget 'boot'
        if ($null -eq $keyboard) { $keyboard = Get-CimAssociatedInstance -InputObject $system -ResultClassName Msvm_Keyboard }
        if ($null -ne $keyboard) {
            try { $null = Invoke-CimMethod -InputObject $keyboard -MethodName TypeKey -Arguments @{ keyCode = [uint32]13 } } catch { $keyboard = $null }
        }
        Start-Sleep -Milliseconds 500
    }
}

function Wait-Direct([guid] $vmId, [pscredential] $credential) {
    $session = $null
    while ($null -eq $session) {
        Assert-Budget 'install'
        if ((Get-VM -Id $vmId -ErrorAction Stop).State -ne 'Running') { Stop-With 'NATIVE_FAILED' 'install' }
        try {
            $session = New-PSSession -VMId $vmId -Credential $credential -ErrorAction Stop
        } catch {
            Start-Sleep -Seconds 20
        }
    }
    return $session
}

# Deletes every answer file in the places Setup leaves copies, then verifies none remain; nothing is read or scanned, and the guest never receives the password.
$script:GuestCheck = {
    param([string] $account)
    $ErrorActionPreference = 'Stop'
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $elevated = ([Security.Principal.WindowsPrincipal]$identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    $caption = (Get-CimInstance Win32_OperatingSystem).Caption
    $volume = Get-BitLockerVolume -MountPoint C:
    $locations = @(
        @{ path = 'C:\Windows\Panther'; recurse = $true },
        @{ path = 'C:\Windows\System32\Sysprep'; recurse = $true },
        @{ path = 'C:\$Windows.~BT\Sources\Panther'; recurse = $true },
        @{ path = 'C:\'; recurse = $false }
    )
    $remaining = 0
    foreach ($location in $locations) {
        try {
            $null = [IO.File]::GetAttributes($location.path)
        } catch [IO.DirectoryNotFoundException] {
            continue
        } catch [IO.FileNotFoundException] {
            continue
        }
        $option = if ($location.recurse) { [IO.SearchOption]::AllDirectories } else { [IO.SearchOption]::TopDirectoryOnly }
        foreach ($file in @([IO.Directory]::GetFiles($location.path, '*unattend*.xml', $option))) {
            [IO.File]::Delete($file)
        }
        $remaining += @([IO.Directory]::GetFiles($location.path, '*unattend*.xml', $option)).Count
    }
    return [pscustomobject]@{
        edition   = $caption
        user      = $identity.Name
        elevated  = $elevated
        bitlocker = ('{0}/{1}' -f $volume.ProtectionStatus, $volume.VolumeStatus)
        remaining = $remaining
        account   = $account
    }
}

function Test-GuestResult($result) {
    $named = ($result.user -split '\\')[-1]
    return $result.edition -ceq 'Microsoft Windows 11 Pro' -and $named -ceq $script:Account -and $result.elevated -eq $true -and
        $result.bitlocker -ceq 'Off/FullyDecrypted' -and $result.remaining -eq 0
}
function Get-AttemptId($request) { return $request.attemptId }

function Invoke-Build([string] $iso, [string] $attempt, [long] $isoSize, [string] $workPath) {
    $dir = $script:Dir
    $name = 'mcp-vm-base-' + $attempt
    $attemptDir = Join-Path $workPath $name
    $script:Step = 'journal'
    $script:Journal = [ordered]@{
        kind        = 'mcp-vm-prepare'
        attemptId   = $attempt
        phase       = 'started'
        builderName = $name
        vmId        = $null
        tpm         = $null
        iso         = [ordered]@{ name = [IO.Path]::GetFileName($iso); size = $isoSize }
        workPath    = $workPath
    }
    Save-Journal
    try { [void][IO.Directory]::CreateDirectory($workPath) } catch { Stop-With 'NATIVE_FAILED' 'journal' }

    $script:Step = 'builder'
    $vhd = Join-Path $dir $script:Names.Disk
    if ($null -ne (Get-Attributes $vhd)) { Stop-With 'NATIVE_FAILED' 'builder' }
    $null = New-VHD -Path $vhd -SizeBytes 64GB -Dynamic -ErrorAction Stop
    $vm = New-VM -Name $name -Generation 2 -MemoryStartupBytes 4GB -VHDPath $vhd -Path $workPath -ErrorAction Stop
    $script:Journal.vmId = $vm.Id.ToString()
    $script:Journal.phase = 'builder'
    Save-Journal
    $vm = Get-VM -Id $vm.Id -ErrorAction Stop
    if (-not (Test-BuilderVm $vm ([pscustomobject]$script:Journal))) { Stop-With 'NATIVE_FAILED' 'builder' }
    Get-VMNetworkAdapter -VM $vm | Remove-VMNetworkAdapter
    Set-VMProcessor -VM $vm -Count 2
    Set-VMMemory -VM $vm -DynamicMemoryEnabled $false
    Set-VM -VM $vm -AutomaticCheckpointsEnabled $false -CheckpointType Disabled
    Set-VMFirmware -VM $vm -EnableSecureBoot On -SecureBootTemplate MicrosoftWindows

    $script:Step = 'tpm'
    $tpm = $true
    try {
        Set-VMKeyProtector -VM $vm -NewLocalKeyProtector
        Enable-VMTPM -VM $vm
    } catch {
        $tpm = $false
    }
    $script:Journal.tpm = $tpm
    Save-Journal

    $script:Step = 'copy-iso'
    Assert-Budget 'copy-iso'
    [void][IO.Directory]::CreateDirectory($attemptDir)
    [IO.File]::Copy($iso, (Join-Path $attemptDir $script:Names.InstallIso), $false)

    Assert-Budget 'answer'
    $script:Step = 'answer'
    $password = New-Password
    $script:Secret = $password
    if ($null -ne (Get-Attributes (Join-Path $dir $script:Names.Credential))) { Stop-With 'NATIVE_FAILED' 'answer' }
    $credential = New-Object pscredential($script:Account, $password)
    $credential | Export-Clixml -LiteralPath (Join-Path $dir $script:Names.Credential)
    Write-AnswerIso (New-AnswerXml (-not $tpm)) $password $attemptDir $script:Names.AnswerIso
    $script:Journal.phase = 'secret'
    Save-Journal

    $script:Step = 'boot'
    $existingBootOrder = @((Get-VMFirmware -VM $vm).BootOrder)
    $installDrive = Add-VMDvdDrive -VM $vm -Path (Join-Path $attemptDir $script:Names.InstallIso) -Passthru
    $answerDrive = Add-VMDvdDrive -VM $vm -Path (Join-Path $attemptDir $script:Names.AnswerIso) -Passthru
    $script:Journal.phase = 'attached'
    Save-Journal
    Set-VMFirmware -VM $vm -BootOrder (@($installDrive, $answerDrive) + $existingBootOrder)
    Start-VM -VM $vm
    Send-BootKeys $vm

    $script:Step = 'install'
    $session = Wait-Direct $vm.Id $credential

    $script:Step = 'verify'
    try {
        $guest = Invoke-Command -Session $session -ScriptBlock $script:GuestCheck -ArgumentList $script:Account
    } finally {
        Remove-PSSession $session
    }
    if (-not (Test-GuestResult $guest)) { Stop-With 'NATIVE_FAILED' 'verify' }
    $password = $null

    $script:Step = 'shutdown'
    Stop-VM -VM (Get-VM -Id $vm.Id) -ErrorAction Stop
    while ((Get-VM -Id $vm.Id).State -ne 'Off') {
        Assert-Budget 'shutdown'
        Start-Sleep -Seconds 2
    }

    $script:Step = 'seal'
    $script:Journal.phase = 'sealing'
    Save-Journal
    $vm = Get-VM -Id $vm.Id
    if (-not (Test-BuilderVm $vm ([pscustomobject]$script:Journal))) { Stop-With 'NATIVE_FAILED' 'seal' }
    Get-VMDvdDrive -VM $vm | Remove-VMDvdDrive
    $vm | Remove-VM -Force -ErrorAction Stop
    if ($null -ne (Find-Vm $vm.Id)) { Stop-With 'NATIVE_FAILED' 'seal' }
    foreach ($file in @($script:Names.AnswerIso, $script:Names.InstallIso)) {
        $copy = Join-Path $attemptDir $file
        $attributes = Get-Attributes $copy
        if ($null -ne $attributes) {
            if (($attributes -band [IO.FileAttributes]::ReadOnly) -ne 0) {
                [IO.File]::SetAttributes($copy, ($attributes -band (-bnot [IO.FileAttributes]::ReadOnly)))
            }
            [IO.File]::Delete($copy)
        }
    }
    Remove-EmptyTree $attemptDir
    try { [IO.Directory]::Delete($attemptDir) } catch [IO.IOException] { $null = $_ }
    if ($null -ne (Get-Attributes $attemptDir)) { Stop-With 'NATIVE_FAILED' 'seal' }
    [IO.File]::SetAttributes($vhd, ([IO.File]::GetAttributes($vhd) -bor [IO.FileAttributes]::ReadOnly))

    $script:Step = 'commit'
    $created = [DateTimeOffset]::UtcNow.ToString('o')
    Save-Record $dir $script:Names.Base $attempt ([ordered]@{
        kind      = 'mcp-vm-base'
        attemptId = $attempt
        created   = $created
        tpm       = $tpm
        account   = $script:Account
        iso       = [ordered]@{ name = [IO.Path]::GetFileName($iso); size = $isoSize }
        disk      = $script:Names.Disk
    })
    [IO.File]::Delete((Join-Path $dir $script:Names.Journal))
}

function Get-OutcomeData([string] $outcome, [string] $attempt) {
    $data = @{ outcome = $outcome }
    if ($attempt) { $data.attemptId = $attempt }
    return $data
}

function Invoke-Preflight($request) {
    Assert-Request $request @('path', 'guestRoot')
    $script:Step = 'path'
    $directory = Assert-DirectoryPath $request.path
    $guestRoot = $request.guestRoot
    try {
        if ($guestRoot -notmatch '^[A-Za-z]:\\' -or $guestRoot.EndsWith('\') -or
            $guestRoot.Length -gt 163 -or [IO.Path]::GetFullPath($guestRoot) -cne $guestRoot) {
            Stop-With 'INVALID_INPUT' 'path'
        }
        $current = $guestRoot
        while (-not [string]::IsNullOrEmpty($current)) {
            $attributes = Get-Attributes $current
            if ($null -ne $attributes -and ($attributes -band [IO.FileAttributes]::Directory) -eq 0) {
                Stop-With 'INVALID_INPUT' 'path'
            }
            $current = [IO.Path]::GetDirectoryName($current)
        }
    } catch { Stop-With 'INVALID_INPUT' 'path' }
    $script:Step = 'environment'
    $reason = Get-HyperVStatus
    $state = @{ state = 'absent'; created = $null; credential = $false }
    if ([IO.Directory]::Exists($directory)) {
        $script:Step = 'inspect'
        $found = Get-BaseState $directory
        $baseState = if ($found.state -eq 'unknown') { 'damaged' } else { $found.state }
        $state = @{ state = $baseState; created = $found.created; credential = $found.credential }
    }
    $guests = @(Get-GuestRecords $guestRoot)
    $script:Response = @{ ok = $true; code = 'OK'; step = 'preflight'; data = @{ available = ($null -eq $reason); reason = $reason; base = $state; guests = $guests } }
}

# The lock file is created only in a directory this module owns or that holds nothing; any other directory stays unmodified.
function Assert-Lockable($found) {
    if ($found.foreign) { Stop-With 'INVALID_INPUT' 'inspect' }
}

function Invoke-Prepare($request) {
    Assert-Request $request @('iso', 'workPath', 'path', 'attemptId', 'budgetSeconds')
    $script:Deadline = [DateTime]::UtcNow.AddSeconds([double]$request.budgetSeconds)
    $script:Step = 'environment'
    $reason = Get-HyperVStatus
    if ($null -ne $reason) { Stop-With 'PREREQUISITE_MISSING' 'environment' @{ reason = $reason } }
    $script:Step = 'path'
    $directory = Assert-DirectoryPath $request.path
    $iso = $null
    $workPath = $null
    if ($null -ne $request.iso) { $iso = Assert-IsoPath $request.iso }
    if ($null -ne $request.workPath) {
        $workPath = Assert-DirectoryPath $request.workPath $true
        if ((Test-Inside $directory $workPath) -or (Test-Inside $workPath $directory)) { Stop-With 'INVALID_INPUT' 'path' }
    }
    $attempt = $request.attemptId
    if ([IO.Directory]::Exists($directory)) {
        $script:Dir = $directory
        $script:Step = 'inspect'
        Assert-Lockable (Get-BaseState $script:Dir)
    } else {
        [void][IO.Directory]::CreateDirectory($directory)
        $null = Assert-DirectoryPath $directory
        $script:Dir = $directory
    }

    $script:Step = 'lock'
    $lock = Open-Lock $script:Dir
    try {
        $script:Step = 'path'
        $null = Assert-DirectoryPath $script:Dir
        $script:Step = 'inspect'
        $found = Get-BaseState $script:Dir
        Assert-Lockable $found
        switch ($found.state) {
            'ready' {
                if ($null -ne (Get-Attributes (Join-Path $script:Dir $script:Names.Journal))) {
                    $script:Step = 'reconcile'
                    $expected = ''
                    try {
                        $journal = Read-Record $script:Dir $script:Names.Journal
                        if ($journal.state -eq 'ok' -and $null -ne $journal.value -and $null -ne $journal.value.PSObject.Properties['attemptId'] -and (Test-Guid $journal.value.attemptId)) { $expected = $journal.value.attemptId }
                        $validJournal = $journal.state -eq 'ok' -and (Test-JournalRecord $journal.value $script:Dir)
                        $outcome = if ($validJournal) { Invoke-Reconcile $script:Dir $expected } else { 'retained' }
                    } catch {
                        Stop-With 'NATIVE_FAILED' 'reconcile' (Get-OutcomeData 'retained' $expected)
                    }
                    if ($outcome -ne 'committed') { Stop-With 'NATIVE_FAILED' 'reconcile' (Get-OutcomeData $outcome $expected) }
                }
                $script:Response = @{ ok = $true; code = 'OK'; step = 'reuse'; data = @{ reused = $true } }
                return
            }
            'damaged' { Stop-With 'BASE_REQUIRED' 'inspect' }
            'incomplete' {
                $script:Step = 'reconcile'
                $expected = ''
                try {
                    $journal = Read-Record $script:Dir $script:Names.Journal
                    if ($journal.state -eq 'ok' -and $null -ne $journal.value -and $null -ne $journal.value.PSObject.Properties['attemptId'] -and (Test-Guid $journal.value.attemptId)) { $expected = $journal.value.attemptId }
                    $validJournal = $journal.state -eq 'ok' -and (Test-JournalRecord $journal.value $script:Dir)
                    if ($validJournal) {
                        $outcome = Invoke-Reconcile $script:Dir $expected
                    } elseif ($journal.state -eq 'absent') {
                        $tempAttempt = Get-TempAttempt $script:Dir
                        if ($null -ne $tempAttempt) { $expected = $tempAttempt }
                        $outcome = if ($null -ne $tempAttempt) { Invoke-Reconcile $script:Dir $tempAttempt } else { 'retained' }
                    } else {
                        $outcome = 'retained'
                    }
                    $found = Get-BaseState $script:Dir
                } catch {
                    Stop-With 'NATIVE_FAILED' 'reconcile' (Get-OutcomeData 'retained' $expected)
                }
                if ($outcome -eq 'committed' -and $found.state -eq 'ready') {
                    $script:Response = @{ ok = $true; code = 'OK'; step = 'reuse'; data = @{ reused = $true } }
                    return
                }
                if ($outcome -ne 'removed' -or $found.state -ne 'absent') { Stop-With 'NATIVE_FAILED' 'reconcile' (Get-OutcomeData $(if ($outcome -eq 'removed') { 'retained' } else { $outcome }) $expected) }
            }
        }

        if ($null -eq $iso) { Stop-With 'INVALID_INPUT' 'iso-required' }
        $script:Step = 'iso'
        if (-not [IO.File]::Exists($iso)) { Stop-With 'INVALID_INPUT' 'iso' }
        $isoSize = (New-Object IO.FileInfo($iso)).Length
        if ($null -eq $workPath) { Stop-With 'INVALID_INPUT' 'work-required' }
        $script:Step = 'work'
        try {
            if ([IO.File]::Exists($workPath)) { Stop-With 'INVALID_INPUT' 'work' }
            if ([IO.Directory]::Exists($workPath)) {
                if ($null -ne (Get-Attributes (Join-Path $workPath ('mcp-vm-base-' + $attempt)))) { Stop-With 'INVALID_INPUT' 'work' }
            } else {
                $ancestor = $workPath
                while (-not [IO.Directory]::Exists($ancestor)) {
                    $parent = [IO.Path]::GetDirectoryName($ancestor)
                    if ([string]::IsNullOrEmpty($parent) -or [IO.File]::Exists($parent)) { Stop-With 'INVALID_INPUT' 'work' }
                    $ancestor = $parent
                }
            }
        } catch {
            Stop-With 'INVALID_INPUT' 'work'
        }

        $script:Step = 'space'
        $volumes = @{}
        foreach ($volume in @(Get-CimInstance -ClassName Win32_Volume -ErrorAction Stop)) {
            $volumes[[string]$volume.DeviceId] = $volume
        }
        $mounts = @(foreach ($mount in @(Get-CimInstance -ClassName Win32_MountPoint -ErrorAction Stop)) {
            $device = [string]$mount.Volume.DeviceID
            if ($volumes.ContainsKey($device) -and ([string]$mount.Directory.Name) -match '^[A-Za-z]:\\') {
                @{ name = [string]$mount.Directory.Name; device = $device; available = [long]$volumes[$device].FreeSpace }
            }
        })
        $baseVolume = Get-VolumeSpace $script:Dir $mounts
        $workVolume = Get-VolumeSpace $workPath $mounts
        $sameVolume = $baseVolume.identity.Equals($workVolume.identity, [StringComparison]::OrdinalIgnoreCase)
        $required = $script:ExtraSpaceBytes
        if ($sameVolume) { $required += $isoSize }
        $available = $baseVolume.available
        if ($available -lt $required) { Stop-With 'PREREQUISITE_MISSING' 'space' @{ requiredBytes = $required; availableBytes = $available } }
        if (-not $sameVolume) {
            $available = $workVolume.available
            if ($available -lt $isoSize) { Stop-With 'PREREQUISITE_MISSING' 'space' @{ requiredBytes = $isoSize; availableBytes = $available } }
        }

        Invoke-Build $iso $attempt $isoSize $workPath
        $script:Response = @{ ok = $true; code = 'OK'; step = 'commit'; data = @{ reused = $false } }
    } finally {
        $lock.Dispose()
    }
}

function Invoke-ReconcileOperation($request) {
    Assert-Request $request @('path', 'attemptId', 'budgetSeconds')
    $script:Deadline = [DateTime]::UtcNow.AddSeconds([double]$request.budgetSeconds)
    $script:Step = 'path'
    $directory = Assert-DirectoryPath $request.path
    if (-not [IO.Directory]::Exists($directory)) {
        $outcome = if (Test-BuilderNameFree $request.attemptId) { 'removed' } else { 'retained' }
        $script:Response = @{ ok = $true; code = 'OK'; step = 'reconcile'; data = @{ outcome = $outcome } }
        return
    }
    $script:Dir = $directory
    $script:Step = 'inspect'
    $found = Get-BaseState $script:Dir
    if ($found.foreign) {
        $script:Response = @{ ok = $true; code = 'OK'; step = 'reconcile'; data = @{ outcome = 'retained' } }
        return
    }
    $script:Step = 'lock'
    $lock = Open-Lock $script:Dir
    try {
        $script:Step = 'reconcile'
        $outcome = Invoke-Reconcile $script:Dir $request.attemptId
        $journalAttempt = ''
        if ($outcome -eq 'retained') {
            $journal = Read-Record $script:Dir $script:Names.Journal
            if ($journal.state -eq 'ok' -and (Test-JournalRecord $journal.value $script:Dir) -and $journal.value.attemptId -cne $request.attemptId) { $journalAttempt = $journal.value.attemptId }
        }
        $script:Response = @{ ok = $true; code = 'OK'; step = 'reconcile'; data = (Get-OutcomeData $outcome $journalAttempt) }
    } finally {
        $lock.Dispose()
    }
}

function Wait-ProbeExit($process, [DateTime] $limit) {
    if ($null -eq $process) { return $true }
    $remaining = $limit - [DateTime]::UtcNow
    if ($remaining -le [TimeSpan]::Zero) { return $false }
    $timeoutMs = [int][Math]::Min([int]::MaxValue, [Math]::Floor($remaining.TotalMilliseconds))
    $exited = $false
    try {
        $exited = $process.WaitForExit($timeoutMs)
    } catch {
        return $false
    }
    if (-not $exited) { return $false }
    return ([DateTime]::UtcNow -le $limit)
}

function Start-GuestWorker([DateTime] $launchLimit, [DateTime] $cleanupLimit) {
    if ([DateTime]::UtcNow -ge $launchLimit) { return @{ Status = 'none'; Process = $null } }
    if ($cleanupLimit -lt $launchLimit) { $cleanupLimit = $launchLimit }
    $worker = @'
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$WarningPreference = 'SilentlyContinue'
$InformationPreference = 'SilentlyContinue'
$VerbosePreference = 'SilentlyContinue'
$deadlineTicks = 0L
$rawDeadline = [Environment]::GetEnvironmentVariable('MCPVM_WORKER_DEADLINE')
if (-not [long]::TryParse($rawDeadline, [ref]$deadlineTicks) -or [DateTime]::UtcNow.Ticks -gt $deadlineTicks) {
    [Console]::Out.WriteLine('expired')
    exit 2
}
Import-Module Hyper-V -ErrorAction Stop
if ([DateTime]::UtcNow.Ticks -gt $deadlineTicks) {
    [Console]::Out.WriteLine('expired')
    exit 2
}
[Console]::Out.WriteLine('ready')
[Console]::Out.Flush()
while ($true) {
    $line = [Console]::In.ReadLine()
    if ($null -eq $line) { break }
    $parts = $line.Split('|')
    try {
        switch ($parts[0]) {
            'state' {
                $vm = Get-VM -Id ([guid]$parts[1]) -ErrorAction Stop
                [Console]::Out.WriteLine('state|' + $vm.State.ToString())
            }
            'uptime' {
                $vm = Get-VM -Id ([guid]$parts[1]) -ErrorAction Stop
                $observed = [DateTime]::UtcNow.ToString('o')
                $ms = ([double]$vm.Uptime.TotalMilliseconds).ToString([Globalization.CultureInfo]::InvariantCulture)
                [Console]::Out.WriteLine('uptime|' + $vm.State.ToString() + '|' + $ms + '|' + $observed)
            }
            'probe' {
                $credential = [Management.Automation.PSSerializer]::Deserialize([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($parts[1])))
                $session = New-PSSession -VMId ([guid]$parts[2]) -Credential $credential -ErrorAction Stop
                Remove-PSSession -Session $session -ErrorAction Stop
                [Console]::Out.WriteLine('probe|ready')
            }
            default {
                [Console]::Out.WriteLine('error')
            }
        }
    } catch {
        if ($parts[0] -eq 'probe') {
            [Console]::Out.WriteLine('probe|failed')
        } else {
            [Console]::Out.WriteLine('error')
        }
    }
    [Console]::Out.Flush()
}
'@
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($worker))
    $start = New-Object System.Diagnostics.ProcessStartInfo
    $start.FileName = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $start.Arguments = '-NoProfile -NonInteractive -EncodedCommand ' + $encoded
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.CreateNoWindow = $true
    $start.EnvironmentVariables['MCPVM_WORKER_DEADLINE'] = $launchLimit.Ticks.ToString([Globalization.CultureInfo]::InvariantCulture)
    if ([DateTime]::UtcNow -ge $launchLimit) { return @{ Status = 'none'; Process = $null } }
    $runspace = $null
    $shell = $null
    $abandoned = $false
    $launched = $false
    try {
        $runspace = [runspacefactory]::CreateRunspace()
        $runspace.Open()
        $shell = [powershell]::Create()
        $shell.Runspace = $runspace
        $null = $shell.AddScript({
            param($info, $launchTicks, $cleanupTicks)
            $ProgressPreference = 'SilentlyContinue'
            $WarningPreference = 'SilentlyContinue'
            try {
                $process = [System.Diagnostics.Process]::Start($info)
            } catch {
                return @{ Status = 'none'; Process = $null }
            }
            if ($null -eq $process) { return @{ Status = 'none'; Process = $null } }
            if ([DateTime]::UtcNow.Ticks -gt $launchTicks) {
                try { if (-not $process.HasExited) { $process.Kill() } } catch { $null = $_ }
                $exited = $false
                try {
                    $remainingMs = [double]($cleanupTicks - [DateTime]::UtcNow.Ticks) / 10000.0
                    if ($remainingMs -gt 0) {
                        $timeoutMs = [int][Math]::Min([int]::MaxValue, [Math]::Floor($remainingMs))
                        $exited = $process.WaitForExit($timeoutMs)
                    } else {
                        $exited = $process.HasExited
                    }
                } catch {
                    $exited = $false
                }
                try { $process.Dispose() } catch { $null = $_ }
                if ($exited) { return @{ Status = 'late'; Process = $null } }
                return @{ Status = 'unconfirmed'; Process = $null }
            }
            return @{ Status = 'started'; Process = $process }
        }).AddArgument($start).AddArgument($launchLimit.Ticks).AddArgument($cleanupLimit.Ticks)
        $async = $shell.BeginInvoke()
        $launched = $true
        $remaining = $cleanupLimit - [DateTime]::UtcNow
        if ($remaining -le [TimeSpan]::Zero) {
            $abandoned = $true
            return @{ Status = 'unconfirmed'; Process = $null }
        }
        $timeoutMs = [int][Math]::Min([int]::MaxValue, [Math]::Floor($remaining.TotalMilliseconds))
        if (-not $async.AsyncWaitHandle.WaitOne($timeoutMs)) {
            $abandoned = $true
            return @{ Status = 'unconfirmed'; Process = $null }
        }
        $output = $null
        try {
            $output = $shell.EndInvoke($async)
        } catch {
            return @{ Status = 'unconfirmed'; Process = $null }
        }
        if ($null -eq $output -or $output.Count -lt 1) { return @{ Status = 'unconfirmed'; Process = $null } }
        $entry = $output[0]
        if ($null -eq $entry) { return @{ Status = 'none'; Process = $null } }
        $status = [string]$entry.Status
        if ($status -ceq 'started') {
            $process = $entry.Process
            if ($process -isnot [System.Diagnostics.Process]) { return @{ Status = 'unconfirmed'; Process = $null } }
            if ([DateTime]::UtcNow -gt $launchLimit) {
                try { if (-not $process.HasExited) { $process.Kill() } } catch { $null = $_ }
                $exited = Wait-ProbeExit $process $cleanupLimit
                try { $process.Dispose() } catch { $null = $_ }
                if ($exited) { return @{ Status = 'late'; Process = $null } }
                return @{ Status = 'unconfirmed'; Process = $null }
            }
            try { $null = $process.StandardError.ReadToEndAsync() } catch { $null = $_ }
            return @{ Status = 'started'; Process = $process }
        }
        if ($status -ceq 'late') { return @{ Status = 'late'; Process = $null } }
        if ($status -ceq 'unconfirmed') { return @{ Status = 'unconfirmed'; Process = $null } }
        return @{ Status = 'none'; Process = $null }
    } catch {
        if ($launched) { return @{ Status = 'unconfirmed'; Process = $null } }
        return @{ Status = 'none'; Process = $null }
    } finally {
        if (-not $abandoned) {
            if ($null -ne $shell) { try { $shell.Dispose() } catch { $null = $_ } }
            if ($null -ne $runspace) { try { $runspace.Dispose() } catch { $null = $_ } }
        }
    }
}

function Start-GuestWorkers {
    $setupLimit = [DateTime]::UtcNow.AddSeconds(30)
    $budgetLimit = $script:Deadline.AddSeconds(-3)
    if ($budgetLimit -lt $setupLimit) { $setupLimit = $budgetLimit }
    $launchLimit = $setupLimit.AddMilliseconds(-500)
    $workers = @{ Probe = $null; State = $null }
    try {
        $probeStart = Start-GuestWorker $launchLimit $setupLimit
        $workers.Probe = $probeStart.Process
        if ($probeStart.Status -ceq 'unconfirmed') { Stop-With 'UNCONFIRMED' 'start' }
        if ($probeStart.Status -cne 'started' -or $null -eq $workers.Probe -or [DateTime]::UtcNow -gt $launchLimit) { Stop-With 'NATIVE_FAILED' 'start' }
        if ((Wait-WorkerLine $workers.Probe $launchLimit).Line -cne 'ready' -or [DateTime]::UtcNow -gt $launchLimit) { Stop-With 'NATIVE_FAILED' 'start' }
        $stateStart = Start-GuestWorker $launchLimit $setupLimit
        $workers.State = $stateStart.Process
        if ($stateStart.Status -ceq 'unconfirmed') { Stop-With 'UNCONFIRMED' 'start' }
        if ($stateStart.Status -cne 'started' -or $null -eq $workers.State -or [DateTime]::UtcNow -gt $launchLimit) { Stop-With 'NATIVE_FAILED' 'start' }
        if ((Wait-WorkerLine $workers.State $launchLimit).Line -cne 'ready' -or [DateTime]::UtcNow -gt $launchLimit) { Stop-With 'NATIVE_FAILED' 'start' }
        return $workers
    } catch {
        $thrown = $_.TargetObject
        $stopped = Stop-GuestWorkers $workers $setupLimit
        if (-not $stopped -or ($thrown -is [hashtable] -and $thrown.ContainsKey('mcpCode') -and $thrown.mcpCode -ceq 'UNCONFIRMED')) {
            Stop-With 'UNCONFIRMED' 'start'
        }
        throw
    }
}

function Wait-WorkerLine($process, [DateTime] $limit) {
    if ($null -eq $process) { return @{ TimedOut = $false; Line = $null } }
    $remaining = $limit - [DateTime]::UtcNow
    if ($remaining -le [TimeSpan]::Zero) { return @{ TimedOut = $true; Line = $null } }
    $task = $null
    try {
        $task = $process.StandardOutput.ReadLineAsync()
    } catch {
        return @{ TimedOut = $false; Line = $null }
    }
    $timeoutMs = [int][Math]::Min([int]::MaxValue, [Math]::Floor($remaining.TotalMilliseconds))
    $done = $false
    $faulted = $false
    try {
        $done = $task.Wait($timeoutMs)
    } catch {
        $faulted = $true
    }
    if ($faulted) { return @{ TimedOut = $false; Line = $null } }
    if (-not $done) { return @{ TimedOut = $true; Line = $null } }
    if ([DateTime]::UtcNow -gt $limit) { return @{ TimedOut = $true; Line = $null } }
    try {
        return @{ TimedOut = $false; Line = $task.Result }
    } catch {
        return @{ TimedOut = $false; Line = $null }
    }
}

function Stop-GuestWorkers($workers, [DateTime] $limit) {
    if ($null -eq $workers) { return $true }
    $list = @()
    if ($null -ne $workers.Probe) { $list += $workers.Probe }
    if ($null -ne $workers.State) { $list += $workers.State }
    foreach ($process in $list) {
        try { if (-not $process.HasExited) { $process.Kill() } } catch { $null = $_ }
    }
    $all = $true
    foreach ($process in $list) {
        if (-not (Wait-ProbeExit $process $limit)) { $all = $false }
        try { $process.Dispose() } catch { $null = $_ }
    }
    return $all
}

function Get-GuestVmStartTime($stateWorker, $vm) {
    $limit = [DateTime]::UtcNow.AddSeconds(2)
    $budgetLimit = $script:Deadline.AddSeconds(-3)
    if ($budgetLimit -lt $limit) { $limit = $budgetLimit }
    if ([DateTime]::UtcNow -gt $limit) { Stop-With 'NATIVE_FAILED' 'start' }
    try {
        $null = $stateWorker.StandardInput.WriteLineAsync('uptime|' + ([guid]$vm.Id).ToString('D'))
    } catch {
        Stop-With 'NATIVE_FAILED' 'start'
    }
    $line = (Wait-WorkerLine $stateWorker $limit).Line
    if ($null -eq $line) { Stop-With 'NATIVE_FAILED' 'start' }
    $parts = $line.Split('|')
    if ($parts.Length -ne 4 -or $parts[0] -cne 'uptime') { Stop-With 'NATIVE_FAILED' 'start' }
    if ($parts[1] -cne 'Running') { return @{ Running = $false; Started = $null } }
    $ms = 0.0
    if (-not [double]::TryParse($parts[2], [Globalization.NumberStyles]::Float, [Globalization.CultureInfo]::InvariantCulture, [ref]$ms) -or $ms -le 0) {
        Stop-With 'NATIVE_FAILED' 'start'
    }
    $observed = [DateTime]::MinValue
    try {
        $observed = [DateTime]::Parse($parts[3], [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind).ToUniversalTime()
    } catch {
        Stop-With 'NATIVE_FAILED' 'start'
    }
    if ($observed -gt $limit) { Stop-With 'NATIVE_FAILED' 'start' }
    return @{ Running = $true; Started = $observed - [TimeSpan]::FromMilliseconds($ms) }
}

function Get-ProbeVmState($vm, [DateTime] $waitLimit, [DateTime] $hardLimit, $stateWorker) {
    if ([DateTime]::UtcNow -gt $waitLimit) { Stop-With 'NATIVE_FAILED' 'probe' }
    try {
        $null = $stateWorker.StandardInput.WriteLineAsync('state|' + ([guid]$vm.Id).ToString('D'))
    } catch {
        Stop-With 'NATIVE_FAILED' 'probe'
    }
    $line = (Wait-WorkerLine $stateWorker $waitLimit).Line
    if ($null -eq $line) { Stop-With 'NATIVE_FAILED' 'probe' }
    if ([DateTime]::UtcNow -gt $hardLimit) { Stop-With 'NATIVE_FAILED' 'probe' }
    if (-not $line.StartsWith('state|', [StringComparison]::Ordinal)) { Stop-With 'NATIVE_FAILED' 'probe' }
    if ($line.Substring(6) -cne 'Running') { Stop-With 'NATIVE_FAILED' 'probe' }
}

function Invoke-GuestProbeAttempt($vm, [string] $credentialText, [DateTime] $attemptLimit, $probeWorker) {
    $reserve = [TimeSpan]::FromMilliseconds(500)
    $executionLimit = $attemptLimit - $reserve
    if ([DateTime]::UtcNow -ge $executionLimit) { return 'timeout' }
    $line = 'probe|' + $credentialText + '|' + ([guid]$vm.Id).ToString('D')
    try {
        $null = $probeWorker.StandardInput.WriteLineAsync($line)
    } catch {
        $null = $_
        if ($probeWorker.HasExited) { return 'unconfirmed' }
        try { $probeWorker.Kill() } catch { $null = $_ }
        if (Wait-ProbeExit $probeWorker $attemptLimit) { return 'timeout' }
        return 'unconfirmed'
    }
    $read = Wait-WorkerLine $probeWorker $executionLimit
    if ($null -ne $read.Line) {
        if ($read.Line -ceq 'probe|ready') { return 'ready' }
        if ($read.Line -ceq 'probe|failed') { return 'failed' }
        return 'unconfirmed'
    }
    if (-not $read.TimedOut) { return 'unconfirmed' }
    if ($probeWorker.HasExited) { return 'unconfirmed' }
    try { $probeWorker.Kill() } catch { $null = $_ }
    if (Wait-ProbeExit $probeWorker $attemptLimit) { return 'timeout' }
    return 'unconfirmed'
}

function Resolve-GuestProbeDeadline([DateTime] $started, [double] $startupTimeoutMs) {
    $startupLimit = $started.AddMilliseconds($startupTimeoutMs)
    $operationLimit = $script:Deadline.AddSeconds(-3)
    if ($operationLimit -lt $startupLimit) { return @{ Limit = $operationLimit; Cutoff = $true } }
    return @{ Limit = $startupLimit; Cutoff = $false }
}

function Invoke-GuestProbePhase($vm, [string] $base, [DateTime] $started, [double] $startupTimeoutMs, $workers) {
    $script:Step = 'probe'
    $probe = Resolve-GuestProbeDeadline $started $startupTimeoutMs
    $state = $null
    $stopped = $false
    try {
        $credential = Import-Clixml -LiteralPath (Join-Path $base $script:Names.Credential) -ErrorAction Stop
        if ($credential -isnot [pscredential] -or $credential.UserName -cne $script:Account) {
            Stop-With 'NATIVE_FAILED' 'probe'
        }
        $script:Secret = $credential.Password
        $state = Wait-GuestReady $vm $credential $startupTimeoutMs $probe $workers
    } finally {
        $stopped = Stop-GuestWorkers $workers $probe.Limit
    }
    if (-not $stopped) { Stop-With 'NATIVE_FAILED' 'probe' }
    return $state
}

function Wait-GuestReady($vm, $credential, [double] $startupTimeoutMs, $probe, $workers) {
    $limit = $probe.Limit
    $cutoff = $probe.Cutoff
    $credentialText = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes([Management.Automation.PSSerializer]::Serialize($credential, 2)))
    $shutdownReserve = [TimeSpan]::FromMilliseconds(300)
    $stateReserve = [TimeSpan]::FromMilliseconds(550)
    $terminationReserve = [TimeSpan]::FromMilliseconds(500)
    $stateWaitReserve = [TimeSpan]::FromMilliseconds(120)
    $stateHardReserve = [TimeSpan]::FromMilliseconds(60)
    $decisionLimit = $limit - $shutdownReserve
    if ([DateTime]::UtcNow -gt $decisionLimit) { Stop-With 'NATIVE_FAILED' 'probe' }
    $attemptLimit = $decisionLimit - $stateReserve
    $executeDeadline = $attemptLimit - $terminationReserve
    while ([DateTime]::UtcNow -lt $executeDeadline) {
        $result = Invoke-GuestProbeAttempt $vm $credentialText $attemptLimit $workers.Probe
        if ($result -eq 'unconfirmed') { Stop-With 'NATIVE_FAILED' 'probe' }
        if ($result -eq 'ready') {
            if ([DateTime]::UtcNow -le $limit) { return 'ready' }
            break
        }
        if ($result -eq 'timeout') { break }
        if ([DateTime]::UtcNow -ge $executeDeadline) { break }
        Get-ProbeVmState $vm ($attemptLimit - [TimeSpan]::FromMilliseconds(100)) $attemptLimit $workers.State
        $remaining = $executeDeadline - [DateTime]::UtcNow
        if ($remaining -le [TimeSpan]::Zero) { break }
        $delay = [int][Math]::Min(5000, [Math]::Max(1, [Math]::Floor($remaining.TotalMilliseconds)))
        Start-Sleep -Milliseconds $delay
    }
    $wait = $attemptLimit - [DateTime]::UtcNow
    if ($wait -gt [TimeSpan]::Zero) {
        $waitMs = [int][Math]::Min([int]::MaxValue, [Math]::Ceiling($wait.TotalMilliseconds))
        Start-Sleep -Milliseconds $waitMs
    }
    Get-ProbeVmState $vm ($decisionLimit - $stateWaitReserve) ($decisionLimit - $stateHardReserve) $workers.State
    if ($cutoff) { Stop-With 'NATIVE_FAILED' 'probe' }
    return 'unknown'
}

function Invoke-CreateGuest($request) {
    Assert-GuestRequest $request @('id', 'directory', 'base', 'startupTimeoutMs', 'budgetSeconds')
    $script:Deadline = [DateTime]::UtcNow.AddSeconds([double]$request.budgetSeconds)
    $id = $request.id
    $name = 'mcp-vm-' + $id

    $script:Step = 'environment'
    $reason = Get-HyperVStatus
    if ($null -ne $reason) { Stop-With 'PREREQUISITE_MISSING' 'environment' @{ reason = $reason } }

    $script:Step = 'base'
    try { $base = Assert-DirectoryPath $request.base } catch { Stop-With 'INVALID_INPUT' 'base' }
    if ((Get-BaseState $base).state -cne 'ready' -or -not (Test-Credential $base)) {
        Stop-With 'BASE_REQUIRED' 'base'
    }

    $script:Step = 'directory'
    $directory = Assert-GuestDirectory $request.directory $id
    if ((Test-Inside $base $directory) -or (Test-Inside $directory $base) -or
        $null -ne (Get-Attributes $directory)) {
        Stop-With 'INVALID_INPUT' 'directory'
    }
    $root = [IO.Path]::GetDirectoryName($directory)

    $script:Step = 'lock'
    [void][IO.Directory]::CreateDirectory($root)
    $lock = Open-GuestLock $root $id
    try {
        $script:Step = 'record'
        if ($null -ne (Get-Attributes $directory)) { Stop-With 'INVALID_INPUT' 'directory' }
        [void][IO.Directory]::CreateDirectory($directory)
        $parent = Join-Path $base $script:Names.Disk
        $disk = Join-Path $directory 'disk.vhdx'
        $record = [ordered]@{
            kind    = 'mcp-vm-guest'
            id      = $id
            state   = 'pending'
            created = [DateTimeOffset]::UtcNow.ToString('o')
            name    = $name
            parent  = $parent
            disk    = 'disk.vhdx'
        }
        Save-Record $directory 'guest.json' $id $record

        $script:Step = 'disk'
        if ($null -ne (Get-Attributes $disk)) { Stop-With 'NATIVE_FAILED' 'disk' }
        $null = New-VHD -Differencing -ParentPath $parent -Path $disk -ErrorAction Stop

        $script:Step = 'vm'
        $null = New-VM -Name $name -Generation 2 -MemoryStartupBytes 4GB -VHDPath $disk -Path $directory -ErrorAction Stop
        $found = @(Get-VM -ErrorAction Stop | Where-Object { $_.Name -ceq $name })
        if ($found.Count -ne 1) { Stop-With 'NATIVE_FAILED' 'vm' }
        $vm = $found[0]

        $script:Step = 'configure'
        Get-VMNetworkAdapter -VM $vm | Remove-VMNetworkAdapter -ErrorAction Stop
        Set-VMProcessor -VM $vm -Count 2 -ErrorAction Stop
        Set-VMMemory -VM $vm -DynamicMemoryEnabled $false -ErrorAction Stop
        Set-VM -VM $vm -AutomaticCheckpointsEnabled $false -CheckpointType Disabled -ErrorAction Stop
        Set-VMFirmware -VM $vm -EnableSecureBoot On -SecureBootTemplate MicrosoftWindows -ErrorAction Stop

        $script:Step = 'start'
        $workers = Start-GuestWorkers
        try {
            Start-VM -VM $vm -ErrorAction Stop
            $observedStart = Get-GuestVmStartTime $workers.State $vm
            if (-not $observedStart.Running) {
                $script:Step = 'commit'
                $record.state = 'created'
                Save-Record $directory 'guest.json' $id $record
                $script:Step = 'probe'
                Stop-With 'NATIVE_FAILED' 'probe'
            }
            $started = $observedStart.Started

            $script:Step = 'commit'
            $record.state = 'created'
            Save-Record $directory 'guest.json' $id $record

            $phaseWorkers = $workers
            $workers = $null
            $state = Invoke-GuestProbePhase $vm $base $started ([double]$request.startupTimeoutMs) $phaseWorkers
            $script:Response = @{ ok = $true; code = 'OK'; step = 'probe'; data = @{ state = $state } }
        } finally {
            if ($null -ne $workers -and -not (Stop-GuestWorkers $workers ($script:Deadline.AddSeconds(-3)))) { Stop-With 'UNCONFIRMED' 'start' }
        }
    } finally {
        $lock.Dispose()
    }
}

function Assert-GuestEnvironment {
    $script:Step = 'environment'
    $reason = Get-HyperVStatus
    if ($null -ne $reason) { Stop-With 'PREREQUISITE_MISSING' 'environment' @{ reason = $reason } }
}

function Get-ExistingGuestDirectory($request) {
    $script:Step = 'directory'
    $directory = Assert-GuestDirectory $request.directory $request.id
    $attributes = Get-Attributes $directory
    if ($null -eq $attributes -or ($attributes -band [IO.FileAttributes]::Directory) -eq 0) {
        Stop-With 'NOT_OWNED' 'record'
    }
    return $directory
}

function Get-OwnedGuestRecord([string] $directory, [string] $id, [bool] $createdOnly) {
    $script:Step = 'record'
    $record = Read-Record $directory 'guest.json'
    if ($record.state -cne 'ok' -or -not (Test-GuestRecord $record.value $directory $id) -or
        ($createdOnly -and $record.value.state -cne 'created')) {
        Stop-With 'NOT_OWNED' 'record'
    }
    return $record.value
}

function Get-GuestVms([string] $id) {
    $name = 'mcp-vm-' + $id
    return @(Get-VM -ErrorAction Stop | Where-Object { $_.Name -ceq $name })
}

function Get-OwnedGuestVm([string] $id) {
    $script:Step = 'vm'
    $found = @(Get-GuestVms $id)
    if ($found.Count -ne 1) { Stop-With 'NOT_OWNED' 'vm' }
    return $found[0]
}

function Invoke-StartGuest($request) {
    Assert-GuestRequest $request @('id', 'directory', 'startupTimeoutMs', 'budgetSeconds')
    $script:Deadline = [DateTime]::UtcNow.AddSeconds([double]$request.budgetSeconds)
    Assert-GuestEnvironment
    $directory = Get-ExistingGuestDirectory $request
    $script:Step = 'lock'
    $lock = Open-GuestLock ([IO.Path]::GetDirectoryName($directory)) $request.id
    try {
        $record = Get-OwnedGuestRecord $directory $request.id $true
        $script:Step = 'base'
        $base = [IO.Path]::GetDirectoryName($record.parent)
        if (-not [IO.File]::Exists($record.parent) -or -not (Test-Credential $base)) {
            Stop-With 'BASE_REQUIRED' 'base'
        }
        $vm = Get-OwnedGuestVm $request.id
        $script:Step = 'start'
        if ($vm.State -ne 'Off' -and $vm.State -ne 'Running') {
            Stop-With 'NATIVE_FAILED' 'start'
        }
        $workers = Start-GuestWorkers
        try {
            if ($vm.State -eq 'Off') {
                Start-VM -VM $vm -ErrorAction Stop
                $observedStart = Get-GuestVmStartTime $workers.State $vm
                if (-not $observedStart.Running) { Stop-With 'NATIVE_FAILED' 'probe' }
                $started = $observedStart.Started
            } else {
                $started = [DateTime]::UtcNow
            }
            $phaseWorkers = $workers
            $workers = $null
            $state = Invoke-GuestProbePhase $vm $base $started ([double]$request.startupTimeoutMs) $phaseWorkers
            $script:Response = @{ ok = $true; code = 'OK'; step = 'probe'; data = @{ state = $state } }
        } finally {
            if ($null -ne $workers -and -not (Stop-GuestWorkers $workers ($script:Deadline.AddSeconds(-3)))) { Stop-With 'UNCONFIRMED' 'start' }
        }
    } finally {
        $lock.Dispose()
    }
}

function Invoke-StopGuest($request) {
    Assert-GuestRequest $request @('id', 'directory', 'budgetSeconds')
    $script:Deadline = [DateTime]::UtcNow.AddSeconds([double]$request.budgetSeconds)
    Assert-GuestEnvironment
    $directory = Get-ExistingGuestDirectory $request
    $script:Step = 'lock'
    $lock = Open-GuestLock ([IO.Path]::GetDirectoryName($directory)) $request.id
    try {
        $null = Get-OwnedGuestRecord $directory $request.id $true
        $vm = Get-OwnedGuestVm $request.id
        $script:Step = 'stop'
        if ($vm.State -ne 'Off') {
            $deadline = $script:Deadline.AddSeconds(-3)
            $gracefulLimit = [DateTime]::UtcNow.AddSeconds(60)
            if ($deadline -lt $gracefulLimit) { $gracefulLimit = $deadline }
            $gracefulFailed = $false
            try { $stopJob = Stop-VM -VM $vm -AsJob -ErrorAction Stop } catch { $gracefulFailed = $true }
            $off = $false
            if (-not $gracefulFailed) {
                while ([DateTime]::UtcNow -lt $gracefulLimit) {
                    if ((Get-VM -Id $vm.Id -ErrorAction Stop).State -eq 'Off') { $off = $true; break }
                    if ($stopJob.State -eq 'Failed' -or $stopJob.State -eq 'Stopped') { break }
                    Start-Sleep -Seconds 1
                }
            }
            if (-not $off) {
                if ([DateTime]::UtcNow -ge $deadline) { Stop-With 'NATIVE_FAILED' 'stop' }
                if ((Get-VM -Id $vm.Id -ErrorAction Stop).State -eq 'Off') {
                    $off = $true
                } else {
                    $forceJob = Stop-VM -VM $vm -TurnOff -Force -AsJob -ErrorAction Stop
                    while ([DateTime]::UtcNow -lt $deadline) {
                        if ((Get-VM -Id $vm.Id -ErrorAction Stop).State -eq 'Off') { $off = $true; break }
                        if ($forceJob.State -eq 'Failed' -or $forceJob.State -eq 'Stopped') { break }
                        Start-Sleep -Seconds 1
                    }
                }
            }
            if (-not $off) { Stop-With 'NATIVE_FAILED' 'stop' }
        }
        $script:Response = @{ ok = $true; code = 'OK'; step = 'stop'; data = @{} }
    } finally {
        $lock.Dispose()
    }
}

function Invoke-GuestStatus($request) {
    Assert-GuestRequest $request @('id', 'directory')
    Assert-GuestEnvironment
    $directory = Get-ExistingGuestDirectory $request
    $record = Get-OwnedGuestRecord $directory $request.id $false
    $script:Step = 'vm'
    $found = @(Get-GuestVms $request.id)
    if ($found.Count -gt 1) { Stop-With 'NOT_OWNED' 'vm' }
    $script:Step = 'status'
    $state = 'absent'
    $heartbeat = $false
    if ($found.Count -eq 1) {
        $vm = $found[0]
        $nativeState = ([string]$vm.State).ToLowerInvariant()
        $state = if (@('running', 'off', 'paused', 'saved', 'starting', 'stopping', 'reset') -ccontains $nativeState) {
            $nativeState
        } else {
            'other'
        }
        if ($state -ceq 'running') {
            try {
                $service = @(Get-VMIntegrationService -VM $vm -Name 'Heartbeat' -ErrorAction Stop)
                $heartbeat = $service.Count -eq 1 -and $service[0].PrimaryStatusDescription -ceq 'OK'
            } catch { $heartbeat = $false }
        }
    }
    $script:Response = @{
        ok = $true; code = 'OK'; step = 'status'
        data = @{ record = $record.state; state = $state; created = $record.created; heartbeat = $heartbeat }
    }
}

function Invoke-ConnectGuest($request) {
    Assert-GuestRequest $request @('id', 'directory')
    Assert-GuestEnvironment
    $directory = Get-ExistingGuestDirectory $request
    $script:Step = 'lock'
    $lock = Open-GuestLock ([IO.Path]::GetDirectoryName($directory)) $request.id
    try {
        $null = Get-OwnedGuestRecord $directory $request.id $true
        $vm = Get-OwnedGuestVm $request.id
        $script:Step = 'console'
        Start-Process -FilePath (Join-Path $env:SystemRoot 'System32\vmconnect.exe') -ArgumentList @('localhost', '-G', $vm.Id.ToString()) -ErrorAction Stop
        $script:Response = @{ ok = $true; code = 'OK'; step = 'console'; data = @{ console = 'launched' } }
    } finally {
        $lock.Dispose()
    }
}

function Test-GuestEntries([string] $directory, [string] $id) {
    $files = @('guest.json', (Get-TempName 'guest.json' $id), 'disk.vhdx')
    $folder = 'mcp-vm-' + $id
    foreach ($entry in [IO.Directory]::GetFileSystemEntries($directory)) {
        $name = [IO.Path]::GetFileName($entry)
        $attributes = Get-Attributes $entry
        if ($null -eq $attributes) { return $false }
        $isDirectory = ($attributes -band [IO.FileAttributes]::Directory) -ne 0
        if ($name -ceq $folder) {
            if (-not $isDirectory) { return $false }
        } elseif ($files -ccontains $name) {
            if ($isDirectory) { return $false }
        } else {
            return $false
        }
    }
    return $true
}

function Stop-GuestForCleanup($vm, [string] $name) {
    $deadline = $script:Deadline.AddSeconds(-3)
    $limit = [DateTime]::UtcNow.AddSeconds(60)
    $forceLimit = $deadline.AddSeconds(-5)
    if ($forceLimit -lt $limit) { $limit = $forceLimit }
    $failed = $false
    try { $job = Stop-VM -VM $vm -AsJob -ErrorAction Stop } catch { $failed = $true }
    if (-not $failed) {
        while ([DateTime]::UtcNow -lt $limit) {
            $current = Get-VM -Id $vm.Id -ErrorAction Stop
            if ($current.Name -cne $name) { return $false }
            if ($current.State -eq 'Off') { return $true }
            if ($job.State -eq 'Failed' -or $job.State -eq 'Stopped') { break }
            Start-Sleep -Seconds 1
        }
    }
    if ([DateTime]::UtcNow -ge $deadline) { return $false }
    $current = Get-VM -Id $vm.Id -ErrorAction Stop
    if ($current.Name -cne $name) { return $false }
    if ($current.State -eq 'Off') { return $true }
    $job = Stop-VM -VM $current -TurnOff -Force -AsJob -ErrorAction Stop
    while ([DateTime]::UtcNow -lt $deadline) {
        $current = Get-VM -Id $vm.Id -ErrorAction Stop
        if ($current.Name -cne $name) { return $false }
        if ($current.State -eq 'Off') { return $true }
        if ($job.State -eq 'Failed' -or $job.State -eq 'Stopped') { return $false }
        Start-Sleep -Seconds 1
    }
    return $false
}

function Invoke-GuestCleanup([string] $directory, [string] $id) {
    try {
        $script:Step = 'inspect'
        if (-not (Test-GuestEntries $directory $id)) { return 'retained' }

        $script:Step = 'vm'
        $name = 'mcp-vm-' + $id
        $found = @(Get-GuestVms $id)
        if ($found.Count -gt 1) { return 'retained' }
        if ($found.Count -eq 1) {
            $vm = $found[0]
            if ($vm.State -ne 'Off') {
                $script:Step = 'stop'
                if (-not (Stop-GuestForCleanup $vm $name)) { return 'retained' }
            }
            $script:Step = 'vm'
            $current = Find-Vm ([guid]$vm.Id)
            if ($null -ne $current) {
                if ($current.Name -cne $name -or $current.State -ne 'Off') { return 'retained' }
                $current | Remove-VM -Force -ErrorAction Stop
                if ($null -ne (Find-Vm ([guid]$vm.Id))) { return 'retained' }
            }
        }

        $script:Step = 'files'
        $disk = Join-Path $directory 'disk.vhdx'
        $attributes = Get-Attributes $disk
        if ($null -ne $attributes) {
            if (($attributes -band [IO.FileAttributes]::ReadOnly) -ne 0) {
                [IO.File]::SetAttributes($disk, ($attributes -band (-bnot [IO.FileAttributes]::ReadOnly)))
            }
            [IO.File]::Delete($disk)
        }
        [IO.File]::Delete((Join-Path $directory (Get-TempName 'guest.json' $id)))
        if (-not (Remove-BuilderDirectory (Join-Path $directory $name))) { return 'retained' }
        $remaining = @([IO.Directory]::GetFileSystemEntries($directory))
        if ($remaining.Count -ne 1 -or [IO.Path]::GetFileName($remaining[0]) -cne 'guest.json') {
            return 'retained'
        }
        [IO.File]::Delete((Join-Path $directory 'guest.json'))
        [IO.Directory]::Delete($directory)
        if ($null -ne (Get-Attributes $directory)) { return 'retained' }
        return 'removed'
    } catch {
        return 'retained'
    }
}

function Invoke-DestroyGuest($request) {
    Assert-GuestRequest $request @('id', 'directory', 'budgetSeconds')
    $script:Deadline = [DateTime]::UtcNow.AddSeconds([double]$request.budgetSeconds)
    Assert-GuestEnvironment
    $directory = Get-ExistingGuestDirectory $request
    $script:Step = 'lock'
    $lock = Open-GuestLock ([IO.Path]::GetDirectoryName($directory)) $request.id
    try {
        $null = Get-OwnedGuestRecord $directory $request.id $false
        $outcome = Invoke-GuestCleanup $directory $request.id
        if ($outcome -cne 'removed') { Stop-With 'NATIVE_FAILED' $script:Step @{ outcome = 'retained' } }
        $script:Response = @{ ok = $true; code = 'OK'; step = 'removed'; data = @{} }
    } finally {
        $lock.Dispose()
    }
}

function Invoke-ReconcileGuest($request) {
    Assert-GuestRequest $request @('id', 'directory', 'budgetSeconds')
    $script:Deadline = [DateTime]::UtcNow.AddSeconds([double]$request.budgetSeconds)
    $script:Step = 'directory'
    $directory = Assert-GuestDirectory $request.directory $request.id
    $outcome = 'retained'
    try { $attributes = Get-Attributes $directory } catch {
        $script:Response = @{ ok = $true; code = 'OK'; step = 'reconcile'; data = @{ outcome = $outcome } }
        return
    }
    if ($null -eq $attributes) {
        try {
            if (@(Get-GuestVms $request.id).Count -eq 0) { $outcome = 'removed' }
        } catch { $null = $_ }
        $script:Response = @{ ok = $true; code = 'OK'; step = 'reconcile'; data = @{ outcome = $outcome } }
        return
    }
    if (($attributes -band [IO.FileAttributes]::Directory) -eq 0) {
        $script:Response = @{ ok = $true; code = 'OK'; step = 'reconcile'; data = @{ outcome = $outcome } }
        return
    }
    $script:Step = 'lock'
    try {
        $lock = Open-GuestLock ([IO.Path]::GetDirectoryName($directory)) $request.id
    } catch {
        $thrown = $_.TargetObject
        if ($thrown -is [hashtable] -and $thrown.ContainsKey('mcpCode') -and $thrown.mcpCode -ceq 'BUSY') { throw }
        $script:Response = @{ ok = $true; code = 'OK'; step = 'reconcile'; data = @{ outcome = $outcome } }
        return
    }
    try {
        $script:Step = 'reconcile'
        try {
            $record = Read-Record $directory 'guest.json'
            if ($record.state -ceq 'ok' -and (Test-GuestRecord $record.value $directory $request.id)) {
                if ($record.value.state -ceq 'created') {
                    if (Test-GuestEntries $directory $request.id) { $outcome = 'committed' }
                } else {
                    $outcome = Invoke-GuestCleanup $directory $request.id
                }
            } elseif ($record.state -ceq 'absent') {
                $tempName = Get-TempName 'guest.json' $request.id
                $entries = @([IO.Directory]::GetFileSystemEntries($directory))
                $allowed = $true
                foreach ($entry in $entries) {
                    $entryAttributes = Get-Attributes $entry
                    if ([IO.Path]::GetFileName($entry) -cne $tempName -or $null -eq $entryAttributes -or
                        ($entryAttributes -band [IO.FileAttributes]::Directory) -ne 0) {
                        $allowed = $false
                        break
                    }
                }
                if ($allowed -and @(Get-GuestVms $request.id).Count -eq 0) {
                    [IO.File]::Delete((Join-Path $directory $tempName))
                    [IO.Directory]::Delete($directory)
                    if ($null -eq (Get-Attributes $directory)) { $outcome = 'removed' }
                }
            }
        } catch { $outcome = 'retained' }
        $script:Response = @{ ok = $true; code = 'OK'; step = 'reconcile'; data = @{ outcome = $outcome } }
    } finally {
        try { $lock.Dispose() } catch {
            $script:Response = @{ ok = $true; code = 'OK'; step = 'reconcile'; data = @{ outcome = 'retained' } }
        }
    }
}

function Invoke-Main {
    try {
        $request = Read-Request
        switch ($Operation) {
            'preflight' { Invoke-Preflight $request }
            'prepare' { Invoke-Prepare $request }
            'reconcile' { Invoke-ReconcileOperation $request }
            'create' { Invoke-CreateGuest $request }
            'start' { Invoke-StartGuest $request }
            'stop' { Invoke-StopGuest $request }
            'status' { Invoke-GuestStatus $request }
            'connect' { Invoke-ConnectGuest $request }
            'destroy' { Invoke-DestroyGuest $request }
            'reconcile-guest' { Invoke-ReconcileGuest $request }
        }
    } catch {
        $thrown = $_.TargetObject
        if ($thrown -is [hashtable] -and $thrown.ContainsKey('mcpCode')) {
            $script:Response = @{ ok = $false; code = $thrown.mcpCode; step = $thrown.mcpStep; data = $thrown.mcpData }
        } else {
            $script:Response = @{ ok = $false; code = 'NATIVE_FAILED'; step = $script:Step; data = @{} }
        }
    }
}

$null = Invoke-Main
if ($null -eq $script:Response) { $script:Response = @{ ok = $false; code = 'NATIVE_FAILED'; step = $script:Step; data = @{} } }
$line = ConvertTo-Json -InputObject $script:Response -Depth 6 -Compress
if ($script:Secret) { $line = [McpVmNative]::Redact($line, $script:Secret) }
[Console]::Out.WriteLine($line)
exit 0
