namespace Mcp.Vm

open System
open System.ComponentModel
open System.IO
open System.Runtime.InteropServices
open System.Text
open Microsoft.Win32.SafeHandles

[<Struct; StructLayout(LayoutKind.Sequential)>]
type internal ByHandleFileInformation =
    val mutable FileAttributes: uint32
    val mutable CreationTimeLow: uint32
    val mutable CreationTimeHigh: uint32
    val mutable LastAccessTimeLow: uint32
    val mutable LastAccessTimeHigh: uint32
    val mutable LastWriteTimeLow: uint32
    val mutable LastWriteTimeHigh: uint32
    val mutable VolumeSerialNumber: uint32
    val mutable FileSizeHigh: uint32
    val mutable FileSizeLow: uint32
    val mutable NumberOfLinks: uint32
    val mutable FileIndexHigh: uint32
    val mutable FileIndexLow: uint32

module private Native =
    [<DllImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, CharSet = CharSet.Unicode)>]
    extern SafeFileHandle CreateFile(string fileName, uint32 access, uint32 share, nativeint security, uint32 disposition, uint32 flags, nativeint template)

    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool GetFileInformationByHandle(SafeFileHandle handle, ByHandleFileInformation& information)

    [<DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true, CharSet = CharSet.Unicode)>]
    extern uint32 GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint32 length, uint32 flags)

/// Decides containment of an input file on the handle that is actually read.
module Containment =
    let marker = ".mcp-vm-protected"

    let localRoot =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mcp.Vm")

    let private genericRead = 0x80000000u
    let private readAttributes = 0x80u
    let private shareAll = 7u
    let private shareRead = 1u
    let private openExisting = 3u
    let private openReparsePoint = 0x00200000u
    let private backupSemantics = 0x02000000u
    let private reparseAttribute = 0x400u

    let private open' (path: string) access share flags =
        let handle = Native.CreateFile(path, access, share, 0n, openExisting, flags, 0n)
        if handle.IsInvalid then
            let code = Marshal.GetLastWin32Error()
            handle.Dispose()
            raise (IOException(Win32Exception(code).Message))
        handle

    let private displayPath (path: string) =
        if path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) then @"\\" + path.Substring 8
        elif path.StartsWith(@"\\?\", StringComparison.Ordinal) then path.Substring 4
        else path

    let private finalPath (handle: SafeFileHandle) =
        let query size =
            let builder = StringBuilder(size: int)
            let length = int (Native.GetFinalPathNameByHandle(handle, builder, uint32 size, 0u))
            if length = 0 then None, 0 else Some builder, length
        match query 1024 with
        | Some builder, length when length < 1024 -> Some(displayPath (builder.ToString()))
        | _, length when length >= 1024 ->
            match query (length + 1) with
            | Some builder, again when again <= length -> Some(displayPath (builder.ToString()))
            | _ -> None
        | _ -> None

    let private canonicalDirectory (path: string) =
        try
            use handle = open' path readAttributes shareAll backupSemantics
            finalPath handle
        with :? IOException -> None

    let rec private canonicalExisting (path: string) =
        if Directory.Exists path then
            canonicalDirectory path
        else
            match Path.GetDirectoryName path with
            | null -> None
            | parent -> canonicalExisting parent |> Option.map (fun resolved -> Path.Combine(resolved, Path.GetFileName path))

    let private isInside (root: string) (path: string) =
        let trimmed = Path.TrimEndingDirectorySeparator root
        path.Equals(trimmed, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(trimmed + @"\", StringComparison.OrdinalIgnoreCase)

    let isoInsidePath iso path =
        try
            use handle = open' iso readAttributes shareAll 0u
            match finalPath handle, canonicalExisting path with
            | Some canonicalIso, Some canonicalPath -> Some(isInside canonicalPath canonicalIso)
            | _ -> None
        with
        | :? IOException
        | :? UnauthorizedAccessException -> None

    /// Ok true when an ancestor directory holds the marker; Error when absence cannot be established.
    let private protectedAncestor (canonical: string) =
        let rec walk (directory: string) =
            if isNull directory then
                Ok false
            else
                let present =
                    try
                        File.GetAttributes(Path.Combine(directory, marker)) |> ignore
                        Ok true
                    with
                    | :? FileNotFoundException
                    | :? DirectoryNotFoundException -> Ok false
                    | :? IOException
                    | :? UnauthorizedAccessException
                    | :? ArgumentException
                    | :? NotSupportedException -> Error()
                match present with
                | Ok false -> walk (Path.GetDirectoryName directory)
                | other -> other
        walk (Path.GetDirectoryName canonical)

    let private rejected (source: string) reason = Error(InvalidInput $"input is not eligible ({reason}): {source}")

    /// Opens the source for reading and rejects it before any byte is read when the opened object is a reparse point,
    /// has a link count other than 1, lies inside the producer store, sits below a protected directory, or cannot be classified.
    let openForStaging (source: string) : Result<FileStream, VmError> =
        let handle = open' source genericRead shareRead openReparsePoint
        let mutable information = ByHandleFileInformation()
        let reject reason =
            handle.Dispose()
            rejected source reason
        if not (Native.GetFileInformationByHandle(handle, &information)) then
            reject "file facts unavailable"
        elif information.FileAttributes &&& reparseAttribute <> 0u then
            reject "reparse point"
        elif information.NumberOfLinks <> 1u then
            reject "link count is not 1"
        else
            match finalPath handle, canonicalExisting localRoot with
            | None, _
            | _, None -> reject "canonical path unavailable"
            | Some canonical, Some store ->
                if isInside store canonical then
                    reject "inside the producer store"
                else
                    match protectedAncestor canonical with
                    | Error() -> reject "protection marker unreadable"
                    | Ok true -> reject "inside a protected directory"
                    | Ok false -> Ok(new FileStream(handle, FileAccess.Read, 65536, false))
