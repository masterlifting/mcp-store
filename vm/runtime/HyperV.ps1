param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('preflight', 'prepare', 'reconcile')]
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
    Marker  = '.mcp-vm-protected'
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
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security;
using System.Text;
using Microsoft.Win32.SafeHandles;

public sealed class McpVmFacts
{
    public uint Attributes;
    public uint Links;
    public string Identity;
    public string Path;
    public long Length;
}

public static class McpVmNative
{
    public const string PasswordToken = "@@MCP-VM-PASSWORD@@";

    [StructLayout(LayoutKind.Sequential)]
    struct ByHandleInfo
    {
        public uint Attributes;
        public uint CreateLow;
        public uint CreateHigh;
        public uint AccessLow;
        public uint AccessHigh;
        public uint WriteLow;
        public uint WriteHigh;
        public uint Serial;
        public uint SizeHigh;
        public uint SizeLow;
        public uint Links;
        public uint IndexHigh;
        public uint IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleInfo info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, IntPtr info, uint size);

    const uint Delete = 0x00010000;
    const uint ReadAttributes = 0x80;
    const uint WriteAttributes = 0x100;
    const uint OpenReparsePoint = 0x00200000;
    const uint BackupSemantics = 0x02000000;
    const uint ReparseAttribute = 0x400;
    const uint DirectoryAttribute = 0x10;
    const uint ReadOnlyAttribute = 0x1;
    const uint NormalAttribute = 0x80;

    static SafeFileHandle Open(string path, uint access, uint flags)
    {
        SafeFileHandle handle = CreateFileW(path, access, 7u, IntPtr.Zero, 3u, flags, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int code = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException(new Win32Exception(code).Message);
        }
        return handle;
    }

    static string FinalPath(SafeFileHandle handle)
    {
        StringBuilder builder = new StringBuilder(1024);
        uint length = GetFinalPathNameByHandleW(handle, builder, 1024u, 0u);
        if (length >= 1024u)
        {
            builder = new StringBuilder((int)length + 1);
            length = GetFinalPathNameByHandleW(handle, builder, length + 1, 0u);
        }
        if (length == 0u)
        {
            throw new IOException("final path unavailable");
        }
        string text = builder.ToString();
        if (text.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) { return @"\\" + text.Substring(8); }
        if (text.StartsWith(@"\\?\", StringComparison.Ordinal)) { return text.Substring(4); }
        return text;
    }

    static McpVmFacts Facts(SafeFileHandle handle)
    {
        ByHandleInfo info;
        if (!GetFileInformationByHandle(handle, out info))
        {
            throw new IOException("file facts unavailable");
        }
        McpVmFacts facts = new McpVmFacts();
        facts.Attributes = info.Attributes;
        facts.Links = info.Links;
        ulong index = ((ulong)info.IndexHigh << 32) | info.IndexLow;
        facts.Identity = info.Serial.ToString("x8") + ":" + index.ToString("x16");
        facts.Length = (long)(((ulong)info.SizeHigh << 32) | info.SizeLow);
        facts.Path = FinalPath(handle);
        return facts;
    }

    static bool Direct(McpVmFacts facts, string directory, string name)
    {
        return (facts.Attributes & (ReparseAttribute | DirectoryAttribute)) == 0
            && facts.Links == 1
            && string.Equals(facts.Path, System.IO.Path.Combine(directory, name), StringComparison.OrdinalIgnoreCase);
    }

    public static string CanonicalDirectory(string path)
    {
        using (SafeFileHandle handle = Open(path, ReadAttributes, BackupSemantics))
        {
            return FinalPath(handle);
        }
    }

    public static string CanonicalFile(string path)
    {
        using (SafeFileHandle handle = Open(path, ReadAttributes, 0u))
        {
            return FinalPath(handle);
        }
    }

    public static long Length(string path)
    {
        using (SafeFileHandle handle = Open(path, ReadAttributes, 0u))
        {
            return Facts(handle).Length;
        }
    }

    // Identity of a regular, single-link file directly inside the canonical directory; null otherwise.
    public static string Inspect(string directory, string name)
    {
        try
        {
            using (SafeFileHandle handle = Open(System.IO.Path.Combine(directory, name), ReadAttributes, OpenReparsePoint))
            {
                McpVmFacts facts = Facts(handle);
                return Direct(facts, directory, name) ? facts.Identity : null;
            }
        }
        catch (IOException)
        {
            return null;
        }
    }

    public static string CreateNew(string directory, string name)
    {
        string path = System.IO.Path.Combine(directory, name);
        using (FileStream stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            McpVmFacts facts = Facts(stream.SafeFileHandle);
            if (!Direct(facts, directory, name))
            {
                throw new IOException("created file is not a regular file inside the directory");
            }
            return facts.Identity;
        }
    }

    // Copies into a file that CreateNew made earlier; the open handle must still carry the journalled identity.
    public static void CopyInto(string source, string directory, string name, string identity)
    {
        using (FileStream input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1048576, FileOptions.SequentialScan))
        using (FileStream output = new FileStream(System.IO.Path.Combine(directory, name), FileMode.Open, FileAccess.Write, FileShare.None, 1048576))
        {
            McpVmFacts facts = Facts(output.SafeFileHandle);
            if (!Direct(facts, directory, name) || !string.Equals(facts.Identity, identity, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("target file is not the journalled regular file inside the directory");
            }
            input.CopyTo(output, 1048576);
            output.Flush(true);
        }
    }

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

    public static void WriteImage(object imageStream, string directory, string name)
    {
        IStream source = (IStream)imageStream;
        byte[] buffer = new byte[65536];
        IntPtr read = Marshal.AllocHGlobal(4);
        try
        {
            using (FileStream output = new FileStream(System.IO.Path.Combine(directory, name), FileMode.Open, FileAccess.Write, FileShare.None))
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

    // The temp name carries the attempt id so reconciliation can recognise its own leftovers.
    public static void WriteRecord(string directory, string name, string attempt, string text)
    {
        string target = System.IO.Path.Combine(directory, name);
        string temp = target + "." + attempt + ".tmp";
        byte[] bytes = new UTF8Encoding(false).GetBytes(text);
        using (FileStream stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(true);
        }
        if (File.Exists(target))
        {
            File.Replace(temp, target, null);
        }
        else
        {
            File.Move(temp, target);
        }
    }

    public static string ReadRecord(string directory, string name)
    {
        if (Inspect(directory, name) == null)
        {
            return null;
        }
        return File.ReadAllText(System.IO.Path.Combine(directory, name), new UTF8Encoding(false, true));
    }

    static void SetAttributes(SafeFileHandle handle, uint attributes)
    {
        IntPtr info = Marshal.AllocHGlobal(40);
        try
        {
            for (int offset = 0; offset < 32; offset += 8) { Marshal.WriteInt64(info, offset, 0L); }
            Marshal.WriteInt32(info, 32, (int)attributes);
            Marshal.WriteInt32(info, 36, 0);
            if (!SetFileInformationByHandle(handle, 0, info, 40u))
            {
                throw new IOException(new Win32Exception(Marshal.GetLastWin32Error()).Message);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(info);
        }
    }

    // gone: no entry; deleted: removed through the verified handle; retained: anything unproven. A null or empty identity skips the
    // identity comparison (PowerShell passes $null to a string parameter as the empty string).
    public static string DeleteMatching(string directory, string name, string identity)
    {
        string path = System.IO.Path.Combine(directory, name);
        try
        {
            File.GetAttributes(path);
        }
        catch (FileNotFoundException) { return "gone"; }
        catch (DirectoryNotFoundException) { return "gone"; }
        try
        {
            using (SafeFileHandle handle = Open(path, Delete | ReadAttributes | WriteAttributes, OpenReparsePoint))
            {
                McpVmFacts facts = Facts(handle);
                if (!Direct(facts, directory, name)) { return "retained"; }
                if (!string.IsNullOrEmpty(identity) && !string.Equals(facts.Identity, identity, StringComparison.OrdinalIgnoreCase)) { return "retained"; }
                if ((facts.Attributes & ReadOnlyAttribute) != 0)
                {
                    uint cleared = facts.Attributes & ~ReadOnlyAttribute;
                    SetAttributes(handle, cleared == 0 ? NormalAttribute : cleared);
                }
                IntPtr disposition = Marshal.AllocHGlobal(1);
                try
                {
                    Marshal.WriteByte(disposition, 1);
                    if (!SetFileInformationByHandle(handle, 4, disposition, 1u)) { return "retained"; }
                }
                finally
                {
                    Marshal.FreeHGlobal(disposition);
                }
            }
        }
        catch (IOException) { return "retained"; }
        try
        {
            File.GetAttributes(path);
            return "retained";
        }
        catch (FileNotFoundException) { return "deleted"; }
        catch (DirectoryNotFoundException) { return "deleted"; }
    }

    public static bool SetReadOnlyMatching(string directory, string name, string identity, bool readOnly)
    {
        try
        {
            using (SafeFileHandle handle = Open(System.IO.Path.Combine(directory, name), ReadAttributes | WriteAttributes, OpenReparsePoint))
            {
                McpVmFacts facts = Facts(handle);
                if (!Direct(facts, directory, name) || !string.Equals(facts.Identity, identity, StringComparison.OrdinalIgnoreCase)) { return false; }
                uint attributes = readOnly ? (facts.Attributes | ReadOnlyAttribute) : (facts.Attributes & ~ReadOnlyAttribute);
                SetAttributes(handle, attributes == 0 ? NormalAttribute : attributes);
                return true;
            }
        }
        catch (IOException)
        {
            return false;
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
        } elseif ($value -isnot [string] -or $value.Length -eq 0 -or $value.Length -gt 400) {
            Stop-With 'INVALID_INPUT' 'request'
        }
    }
}

function Test-Inside([string] $root, [string] $path) {
    $trimmed = $root.TrimEnd('\')
    return $path.Equals($trimmed, [StringComparison]::OrdinalIgnoreCase) -or
        $path.StartsWith($trimmed + '\', [StringComparison]::OrdinalIgnoreCase)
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

function Assert-DirectoryPath($value) {
    $full = $null
    try { $full = [IO.Path]::GetFullPath($value) } catch { Stop-With 'INVALID_INPUT' 'path' }
    if ($value -notmatch '^[A-Za-z]:\\' -or $full -cne $value -or $value.EndsWith('\') -or $value.Length -gt 160) {
        Stop-With 'INVALID_INPUT' 'path'
    }
    $current = $value
    while (-not [string]::IsNullOrEmpty($current)) {
        $attributes = Get-Attributes $current
        if ($null -ne $attributes) {
            if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { Stop-With 'INVALID_INPUT' 'path' }
            if (($attributes -band [IO.FileAttributes]::Directory) -eq 0) { Stop-With 'INVALID_INPUT' 'path' }
        }
        $current = [IO.Path]::GetDirectoryName($current)
    }
    return $value
}

function Assert-IsoPath($value) {
    $full = $null
    try { $full = [IO.Path]::GetFullPath($value) } catch { Stop-With 'INVALID_INPUT' 'iso' }
    if ($value -notmatch '^[A-Za-z]:\\' -or $full -cne $value -or -not $value.EndsWith('.iso', [StringComparison]::OrdinalIgnoreCase)) {
        Stop-With 'INVALID_INPUT' 'iso'
    }
    $attributes = Get-Attributes $value
    if ($null -eq $attributes -or ($attributes -band [IO.FileAttributes]::Directory) -ne 0) { Stop-With 'INVALID_INPUT' 'iso' }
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
    $text = $null
    try { $text = [McpVmNative]::ReadRecord($directory, $name) } catch { return @{ state = 'invalid'; value = $null } }
    if ($null -eq $text) {
        if ($null -ne (Get-Attributes (Join-Path $directory $name))) { return @{ state = 'invalid'; value = $null } }
        return @{ state = 'absent'; value = $null }
    }
    try { return @{ state = 'ok'; value = (ConvertFrom-Json -InputObject $text) } } catch { return @{ state = 'invalid'; value = $null } }
}

function Save-Record([string] $directory, [string] $name, [string] $attempt, $object) {
    [McpVmNative]::WriteRecord($directory, $name, $attempt, (ConvertTo-Json -InputObject $object -Depth 6 -Compress))
}

function Get-TempName([string] $name, [string] $attempt) { return $name + '.' + $attempt + '.tmp' }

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

function Test-Credential([string] $directory) {
    if ($null -eq [McpVmNative]::Inspect($directory, $script:Names.Credential)) { return $false }
    try {
        $credential = Import-Clixml -LiteralPath (Join-Path $directory $script:Names.Credential)
        return ($credential -is [pscredential]) -and $credential.UserName -ceq $script:Account
    } catch {
        return $false
    }
}

function Get-BaseState([string] $directory) {
    $result = @{ state = 'absent'; created = $null; credential = $false; foreign = $false; marked = $false }
    if (-not [IO.Directory]::Exists($directory)) { return $result }
    $names = @([IO.Directory]::GetFileSystemEntries($directory) | ForEach-Object { [IO.Path]::GetFileName($_) })
    $owned = @($script:Names.Marker, $script:Names.Lock, $script:Names.Journal, $script:Names.Base, $script:Names.Disk, $script:Names.Credential, $script:Names.InstallIso, $script:Names.AnswerIso)
    $result.marked = $names -ccontains $script:Names.Marker
    $content = @($names | Where-Object { $_ -ne $script:Names.Marker -and $_ -ne $script:Names.Lock })
    if ($content.Count -eq 0) { return $result }
    $result.state = 'damaged'
    if (-not $result.marked) {
        $unknown = @($names | Where-Object { $owned -cnotcontains $_ -and $_ -cnotmatch $script:TempPattern })
        $result.foreign = $unknown.Count -gt 0
        return $result
    }
    $result.credential = Test-Credential $directory
    $base = Read-Record $directory $script:Names.Base
    if ($base.state -eq 'ok') {
        $disk = Join-Path $directory $script:Names.Disk
        $diskAttributes = $null
        if ($null -ne [McpVmNative]::Inspect($directory, $script:Names.Disk)) { $diskAttributes = Get-Attributes $disk }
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

function Open-Lock([string] $directory, [bool] $existingOnly = $false) {
    $path = Join-Path $directory $script:Names.Lock
    try {
        $mode = if ($existingOnly) { [IO.FileMode]::Open } else { [IO.FileMode]::OpenOrCreate }
        $stream = New-Object IO.FileStream($path, $mode, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    } catch [IO.IOException] {
        # New-Object wraps the constructor failure; the Win32 code is on the inner IOException.
        $failure = if ($null -ne $_.Exception.InnerException) { $_.Exception.InnerException } else { $_.Exception }
        $code = $failure.HResult -band 0xFFFF
        if ($code -eq 32 -or $code -eq 33) { Stop-With 'BUSY' 'lock' }
        Stop-With 'NATIVE_FAILED' 'lock'
    }
    if ($null -eq [McpVmNative]::Inspect($directory, $script:Names.Lock)) {
        $stream.Dispose()
        Stop-With 'NATIVE_FAILED' 'lock'
    }
    return $stream
}

function Assert-Marker([string] $directory) {
    $marker = Join-Path $directory $script:Names.Marker
    if ($null -ne [McpVmNative]::Inspect($directory, $script:Names.Marker)) { return }
    if ($null -ne (Get-Attributes $marker)) { Stop-With 'NATIVE_FAILED' 'protect' }
    [void][McpVmNative]::CreateNew($directory, $script:Names.Marker)
}

function Remove-EmptyTree([string] $path) {
    foreach ($entry in @([IO.Directory]::GetDirectories($path))) {
        $attributes = Get-Attributes $entry
        if ($null -eq $attributes -or ($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { continue }
        Remove-EmptyTree $entry
        try { [IO.Directory]::Delete($entry) } catch [IO.IOException] { $null = $_ }
    }
}

# Removes only empty Hyper-V folders under the builder's own configuration directory; true when that directory is gone.
function Remove-BuilderDirectory([string] $directory, [string] $attempt) {
    $root = Join-Path $directory ('mcp-vm-base-' + $attempt)
    $attributes = Get-Attributes $root
    if ($null -eq $attributes) { return $true }
    if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or ($attributes -band [IO.FileAttributes]::Directory) -eq 0) { return $false }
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

function Test-JournalledFile([string] $directory, $journal, [string] $name, $path) {
    $identity = $journal.files.$name
    if ($null -eq $identity -or [string]::IsNullOrEmpty($path)) { return $false }
    $canonical = [McpVmNative]::CanonicalFile($path)
    if (-not $canonical.Equals((Join-Path $directory $name), [StringComparison]::OrdinalIgnoreCase)) { return $false }
    return [McpVmNative]::Inspect($directory, $name) -ceq $identity
}

# Proof of ownership: exact name, exact configuration directory, exactly the journalled disk (or no disk in phase started, where New-VM may stop before it attaches one), and DVDs only for the journalled ISOs in the phases that attach them. Any failure to establish a fact is a mismatch.
function Test-BuilderVm($vm, [string] $directory, $journal) {
    try {
        if ($vm.Name -cne $journal.builderName) { return $false }
        $configuration = [McpVmNative]::CanonicalDirectory($vm.Path)
        if (-not $configuration.Equals((Join-Path $directory $journal.builderName), [StringComparison]::OrdinalIgnoreCase)) { return $false }
        $disks = @(Get-VMHardDiskDrive -VM $vm)
        $diskless = $disks.Count -eq 0 -and $journal.phase -ceq 'started'
        if (-not $diskless -and ($disks.Count -ne 1 -or -not (Test-JournalledFile $directory $journal $script:Names.Disk $disks[0].Path))) { return $false }
        $drives = @(Get-VMDvdDrive -VM $vm)
        if ($drives.Count -gt 2) { return $false }
        if ($drives.Count -gt 0 -and $journal.phase -cne 'attached' -and $journal.phase -cne 'sealing') { return $false }
        $seen = @()
        foreach ($drive in $drives) {
            $name = @($script:Names.InstallIso, $script:Names.AnswerIso) | Where-Object { $seen -cnotcontains $_ -and (Test-JournalledFile $directory $journal $_ $drive.Path) } | Select-Object -First 1
            if ($null -eq $name) { return $false }
            $seen += $name
        }
        return $true
    } catch {
        return $false
    }
}

# Returns the validated builder VM, 'none' when it is confirmed absent, or 'doubt' when ownership or absence is not proven.
function Resolve-BuilderVm([string] $directory, $journal) {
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
        if (-not (Test-BuilderVm $vm $directory $journal)) { return 'doubt' }
        return $vm
    } catch {
        return 'doubt'
    }
}

function Remove-BuilderVm([string] $directory, $journal) {
    $vm = Resolve-BuilderVm $directory $journal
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
    $vm = Resolve-BuilderVm $directory $journal
    if ($vm -is [string]) { return $vm -ceq 'none' }
    Remove-VM -VM $vm -Force -ErrorAction Stop
    try { return $null -eq (Find-Vm $id) } catch { return $false }
}
function Test-JournalRecord($value) {
    if (-not (Test-Shape $value @('kind', 'attemptId', 'phase', 'builderName', 'vmId', 'tpm', 'iso', 'files'))) { return $false }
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
    $files = @($script:Names.InstallIso, $script:Names.AnswerIso, $script:Names.Disk, $script:Names.Credential)
    if (-not (Test-Shape $value.files $files)) { return $false }
    foreach ($name in $files) {
        $identity = $value.files.$name
        if ($null -ne $identity -and ($identity -isnot [string] -or $identity -cnotmatch '^[0-9a-f]{8}:[0-9a-f]{16}\z')) { return $false }
    }
    return $true
}

# Outcomes: committed, removed, retained. The caller holds the directory lock. Only entries of the expected attempt are deleted.
function Invoke-Reconcile([string] $directory, [string] $expectedAttempt) {
    $base = Read-Record $directory $script:Names.Base
    $journal = Read-Record $directory $script:Names.Journal
    if ($base.state -eq 'invalid' -or $journal.state -eq 'invalid') { return 'retained' }
    if ($journal.state -eq 'ok' -and -not (Test-JournalRecord $journal.value)) { return 'retained' }
    if ($base.state -eq 'ok') {
        if (-not (Test-BaseRecord $base.value) -or $base.value.attemptId -cne $expectedAttempt -or (Get-BaseState $directory).state -cne 'ready') { return 'retained' }
        if ($journal.state -eq 'ok') {
            if ($journal.value.attemptId -cne $expectedAttempt) { return 'retained' }
            if ([McpVmNative]::DeleteMatching($directory, $script:Names.Journal, $null) -eq 'retained') { return 'retained' }
        }
        return 'committed'
    }
    if ($journal.state -ne 'ok') {
        # Without a journal only the marker, the lock and this attempt's own temp files may remain.
        $allowed = @($script:Names.Marker, $script:Names.Lock, (Get-TempName $script:Names.Journal $expectedAttempt), (Get-TempName $script:Names.Base $expectedAttempt))
        $names = @([IO.Directory]::GetFileSystemEntries($directory) | ForEach-Object { [IO.Path]::GetFileName($_) })
        if (@($names | Where-Object { $allowed -cnotcontains $_ }).Count -gt 0) { return 'retained' }
        if (-not (Test-BuilderNameFree $expectedAttempt)) { return 'retained' }
    }
    $clean = $true
    if ($journal.state -eq 'ok') {
        $record = $journal.value
        if ($record.attemptId -cne $expectedAttempt) { return 'retained' }
        # A retained builder VM keeps every file it may use.
        if (-not (Remove-BuilderVm $directory $record)) { return 'retained' }
        $order = @($script:Names.AnswerIso, $script:Names.Credential, $script:Names.InstallIso, $script:Names.Disk)
        foreach ($name in $order) {
            Assert-Budget $script:Step
            $identity = $record.files.$name
            if ($null -eq $identity) {
                if ($null -ne (Get-Attributes (Join-Path $directory $name))) { $clean = $false }
            } elseif ([McpVmNative]::DeleteMatching($directory, $name, $identity) -eq 'retained') {
                $clean = $false
            }
        }
        if ($clean -and -not (Remove-BuilderDirectory $directory $record.attemptId)) { $clean = $false }
    }
    foreach ($name in @($script:Names.Journal, $script:Names.Base)) {
        if ([McpVmNative]::DeleteMatching($directory, (Get-TempName $name $expectedAttempt), $null) -eq 'retained') { $clean = $false }
    }
    if (-not $clean) { return 'retained' }
    if ($journal.state -eq 'ok' -and [McpVmNative]::DeleteMatching($directory, $script:Names.Journal, $null) -eq 'retained') { return 'retained' }
    return 'removed'
}

function Save-Journal { Save-Record $script:Dir $script:Names.Journal $script:Journal.attemptId $script:Journal }

function Set-JournalFile([string] $name, [string] $identity) {
    $script:Journal.files[$name] = $identity
    Save-Journal
}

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
        [McpVmNative]::WriteImage($result.ImageStream, $directory, $name)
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

function Invoke-Build([string] $iso, [string] $attempt, [long] $isoSize) {
    $dir = $script:Dir
    $name = 'mcp-vm-base-' + $attempt
    $script:Step = 'journal'
    $script:Journal = [ordered]@{
        kind        = 'mcp-vm-prepare'
        attemptId   = $attempt
        phase       = 'started'
        builderName = $name
        vmId        = $null
        tpm         = $null
        iso         = [ordered]@{ name = [IO.Path]::GetFileName($iso); size = $isoSize }
        files       = [ordered]@{
            'install.iso'    = $null
            'answer.iso'     = $null
            'base.vhdx'      = $null
            'credential.xml' = $null
        }
    }
    Save-Journal

    Assert-Budget 'copy-iso'
    $script:Step = 'copy-iso'
    $installIdentity = [McpVmNative]::CreateNew($dir, $script:Names.InstallIso)
    Set-JournalFile $script:Names.InstallIso $installIdentity
    [McpVmNative]::CopyInto($iso, $dir, $script:Names.InstallIso, $installIdentity)

    $script:Step = 'builder'
    $vhd = Join-Path $dir $script:Names.Disk
    if ($null -ne (Get-Attributes $vhd)) { Stop-With 'NATIVE_FAILED' 'builder' }
    $null = New-VHD -Path $vhd -SizeBytes 64GB -Dynamic -ErrorAction Stop
    $diskIdentity = [McpVmNative]::Inspect($dir, $script:Names.Disk)
    if ($null -eq $diskIdentity) { Stop-With 'NATIVE_FAILED' 'builder' }
    Set-JournalFile $script:Names.Disk $diskIdentity
    $vm = New-VM -Name $name -Generation 2 -MemoryStartupBytes 4GB -VHDPath $vhd -Path $dir -ErrorAction Stop
    $script:Journal.vmId = $vm.Id.ToString()
    $script:Journal.phase = 'builder'
    Save-Journal
    $vm = Get-VM -Id $vm.Id -ErrorAction Stop
    if (-not (Test-BuilderVm $vm $dir ([pscustomobject]$script:Journal))) { Stop-With 'NATIVE_FAILED' 'builder' }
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

    Assert-Budget 'answer'
    $script:Step = 'answer'
    $password = New-Password
    $script:Secret = $password
    Set-JournalFile $script:Names.Credential ([McpVmNative]::CreateNew($dir, $script:Names.Credential))
    $credential = New-Object pscredential($script:Account, $password)
    $credential | Export-Clixml -LiteralPath (Join-Path $dir $script:Names.Credential)
    Set-JournalFile $script:Names.AnswerIso ([McpVmNative]::CreateNew($dir, $script:Names.AnswerIso))
    Write-AnswerIso (New-AnswerXml (-not $tpm)) $password $dir $script:Names.AnswerIso
    $script:Journal.phase = 'secret'
    Save-Journal

    $script:Step = 'boot'
    $script:Journal.phase = 'attached'
    Save-Journal
    $existingBootOrder = @((Get-VMFirmware -VM $vm).BootOrder)
    $installDrive = Add-VMDvdDrive -VM $vm -Path (Join-Path $dir $script:Names.InstallIso) -Passthru
    $answerDrive = Add-VMDvdDrive -VM $vm -Path (Join-Path $dir $script:Names.AnswerIso) -Passthru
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
    if (-not (Test-BuilderVm $vm $dir ([pscustomobject]$script:Journal))) { Stop-With 'NATIVE_FAILED' 'seal' }
    Get-VMDvdDrive -VM $vm | Remove-VMDvdDrive
    foreach ($file in @($script:Names.AnswerIso, $script:Names.InstallIso)) {
        $outcome = [McpVmNative]::DeleteMatching($dir, $file, $script:Journal.files[$file])
        if ($outcome -eq 'retained') { Stop-With 'NATIVE_FAILED' 'seal' }
    }
    if (-not (Remove-BuilderVm $dir ([pscustomobject]$script:Journal))) { Stop-With 'NATIVE_FAILED' 'seal' }
    if (-not (Remove-BuilderDirectory $dir $attempt)) { Stop-With 'NATIVE_FAILED' 'seal' }
    if (-not [McpVmNative]::SetReadOnlyMatching($dir, $script:Names.Disk, $script:Journal.files[$script:Names.Disk], $true)) { Stop-With 'NATIVE_FAILED' 'seal' }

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
    if ([McpVmNative]::DeleteMatching($dir, $script:Names.Journal, $null) -eq 'retained') { Stop-With 'NATIVE_FAILED' 'commit' }
}

function Get-OutcomeData([string] $outcome, [string] $attempt) {
    $data = @{ outcome = $outcome }
    if ($attempt) { $data.attemptId = $attempt }
    return $data
}

function Invoke-Preflight($request) {
    Assert-Request $request @('path')
    $script:Step = 'environment'
    $directory = Assert-DirectoryPath $request.path
    $reason = Get-HyperVStatus
    $state = @{ state = 'absent'; created = $null; credential = $false }
    if ([IO.Directory]::Exists($directory)) {
        $script:Step = 'inspect'
        $canonical = [McpVmNative]::CanonicalDirectory($directory)
        $found = Get-BaseState $canonical
        $state = @{ state = $found.state; created = $found.created; credential = $found.credential }
    }
    $script:Response = @{ ok = $true; code = 'OK'; step = 'preflight'; data = @{ available = ($null -eq $reason); reason = $reason; base = $state } }
}

# The lock file is created only in a directory this module owns or that holds nothing; any other directory stays unmodified.
function Assert-Lockable($found) {
    if ($found.marked -or $found.state -eq 'absent') { return }
    if ($found.foreign) { Stop-With 'INVALID_INPUT' 'inspect' }
    Stop-With 'BASE_REQUIRED' 'inspect'
}

function Invoke-Prepare($request) {
    Assert-Request $request @('iso', 'path', 'attemptId', 'budgetSeconds')
    $script:Deadline = [DateTime]::UtcNow.AddSeconds([double]$request.budgetSeconds)
    $script:Step = 'environment'
    $reason = Get-HyperVStatus
    if ($null -ne $reason) { Stop-With 'PREREQUISITE_MISSING' 'environment' @{ reason = $reason } }
    $script:Step = 'path'
    $directory = Assert-DirectoryPath $request.path
    $iso = Assert-IsoPath $request.iso
    $attempt = $request.attemptId
    if ([IO.Directory]::Exists($directory)) {
        $script:Dir = [McpVmNative]::CanonicalDirectory($directory)
        if (-not $script:Dir.Equals($directory, [StringComparison]::OrdinalIgnoreCase)) { Stop-With 'INVALID_INPUT' 'path' }
        $script:Step = 'inspect'
        Assert-Lockable (Get-BaseState $script:Dir)
    } else {
        [void][IO.Directory]::CreateDirectory($directory)
        $null = Assert-DirectoryPath $directory
        $script:Dir = [McpVmNative]::CanonicalDirectory($directory)
        if (-not $script:Dir.Equals($directory, [StringComparison]::OrdinalIgnoreCase)) { Stop-With 'INVALID_INPUT' 'path' }
    }

    $script:Step = 'lock'
    $lock = Open-Lock $script:Dir
    try {
        $script:Step = 'path'
        $null = Assert-DirectoryPath $script:Dir
        $script:Step = 'iso'
        $isoAttributes = Get-Attributes $iso
        if ($null -eq $isoAttributes -or ($isoAttributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { Stop-With 'INVALID_INPUT' 'iso' }
        if (Test-Inside $script:Dir ([McpVmNative]::CanonicalFile($iso))) { Stop-With 'INVALID_INPUT' 'iso' }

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
                        $validJournal = $journal.state -eq 'ok' -and (Test-JournalRecord $journal.value)
                        $outcome = if ($validJournal) { Invoke-Reconcile $script:Dir $expected } else { 'retained' }
                    } catch {
                        Stop-With 'NATIVE_FAILED' 'reconcile' (Get-OutcomeData 'retained' $expected)
                    }
                    if ($outcome -ne 'committed') { Stop-With 'NATIVE_FAILED' 'reconcile' (Get-OutcomeData $outcome $expected) }
                }
                $script:Response = @{ ok = $true; code = 'OK'; step = 'reuse'; data = @{ reused = $true } }
                return
            }
            'damaged' {
                if ($found.foreign) { Stop-With 'INVALID_INPUT' 'inspect' }
                Stop-With 'BASE_REQUIRED' 'inspect'
            }
            'incomplete' {
                $script:Step = 'reconcile'
                $expected = ''
                try {
                    $journal = Read-Record $script:Dir $script:Names.Journal
                    if ($journal.state -eq 'ok' -and $null -ne $journal.value -and $null -ne $journal.value.PSObject.Properties['attemptId'] -and (Test-Guid $journal.value.attemptId)) { $expected = $journal.value.attemptId }
                    $validJournal = $journal.state -eq 'ok' -and (Test-JournalRecord $journal.value)
                    $outcome = if ($validJournal) { Invoke-Reconcile $script:Dir $expected } else { 'retained' }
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

        $script:Step = 'space'
        $isoSize = [McpVmNative]::Length($iso)
        $required = $isoSize + $script:ExtraSpaceBytes
        $available = (New-Object IO.DriveInfo([IO.Path]::GetPathRoot($script:Dir))).AvailableFreeSpace
        if ($available -lt $required) { Stop-With 'PREREQUISITE_MISSING' 'space' @{ requiredBytes = $required; availableBytes = $available } }

        $script:Step = 'protect'
        Assert-Marker $script:Dir

        Invoke-Build $iso $attempt $isoSize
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
    $script:Dir = [McpVmNative]::CanonicalDirectory($directory)
    $script:Step = 'inspect'
    $found = Get-BaseState $script:Dir
    if (-not $found.marked) {
        $lock = $null
        try {
            if ($null -ne (Get-Attributes (Join-Path $script:Dir $script:Names.Lock))) {
                $script:Step = 'lock'
                $lock = Open-Lock $script:Dir $true
                $found = Get-BaseState $script:Dir
            }
            $outcome = if (-not $found.marked -and $found.state -eq 'absent' -and (Test-BuilderNameFree $request.attemptId)) { 'removed' } else { 'retained' }
            $script:Response = @{ ok = $true; code = 'OK'; step = 'reconcile'; data = @{ outcome = $outcome } }
        } finally {
            if ($null -ne $lock) { $lock.Dispose() }
        }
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
            if ($journal.state -eq 'ok' -and (Test-JournalRecord $journal.value) -and $journal.value.attemptId -cne $request.attemptId) { $journalAttempt = $journal.value.attemptId }
        }
        $script:Response = @{ ok = $true; code = 'OK'; step = 'reconcile'; data = (Get-OutcomeData $outcome $journalAttempt) }
    } finally {
        $lock.Dispose()
    }
}
function Invoke-Main {
    try {
        $request = Read-Request
        switch ($Operation) {
            'preflight' { Invoke-Preflight $request }
            'prepare' { Invoke-Prepare $request }
            'reconcile' { Invoke-ReconcileOperation $request }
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
