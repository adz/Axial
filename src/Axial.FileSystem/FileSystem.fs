// This file is the live IFileSystem implementation and the merged streaming/append-log operations: its entire
// purpose is to be the explicit, mockable boundary around System.IO.File/Directory, so ambient filesystem access
// here is intentional.
namespace Axial.FileSystem

open System
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Axial

/// <summary>Describes a meaningful file-system failure.</summary>
[<RequireQualifiedAccess>]
type FileSystemError =
    /// <summary>A file was not found.</summary>
    | FileNotFound of path: string

    /// <summary>A directory was not found.</summary>
    | DirectoryNotFound of path: string

    /// <summary>The requested path already exists.</summary>
    | AlreadyExists of path: string

    /// <summary>The caller is not authorized to access the requested path.</summary>
    | Unauthorized of path: string option * message: string

    /// <summary>The requested path was invalid.</summary>
    | InvalidPath of path: string option * message: string

    /// <summary>The requested path was too long for the platform.</summary>
    | PathTooLong of path: string option * message: string

    /// <summary>The operation failed with a general I/O error.</summary>
    | Io of path: string option * message: string

    /// <summary>The operation is not supported by the current platform or path shape.</summary>
    | Unsupported of path: string option * message: string

    /// <summary>An unexpected exception escaped a file-system operation.</summary>
    | Unexpected of path: string option * message: string

    /// Hand-written so it stays safe under NativeAOT and trimming (the generated ToString uses reflection).
    override this.ToString() =
        let describePath path = defaultArg path "<unknown>"
        match this with
        | FileNotFound path -> (System.String.Format(Globalization.CultureInfo.InvariantCulture, "File not found: {0}", path))
        | DirectoryNotFound path -> (System.String.Format(Globalization.CultureInfo.InvariantCulture, "Directory not found: {0}", path))
        | AlreadyExists path -> (System.String.Format(Globalization.CultureInfo.InvariantCulture, "Path already exists: {0}", path))
        | Unauthorized(path, message) -> (System.String.Format(Globalization.CultureInfo.InvariantCulture, "Unauthorized file-system access at {0}: {1}", describePath path, message))
        | InvalidPath(path, message) -> (System.String.Format(Globalization.CultureInfo.InvariantCulture, "Invalid path {0}: {1}", describePath path, message))
        | PathTooLong(path, message) -> (System.String.Format(Globalization.CultureInfo.InvariantCulture, "Path too long {0}: {1}", describePath path, message))
        | Io(path, message) -> (System.String.Format(Globalization.CultureInfo.InvariantCulture, "File-system I/O error at {0}: {1}", describePath path, message))
        | Unsupported(path, message) -> (System.String.Format(Globalization.CultureInfo.InvariantCulture, "Unsupported file-system operation at {0}: {1}", describePath path, message))
        | Unexpected(path, message) -> (System.String.Format(Globalization.CultureInfo.InvariantCulture, "Unexpected file-system error at {0}: {1}", describePath path, message))

/// <summary>Distinguishes files from directories in a listing.</summary>
[<RequireQualifiedAccess>]
type FileSystemEntryKind =
    | File
    | Directory
    override this.ToString() =
        match this with
        | File -> "File"
        | Directory -> "Directory"

/// <summary>Metadata captured for a file or directory during enumeration.</summary>
type FileSystemEntry =
    { Name: string
      FullPath: string
      Kind: FileSystemEntryKind
      Size: int64
      LastWriteTimeUtc: DateTimeOffset }
    override this.ToString() =
        let lastWrite = this.LastWriteTimeUtc.ToString("O")
        (System.String.Format(Globalization.CultureInfo.InvariantCulture, "{0}: {1} ({2} bytes, {3})", this.Kind, this.FullPath, this.Size, lastWrite))

[<RequireQualifiedAccess>]
type FileSystemChangeKind =
    | Created | Changed | Deleted | Renamed
    override this.ToString() =
        match this with
        | Created -> "Created" | Changed -> "Changed" | Deleted -> "Deleted" | Renamed -> "Renamed"

/// <summary>A change reported by a file-system watcher.</summary>
type FileSystemChange =
    { Kind: FileSystemChangeKind; Path: string; OldPath: string option }
    override this.ToString() =
        match this.OldPath with
        | Some old -> (System.String.Format(Globalization.CultureInfo.InvariantCulture, "{0}: {1} -> {2}", this.Kind, old, this.Path))
        | None -> (System.String.Format(Globalization.CultureInfo.InvariantCulture, "{0}: {1}", this.Kind, this.Path))

/// <summary>Provides access to common file, directory, and path operations.</summary>
type IFileSystem =
    /// <summary>Subscribes to changes at a directory or a file; disposing stops delivery.</summary>
    abstract Watch : path: string * includeSubdirectories: bool * onChange: (FileSystemChange -> unit) * onError: (exn -> unit) -> IDisposable

    /// <summary>Opens a text file, reads all text, and then closes the file.</summary>
    abstract ReadAllText : path: string -> string

    /// <summary>Opens a text file with the specified encoding, reads all text, and then closes the file.</summary>
    abstract ReadAllText : path: string * encoding: Encoding -> string

    /// <summary>Asynchronously opens a text file, reads all text, and then closes the file.</summary>
    abstract ReadAllTextAsync : path: string -> Flow<unit, FileSystemError, string>

    /// <summary>Opens a text file, reads all lines, and then closes the file.</summary>
    abstract ReadAllLines : path: string -> string array

    /// <summary>Opens a text file with the specified encoding, reads all lines, and then closes the file.</summary>
    abstract ReadAllLines : path: string * encoding: Encoding -> string array

    /// <summary>Asynchronously opens a text file, reads all lines, and then closes the file.</summary>
    abstract ReadAllLinesAsync : path: string -> Flow<unit, FileSystemError, string array>

    /// <summary>Opens a binary file, reads all bytes, and then closes the file.</summary>
    abstract ReadAllBytes : path: string -> byte array

    /// <summary>Asynchronously opens a binary file, reads all bytes, and then closes the file.</summary>
    abstract ReadAllBytesAsync : path: string -> Flow<unit, FileSystemError, byte array>

    /// <summary>Creates or overwrites a text file, writes all text, and then closes the file.</summary>
    abstract WriteAllText : path: string * contents: string -> unit

    /// <summary>Creates or overwrites a text file with the specified encoding, writes all text, and then closes the file.</summary>
    abstract WriteAllText : path: string * contents: string * encoding: Encoding -> unit

    /// <summary>Asynchronously creates or overwrites a text file, writes all text, and then closes the file.</summary>
    abstract WriteAllTextAsync : path: string * contents: string -> Flow<unit, FileSystemError, unit>

    /// <summary>Creates or overwrites a text file, writes all lines, and then closes the file.</summary>
    abstract WriteAllLines : path: string * contents: seq<string> -> unit

    /// <summary>Creates or overwrites a text file with the specified encoding, writes all lines, and then closes the file.</summary>
    abstract WriteAllLines : path: string * contents: seq<string> * encoding: Encoding -> unit

    /// <summary>Asynchronously creates or overwrites a text file, writes all lines, and then closes the file.</summary>
    abstract WriteAllLinesAsync : path: string * contents: seq<string> -> Flow<unit, FileSystemError, unit>

    /// <summary>Creates or overwrites a binary file, writes all bytes, and then closes the file.</summary>
    abstract WriteAllBytes : path: string * contents: byte array -> unit

    /// <summary>Asynchronously creates or overwrites a binary file, writes all bytes, and then closes the file.</summary>
    abstract WriteAllBytesAsync : path: string * contents: byte array -> Flow<unit, FileSystemError, unit>

    /// <summary>Appends text to a file, creating the file if needed.</summary>
    abstract AppendAllText : path: string * contents: string -> unit

    /// <summary>Appends text to a file with the specified encoding, creating the file if needed.</summary>
    abstract AppendAllText : path: string * contents: string * encoding: Encoding -> unit

    /// <summary>Asynchronously appends text to a file, creating the file if needed.</summary>
    abstract AppendAllTextAsync : path: string * contents: string -> Flow<unit, FileSystemError, unit>

    /// <summary>Appends lines to a file, creating the file if needed.</summary>
    abstract AppendAllLines : path: string * contents: seq<string> -> unit

    /// <summary>Appends lines to a file with the specified encoding, creating the file if needed.</summary>
    abstract AppendAllLines : path: string * contents: seq<string> * encoding: Encoding -> unit

    /// <summary>Determines whether the specified file exists.</summary>
    abstract FileExists : path: string -> bool

    /// <summary>Deletes the specified file if it exists.</summary>
    abstract DeleteFile : path: string -> unit

    /// <summary>Copies a file to a destination path.</summary>
    abstract CopyFile : sourcePath: string * destinationPath: string * overwrite: bool -> unit

    /// <summary>Moves a file to a destination path.</summary>
    abstract MoveFile : sourcePath: string * destinationPath: string * overwrite: bool -> unit

    /// <summary>Creates a symbolic link to a file.</summary>
    abstract CreateFileSymbolicLink : linkPath: string * targetPath: string -> unit

    /// <summary>Creates a symbolic link to a directory.</summary>
    abstract CreateDirectorySymbolicLink : linkPath: string * targetPath: string -> unit

    /// <summary>Returns the immediate target stored in a symbolic link, or <c>None</c> when the path is not a link.</summary>
    abstract GetSymbolicLinkTarget : path: string -> string option

    /// <summary>Resolves a symbolic link target and optionally follows the complete link chain.</summary>
    abstract ResolveSymbolicLinkTarget : path: string * returnFinalTarget: bool -> string option

    /// <summary>Opens a file with the specified mode.</summary>
    abstract OpenFile : path: string * mode: FileMode -> FileStream

    /// <summary>Opens a file with the specified mode and access.</summary>
    abstract OpenFile : path: string * mode: FileMode * access: FileAccess -> FileStream

    /// <summary>Opens a file with the specified mode, access, and sharing behavior.</summary>
    abstract OpenFile : path: string * mode: FileMode * access: FileAccess * share: FileShare -> FileStream

    /// <summary>Opens an existing file for reading.</summary>
    abstract OpenRead : path: string -> Stream

    /// <summary>Opens an existing UTF-8 text file for reading.</summary>
    abstract OpenText : path: string -> StreamReader

    /// <summary>Opens a file for writing, creating it if needed.</summary>
    abstract OpenWrite : path: string -> Stream

    /// <summary>Creates or overwrites a file and returns the open stream.</summary>
    abstract CreateFile : path: string -> Stream

    /// <summary>Creates or overwrites a UTF-8 text file and returns the open writer.</summary>
    abstract CreateText : path: string -> StreamWriter

    /// <summary>Opens a UTF-8 text writer that appends to a file, creating the file if needed.</summary>
    abstract AppendText : path: string -> StreamWriter

    /// <summary>Gets the size of a file in bytes.</summary>
    abstract GetFileLength : path: string -> int64

    /// <summary>Gets file attributes.</summary>
    abstract GetFileAttributes : path: string -> FileAttributes

    /// <summary>Sets file attributes.</summary>
    abstract SetFileAttributes : path: string * attributes: FileAttributes -> unit

    /// <summary>Gets file creation time.</summary>
    abstract GetFileCreationTime : path: string -> DateTime

    /// <summary>Gets file creation time in UTC.</summary>
    abstract GetFileCreationTimeUtc : path: string -> DateTime

    /// <summary>Sets file creation time.</summary>
    abstract SetFileCreationTime : path: string * creationTime: DateTime -> unit

    /// <summary>Sets file creation time in UTC.</summary>
    abstract SetFileCreationTimeUtc : path: string * creationTimeUtc: DateTime -> unit

    /// <summary>Gets file last access time.</summary>
    abstract GetFileLastAccessTime : path: string -> DateTime

    /// <summary>Gets file last access time in UTC.</summary>
    abstract GetFileLastAccessTimeUtc : path: string -> DateTime

    /// <summary>Sets file last access time.</summary>
    abstract SetFileLastAccessTime : path: string * lastAccessTime: DateTime -> unit

    /// <summary>Sets file last access time in UTC.</summary>
    abstract SetFileLastAccessTimeUtc : path: string * lastAccessTimeUtc: DateTime -> unit

    /// <summary>Gets file last write time.</summary>
    abstract GetFileLastWriteTime : path: string -> DateTime

    /// <summary>Gets file last write time in UTC.</summary>
    abstract GetFileLastWriteTimeUtc : path: string -> DateTime

    /// <summary>Sets file last write time.</summary>
    abstract SetFileLastWriteTime : path: string * lastWriteTime: DateTime -> unit

    /// <summary>Sets file last write time in UTC.</summary>
    abstract SetFileLastWriteTimeUtc : path: string * lastWriteTimeUtc: DateTime -> unit

    /// <summary>Determines whether the specified directory exists.</summary>
    abstract DirectoryExists : path: string -> bool

    /// <summary>Creates a directory and any missing parent directories.</summary>
    abstract CreateDirectory : path: string -> unit

    /// <summary>Deletes a directory.</summary>
    abstract DeleteDirectory : path: string * recursive: bool -> unit

    /// <summary>Moves a directory to a destination path.</summary>
    abstract MoveDirectory : sourcePath: string * destinationPath: string -> unit

    /// <summary>Enumerates files in a directory.</summary>
    abstract EnumerateFiles : path: string * searchPattern: string * searchOption: SearchOption -> seq<string>

    /// <summary>Gets files in a directory.</summary>
    abstract GetFiles : path: string * searchPattern: string * searchOption: SearchOption -> string array

    /// <summary>Enumerates directories in a directory.</summary>
    abstract EnumerateDirectories : path: string * searchPattern: string * searchOption: SearchOption -> seq<string>

    /// <summary>Gets directories in a directory.</summary>
    abstract GetDirectories : path: string * searchPattern: string * searchOption: SearchOption -> string array

    /// <summary>Enumerates files and directories in a directory.</summary>
    abstract EnumerateFileSystemEntries : path: string * searchPattern: string * searchOption: SearchOption -> seq<string>

    /// <summary>Enumerates files and directories with their metadata; directory sizes are zero. Live enumeration and metadata access are lazy and may throw when consumed.</summary>
    abstract EnumerateFileSystemInfos : path: string * searchPattern: string * searchOption: SearchOption -> seq<FileSystemEntry>

    /// <summary>Gets files and directories in a directory.</summary>
    abstract GetFileSystemEntries : path: string * searchPattern: string * searchOption: SearchOption -> string array

    /// <summary>Gets logical drives for the current machine.</summary>
    abstract GetLogicalDrives : unit -> string array

    /// <summary>Gets the root portion of a directory path.</summary>
    abstract GetDirectoryRoot : path: string -> string

    /// <summary>Gets the parent directory path.</summary>
    abstract GetParent : path: string -> string option

    /// <summary>Gets the current working directory.</summary>
    abstract GetCurrentDirectory : unit -> string

    /// <summary>Sets the current working directory.</summary>
    abstract SetCurrentDirectory : path: string -> unit

    /// <summary>Gets directory creation time.</summary>
    abstract GetDirectoryCreationTime : path: string -> DateTime

    /// <summary>Gets directory creation time in UTC.</summary>
    abstract GetDirectoryCreationTimeUtc : path: string -> DateTime

    /// <summary>Sets directory creation time.</summary>
    abstract SetDirectoryCreationTime : path: string * creationTime: DateTime -> unit

    /// <summary>Sets directory creation time in UTC.</summary>
    abstract SetDirectoryCreationTimeUtc : path: string * creationTimeUtc: DateTime -> unit

    /// <summary>Gets directory last access time.</summary>
    abstract GetDirectoryLastAccessTime : path: string -> DateTime

    /// <summary>Gets directory last access time in UTC.</summary>
    abstract GetDirectoryLastAccessTimeUtc : path: string -> DateTime

    /// <summary>Sets directory last access time.</summary>
    abstract SetDirectoryLastAccessTime : path: string * lastAccessTime: DateTime -> unit

    /// <summary>Sets directory last access time in UTC.</summary>
    abstract SetDirectoryLastAccessTimeUtc : path: string * lastAccessTimeUtc: DateTime -> unit

    /// <summary>Gets directory last write time.</summary>
    abstract GetDirectoryLastWriteTime : path: string -> DateTime

    /// <summary>Gets directory last write time in UTC.</summary>
    abstract GetDirectoryLastWriteTimeUtc : path: string -> DateTime

    /// <summary>Sets directory last write time.</summary>
    abstract SetDirectoryLastWriteTime : path: string * lastWriteTime: DateTime -> unit

    /// <summary>Sets directory last write time in UTC.</summary>
    abstract SetDirectoryLastWriteTimeUtc : path: string * lastWriteTimeUtc: DateTime -> unit

    /// <summary>Combines path segments into one path.</summary>
    abstract Combine : paths: string array -> string

    /// <summary>Changes the extension of a path.</summary>
    abstract ChangeExtension : path: string * extension: string -> string

    /// <summary>Returns the directory name for a path.</summary>
    abstract GetDirectoryName : path: string -> string option

    /// <summary>Returns invalid file-name characters for the platform.</summary>
    abstract GetInvalidFileNameChars : unit -> char array

    /// <summary>Returns invalid path characters for the platform.</summary>
    abstract GetInvalidPathChars : unit -> char array

    /// <summary>Returns the extension for a path.</summary>
    abstract GetExtension : path: string -> string

    /// <summary>Returns the file name for a path.</summary>
    abstract GetFileName : path: string -> string

    /// <summary>Returns the file name without extension for a path.</summary>
    abstract GetFileNameWithoutExtension : path: string -> string

    /// <summary>Returns the full path for a path.</summary>
    abstract GetFullPath : path: string -> string

    /// <summary>Returns the root portion of a path.</summary>
    abstract GetPathRoot : path: string -> string option

    /// <summary>Returns a path relative to another path.</summary>
    abstract GetRelativePath : relativeTo: string * path: string -> string

    /// <summary>Returns the temporary directory path.</summary>
    abstract GetTempPath : unit -> string

    /// <summary>Creates a uniquely named zero-byte temporary file and returns its path.</summary>
    abstract GetTempFileName : unit -> string

    /// <summary>Creates a new directory under the temporary path, named after the prefix, and returns its path.</summary>
    /// <remarks>On Unix with a modern .NET runtime only the current user may open it.</remarks>
    abstract CreateTemporaryDirectory : prefix: string -> string

    /// <summary>Gives a file the Unix permissions of another file. Does nothing on Windows and on older runtimes.</summary>
    abstract CopyPermissions : sourcePath: string * destinationPath: string -> unit

    /// <summary>Waits until the names in a folder are on the disk, so that a new or renamed file survives a power cut.</summary>
    /// <remarks>Does nothing on Windows, on a file system that cannot do it, and in a folder that the user may not list.</remarks>
    abstract FlushDirectory : path: string -> unit

    /// <summary>Returns a random file or directory name.</summary>
    abstract GetRandomFileName : unit -> string

    /// <summary>Returns whether a path has an extension.</summary>
    abstract HasExtension : path: string -> bool

    /// <summary>Returns whether a path ends in a directory separator.</summary>
    abstract EndsInDirectorySeparator : path: string -> bool

    /// <summary>Trims one trailing directory separator from a path.</summary>
    abstract TrimEndingDirectorySeparator : path: string -> string

    /// <summary>Returns whether a path is fully qualified.</summary>
    abstract IsPathFullyQualified : path: string -> bool

    /// <summary>Returns whether a path contains a root.</summary>
    abstract IsPathRooted : path: string -> bool

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
/// <summary>Declares that an environment supplies the file-system service.</summary>
/// <remarks>
/// Implement this on the environment supplied at the host edge. A workflow that touches the file
/// system constrains its environment with <c>'env :&gt; IHasFileSystem</c>.
/// </remarks>
#if FABLE_COMPILER
[<Fable.Core.Mangle>]
#endif
type IHasFileSystem =
    /// The file-system service supplied by this environment.
    abstract FileSystem : IFileSystem

[<RequireQualifiedAccess>]
module FileSystemError =
    /// <summary>True for missing files or directories, Unauthorized, path length errors, and general I/O errors; false for invalid paths, existing targets, unsupported operations, and unexpected failures.</summary>
    /// <remarks>Unauthorized includes access denial from UnauthorizedAccessException, which is not an IOException. When replacing a catch IOException handler, match Unauthorized separately to exclude access denial.</remarks>
    let isIoFailure (error: FileSystemError) =
        match error with
        | FileSystemError.FileNotFound _
        | FileSystemError.DirectoryNotFound _
        | FileSystemError.Unauthorized _
        | FileSystemError.PathTooLong _
        | FileSystemError.Io _ -> true
        | _ -> false

    /// <summary>Classifies an exception raised by a file-system operation.</summary>
    let fromException (path: string option) (error: exn) : FileSystemError =
#if FABLE_COMPILER
        // JavaScript errors do not retain reliable .NET exception identities. At this boundary,
        // failures raised by an IFileSystem operation are therefore classified as generic I/O.
        FileSystemError.Io(path, error.Message)
#else
        match error with
        | :? FileNotFoundException as fileNotFound ->
            FileSystemError.FileNotFound(defaultArg (Option.ofObj fileNotFound.FileName) (defaultArg path ""))
        | :? DirectoryNotFoundException ->
            FileSystemError.DirectoryNotFound(defaultArg path "")
        | :? UnauthorizedAccessException ->
            FileSystemError.Unauthorized(path, error.Message)
        | :? PathTooLongException ->
            FileSystemError.PathTooLong(path, error.Message)
        | :? ArgumentException ->
            FileSystemError.InvalidPath(path, error.Message)
        | :? NotSupportedException ->
            FileSystemError.Unsupported(path, error.Message)
        | :? IOException ->
            FileSystemError.Io(path, error.Message)
        | _ ->
            FileSystemError.Unexpected(path, error.Message)
#endif

    /// <summary>Formats a human-readable description for a file-system error.</summary>
    let describe (error: FileSystemError) = error.ToString()

#if !FABLE_COMPILER
/// The exception of an open that FileShare forbids. FileSystemError.fromException turns it into Io, like any other
/// IOException, so whoever waits for a file looks at the exception itself.
module internal SharingViolation =
    // .NET gives the Win32 error as an HRESULT on Windows, and on Unix the plain errno of flock: EWOULDBLOCK, whose
    // number differs between Linux and the BSD family that macOS belongs to.
    let private code =
        let isOn platform = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform platform
        if isOn System.Runtime.InteropServices.OSPlatform.Windows then 0x80070020
        elif isOn System.Runtime.InteropServices.OSPlatform.OSX
             || isOn (System.Runtime.InteropServices.OSPlatform.Create "FREEBSD") then 35
        else 11

    let isCauseOf (error: IOException) = error.HResult = code

    let create (path: string) =
        IOException((System.String.Format(Globalization.CultureInfo.InvariantCulture, "The file is open elsewhere: {0}", path)), code)

/// IFileSystem opens files as FileStream, which needs a real file. An empty one, deleted on closing, stands in here.
[<Sealed>]
type private ExclusiveTestStream(onClosed: unit -> unit) =
    inherit FileStream(
        Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
        FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose)
    // Closing twice must not release a holder that came in between.
    let mutable closed = false
    override _.Dispose(disposing) =
        base.Dispose disposing
        if not closed then
            closed <- true
            onClosed ()

/// <summary>An in-memory file-system test double for the common read/write/enumerate surface.</summary>
/// <remarks>Stream-returning, timestamp, symbolic-link, attribute, and logical-drive members throw
/// <see cref="T:System.NotSupportedException" />. The exception is <c>OpenFile</c> with <c>FileMode.OpenOrCreate</c> and
/// <c>FileShare.None</c> on a missing or empty file: it keeps out every other such open until the stream closes, so that
/// <c>Files.exclusively</c> can be tested. What is written to that stream is not kept.</remarks>
/// <param name="readAllTextAsync">Overrides only ReadAllTextAsync, for tests that need to control that read (for example, hold it open).</param>
type TestFileSystem(?initial: seq<string * string>, ?readAllTextAsync: string -> Flow<unit, FileSystemError, string>, ?watchFailure: exn) =
    let files = System.Collections.Generic.Dictionary<string, byte array>(StringComparer.OrdinalIgnoreCase)
    let directories = System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)
    let mutable currentDirectory = Path.GetTempPath()
    let mutable temporaryDirectories = 0
    let watchers = System.Collections.Generic.Dictionary<int, string * bool * (FileSystemChange -> unit) * (exn -> unit)>()
    let mutable nextWatcher = 0
    let openedAlone = System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)
    do
        for path, contents in defaultArg initial Seq.empty do
            files[Path.GetFullPath path] <- Encoding.UTF8.GetBytes contents

    let normalize (path: string) =
        let rooted =
            if Path.IsPathRooted path then path else Path.Combine(currentDirectory, path)
        Path.GetFullPath rooted

    let requireFile path =
        match files.TryGetValue(normalize path) with
        | true, bytes -> bytes
        | false, _ -> raise (FileNotFoundException((System.String.Format(Globalization.CultureInfo.InvariantCulture, "File not found: {0}", path))))

    let write (path: string) (bytes: byte array) =
        let full = normalize path
        files[full] <- bytes
        let parent = Path.GetDirectoryName full
        if not (isNull parent) then directories.Add parent |> ignore

    let notSupported (memberName: string) : 'value =
        raise (NotSupportedException((System.String.Format(Globalization.CultureInfo.InvariantCulture, "{0} is not supported by the in-memory test file system.", memberName))))

    let wildcard (pattern: string) (name: string) =
        if pattern = "*" || pattern = "*.*" then
            true
        else
            let escaped = System.Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".")
            System.Text.RegularExpressions.Regex.IsMatch(name, "^" + escaped + "$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)

    let enumerateFiles (path: string) (pattern: string) (searchOption: SearchOption) =
        let root = normalize path
        let prefix = root.TrimEnd(Path.DirectorySeparatorChar) + string Path.DirectorySeparatorChar
        files.Keys
        |> Seq.filter (fun filePath ->
            filePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && (searchOption = SearchOption.AllDirectories
                || not (filePath.Substring(prefix.Length).Contains(string Path.DirectorySeparatorChar)))
            && wildcard pattern (Path.GetFileName filePath))
        |> Seq.map id

    let enumerateDirectories (path: string) (pattern: string) (searchOption: SearchOption) =
        let root = normalize path
        let prefix = root.TrimEnd(Path.DirectorySeparatorChar) + string Path.DirectorySeparatorChar
        directories
        |> Seq.filter (fun dir ->
            dir.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && dir <> root.TrimEnd(Path.DirectorySeparatorChar)
            && (searchOption = SearchOption.AllDirectories
                || not (dir.Substring(prefix.Length).Contains(string Path.DirectorySeparatorChar)))
            && wildcard pattern (Path.GetFileName dir))
        |> Seq.map id

    member _.ActiveWatchers = lock watchers (fun () -> watchers.Count)
    member _.RaiseChange(change: FileSystemChange) =
        let subscriptions = lock watchers (fun () -> watchers.Values |> Seq.toArray)
        for root, recursive, callback, _ in subscriptions do
            let target = Path.GetFullPath change.Path
            let root = Path.GetFullPath root
            let parent = Path.GetDirectoryName target
            if String.Equals(target, root, StringComparison.OrdinalIgnoreCase)
               || (recursive && target.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + string Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
               || (not recursive && String.Equals(parent, root, StringComparison.OrdinalIgnoreCase)) then
                callback change
    member _.RaiseWatchError(error: exn) =
        let subscriptions = lock watchers (fun () -> watchers.Values |> Seq.toArray)
        for _, _, _, callback in subscriptions do callback error


    interface IFileSystem with
        member _.Watch(path, recursive, onChange, onError) =
            match watchFailure with
            | Some error -> raise error
            | None ->
                let id = lock watchers (fun () ->
                    nextWatcher <- nextWatcher + 1
                    watchers[nextWatcher] <- (path, recursive, onChange, onError)
                    nextWatcher)
                { new IDisposable with member _.Dispose() = lock watchers (fun () -> watchers.Remove id |> ignore) }
        member _.ReadAllText(path) = requireFile path |> Encoding.UTF8.GetString
        member _.ReadAllText(path, encoding) = requireFile path |> encoding.GetString
        member _.ReadAllTextAsync(path) =
            match readAllTextAsync with
            | Some read -> read path
            | None -> Flow.attemptBlocking (fun _ -> requireFile path |> Encoding.UTF8.GetString ) |> Flow.mapError (FileSystemError.fromException (Some path))
        member _.ReadAllLines(path) = requireFile path |> Encoding.UTF8.GetString |> fun text -> text.Split([| "\r\n"; "\n" |], StringSplitOptions.None)
        member _.ReadAllLines(path, encoding) = requireFile path |> encoding.GetString |> fun text -> text.Split([| "\r\n"; "\n" |], StringSplitOptions.None)
        member _.ReadAllLinesAsync(path) =
            Flow.attemptBlocking (fun _ -> requireFile path |> Encoding.UTF8.GetString |> fun text -> text.Split([| "\r\n"; "\n" |], StringSplitOptions.None) ) |> Flow.mapError (FileSystemError.fromException (Some path))
        member _.ReadAllBytes(path) = requireFile path
        member _.ReadAllBytesAsync(path) =
            Flow.attemptBlocking (fun _ -> requireFile path ) |> Flow.mapError (FileSystemError.fromException (Some path))
        member _.WriteAllText(path, contents) = write path (Encoding.UTF8.GetBytes contents)
        member _.WriteAllText(path, contents, encoding) = write path (encoding.GetBytes contents)
        member _.WriteAllTextAsync(path, contents) =
            Flow.attemptBlocking (fun _ -> write path (Encoding.UTF8.GetBytes contents) ) |> Flow.mapError (FileSystemError.fromException (Some path))
        member _.WriteAllLines(path, contents) = write path (contents |> String.concat Environment.NewLine |> Encoding.UTF8.GetBytes)
        member _.WriteAllLines(path, contents, encoding) = write path (contents |> String.concat Environment.NewLine |> encoding.GetBytes)
        member _.WriteAllLinesAsync(path, contents) =
            Flow.attemptBlocking (fun _ -> write path (contents |> String.concat Environment.NewLine |> Encoding.UTF8.GetBytes) ) |> Flow.mapError (FileSystemError.fromException (Some path))
        member _.WriteAllBytes(path, contents) = write path contents
        member _.WriteAllBytesAsync(path, contents) =
            Flow.attemptBlocking (fun _ -> write path contents ) |> Flow.mapError (FileSystemError.fromException (Some path))
        member _.AppendAllText(path, contents) =
            let existing = if files.ContainsKey(normalize path) then requireFile path else Array.empty
            write path (Array.append existing (Encoding.UTF8.GetBytes contents))
        member _.AppendAllText(path, contents, encoding) =
            let existing = if files.ContainsKey(normalize path) then requireFile path else Array.empty
            write path (Array.append existing (encoding.GetBytes contents))
        member _.AppendAllTextAsync(path, contents) =
            Flow.attemptBlocking (fun _ ->
                let existing = if files.ContainsKey(normalize path) then requireFile path else Array.empty
                write path (Array.append existing (Encoding.UTF8.GetBytes contents))) |> Flow.mapError (FileSystemError.fromException (Some path))
        member _.AppendAllLines(path, contents) =
            let existing = if files.ContainsKey(normalize path) then requireFile path else Array.empty
            let text = contents |> String.concat Environment.NewLine
            write path (Array.append existing (Encoding.UTF8.GetBytes(text + Environment.NewLine)))
        member _.AppendAllLines(path, contents, encoding) =
            let existing = if files.ContainsKey(normalize path) then requireFile path else Array.empty
            let text = contents |> String.concat Environment.NewLine
            write path (Array.append existing (encoding.GetBytes(text + Environment.NewLine)))
        member _.FileExists(path) = files.ContainsKey(normalize path)
        member _.DeleteFile(path) = files.Remove(normalize path) |> ignore
        member _.CopyFile(sourcePath, destinationPath, overwrite) =
            if not overwrite && files.ContainsKey(normalize destinationPath) then
                raise (IOException((System.String.Format(Globalization.CultureInfo.InvariantCulture, "File already exists: {0}", destinationPath))))
            write destinationPath (requireFile sourcePath)
        member _.MoveFile(sourcePath, destinationPath, overwrite) =
            if not overwrite && files.ContainsKey(normalize destinationPath) then
                raise (IOException((System.String.Format(Globalization.CultureInfo.InvariantCulture, "File already exists: {0}", destinationPath))))
            let bytes = requireFile sourcePath
            files.Remove(normalize sourcePath) |> ignore
            write destinationPath bytes
        member _.CreateFileSymbolicLink(_, _) = notSupported "CreateFileSymbolicLink"
        member _.CreateDirectorySymbolicLink(_, _) = notSupported "CreateDirectorySymbolicLink"
        member _.GetSymbolicLinkTarget(_) = notSupported "GetSymbolicLinkTarget"
        member _.ResolveSymbolicLinkTarget(_, _) = notSupported "ResolveSymbolicLinkTarget"
        member _.OpenFile(_, _) = notSupported "OpenFile"
        member _.OpenFile(_, _, _) = notSupported "OpenFile"
        member _.OpenFile(path, mode, _, share) =
            if mode <> FileMode.OpenOrCreate || share <> FileShare.None then notSupported "OpenFile with this mode and sharing"
            let full = normalize path
            lock openedAlone (fun () ->
                match files.TryGetValue full with
                | true, contents when contents.Length > 0 -> notSupported "OpenFile on a file with contents"
                | true, _ -> ()
                | false, _ -> write full Array.empty
                if not (openedAlone.Add full) then raise (SharingViolation.create path)
                try new ExclusiveTestStream(fun () -> lock openedAlone (fun () -> openedAlone.Remove full |> ignore)) :> FileStream
                with error ->
                    openedAlone.Remove full |> ignore
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw()
                    Unchecked.defaultof<_>)
        member _.OpenRead(_) = notSupported "OpenRead"
        member _.OpenText(_) = notSupported "OpenText"
        member _.OpenWrite(_) = notSupported "OpenWrite"
        member _.CreateFile(_) = notSupported "CreateFile"
        member _.CreateText(_) = notSupported "CreateText"
        member _.AppendText(_) = notSupported "AppendText"
        member _.GetFileLength(path) = requireFile path |> fun bytes -> int64 bytes.Length
        member _.GetFileAttributes(_) = notSupported "GetFileAttributes"
        member _.SetFileAttributes(_, _) = notSupported "SetFileAttributes"
        member _.GetFileCreationTime(_) = notSupported "GetFileCreationTime"
        member _.GetFileCreationTimeUtc(_) = notSupported "GetFileCreationTimeUtc"
        member _.SetFileCreationTime(_, _) = notSupported "SetFileCreationTime"
        member _.SetFileCreationTimeUtc(_, _) = notSupported "SetFileCreationTimeUtc"
        member _.GetFileLastAccessTime(_) = notSupported "GetFileLastAccessTime"
        member _.GetFileLastAccessTimeUtc(_) = notSupported "GetFileLastAccessTimeUtc"
        member _.SetFileLastAccessTime(_, _) = notSupported "SetFileLastAccessTime"
        member _.SetFileLastAccessTimeUtc(_, _) = notSupported "SetFileLastAccessTimeUtc"
        member _.GetFileLastWriteTime(_) = notSupported "GetFileLastWriteTime"
        member _.GetFileLastWriteTimeUtc(_) = notSupported "GetFileLastWriteTimeUtc"
        member _.SetFileLastWriteTime(_, _) = notSupported "SetFileLastWriteTime"
        member _.SetFileLastWriteTimeUtc(_, _) = notSupported "SetFileLastWriteTimeUtc"
        member _.DirectoryExists(path) =
            let full = normalize path
            directories.Contains full || files.Keys |> Seq.exists (fun filePath -> filePath.StartsWith(full.TrimEnd(Path.DirectorySeparatorChar) + string Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        member _.CreateDirectory(path) =
            let full = normalize path
            directories.Add full |> ignore
            let parent = Path.GetDirectoryName full
            if not (isNull parent) then directories.Add parent |> ignore
        member _.DeleteDirectory(path, recursive) =
            let full = normalize path
            let prefix = full.TrimEnd(Path.DirectorySeparatorChar) + string Path.DirectorySeparatorChar
            let contained = files.Keys |> Seq.filter (fun filePath -> filePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) |> Seq.toArray
            if contained.Length > 0 && not recursive then
                raise (IOException((System.String.Format(Globalization.CultureInfo.InvariantCulture, "Directory not empty: {0}", path))))
            for filePath in contained do files.Remove filePath |> ignore
            directories.Remove full |> ignore
        member _.MoveDirectory(sourcePath, destinationPath) =
            let source = normalize sourcePath
            let destination = normalize destinationPath
            let prefix = source.TrimEnd(Path.DirectorySeparatorChar) + string Path.DirectorySeparatorChar
            for filePath in files.Keys |> Seq.filter (fun filePath -> filePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) |> Seq.toArray do
                let relative = filePath.Substring(prefix.Length)
                let bytes = files[filePath]
                files.Remove filePath |> ignore
                files[Path.Combine(destination, relative)] <- bytes
            directories.Remove source |> ignore
            directories.Add destination |> ignore
        member _.EnumerateFiles(path, searchPattern, searchOption) = enumerateFiles path searchPattern searchOption
        member _.GetFiles(path, searchPattern, searchOption) = enumerateFiles path searchPattern searchOption |> Seq.toArray
        member _.EnumerateDirectories(path, searchPattern, searchOption) = enumerateDirectories path searchPattern searchOption
        member _.GetDirectories(path, searchPattern, searchOption) = enumerateDirectories path searchPattern searchOption |> Seq.toArray
        member _.EnumerateFileSystemEntries(path, searchPattern, searchOption) =
            Seq.append (enumerateFiles path searchPattern searchOption) (enumerateDirectories path searchPattern searchOption)
        member _.EnumerateFileSystemInfos(path, searchPattern, searchOption) =
            let timestamp = DateTimeOffset.UnixEpoch
            [| for filePath in enumerateFiles path searchPattern searchOption do
                   { Name = Path.GetFileName filePath; FullPath = filePath; Kind = FileSystemEntryKind.File
                     Size = int64 files[filePath].Length; LastWriteTimeUtc = timestamp }
               for directoryPath in enumerateDirectories path searchPattern searchOption do
                   { Name = Path.GetFileName directoryPath; FullPath = directoryPath; Kind = FileSystemEntryKind.Directory
                     Size = 0L; LastWriteTimeUtc = timestamp } |] :> seq<_>
        member _.GetFileSystemEntries(path, searchPattern, searchOption) =
            Seq.append (enumerateFiles path searchPattern searchOption) (enumerateDirectories path searchPattern searchOption) |> Seq.toArray
        member _.GetLogicalDrives() = notSupported "GetLogicalDrives"
        member _.GetDirectoryRoot(path) = Path.GetPathRoot path
        member _.GetParent(path) = Path.GetDirectoryName path |> Option.ofObj
        member _.GetCurrentDirectory() = currentDirectory
        member _.SetCurrentDirectory(path) = currentDirectory <- normalize path
        member _.GetDirectoryCreationTime(_) = notSupported "GetDirectoryCreationTime"
        member _.GetDirectoryCreationTimeUtc(_) = notSupported "GetDirectoryCreationTimeUtc"
        member _.SetDirectoryCreationTime(_, _) = notSupported "SetDirectoryCreationTime"
        member _.SetDirectoryCreationTimeUtc(_, _) = notSupported "SetDirectoryCreationTimeUtc"
        member _.GetDirectoryLastAccessTime(_) = notSupported "GetDirectoryLastAccessTime"
        member _.GetDirectoryLastAccessTimeUtc(_) = notSupported "GetDirectoryLastAccessTimeUtc"
        member _.SetDirectoryLastAccessTime(_, _) = notSupported "SetDirectoryLastAccessTime"
        member _.SetDirectoryLastAccessTimeUtc(_, _) = notSupported "SetDirectoryLastAccessTimeUtc"
        member _.GetDirectoryLastWriteTime(_) = notSupported "GetDirectoryLastWriteTime"
        member _.GetDirectoryLastWriteTimeUtc(_) = notSupported "GetDirectoryLastWriteTimeUtc"
        member _.SetDirectoryLastWriteTime(_, _) = notSupported "SetDirectoryLastWriteTime"
        member _.SetDirectoryLastWriteTimeUtc(_, _) = notSupported "SetDirectoryLastWriteTimeUtc"
        member _.Combine(paths) = Path.Combine(paths)
        member _.ChangeExtension(path, extension) = Path.ChangeExtension(path, extension)
        member _.GetDirectoryName(path) = Path.GetDirectoryName path |> Option.ofObj
        member _.GetInvalidFileNameChars() = Path.GetInvalidFileNameChars()
        member _.GetInvalidPathChars() = Path.GetInvalidPathChars()
        member _.GetExtension(path) = Path.GetExtension path
        member _.GetFileName(path) = Path.GetFileName path
        member _.GetFileNameWithoutExtension(path) = Path.GetFileNameWithoutExtension path
        member _.GetFullPath(path) = Path.GetFullPath path
        member _.GetPathRoot(path) = Path.GetPathRoot path |> Option.ofObj
        member _.GetRelativePath(relativeTo, path) = Path.GetRelativePath(relativeTo, path)
        member _.GetTempPath() = Path.GetTempPath()
        member _.GetTempFileName() = notSupported "GetTempFileName"
        member this.CreateTemporaryDirectory(prefix) =
            temporaryDirectories <- temporaryDirectories + 1
            let path = Path.Combine(Path.GetTempPath(), prefix + string temporaryDirectories)
            (this :> IFileSystem).CreateDirectory path
            path
        member _.CopyPermissions(_, _) = ()
        member this.FlushDirectory(path) =
            if not ((this :> IFileSystem).DirectoryExists path) then
                raise (DirectoryNotFoundException $"Could not find the folder '{path}'.")
        member _.GetRandomFileName() = notSupported "GetRandomFileName"
        member _.HasExtension(path) = Path.HasExtension path
        member _.EndsInDirectorySeparator(path) =
            path.EndsWith(string Path.DirectorySeparatorChar) || path.EndsWith(string Path.AltDirectorySeparatorChar)
        member _.TrimEndingDirectorySeparator(path) = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        member _.IsPathFullyQualified(path) = Path.IsPathFullyQualified path
        member _.IsPathRooted(path) = Path.IsPathRooted path
#endif

#if !FABLE_COMPILER
/// .NET can flush a file, but it refuses to open a folder on Unix.
module internal NativeDirectory =
    open System.Runtime.InteropServices

    [<DllImport("libc", EntryPoint = "open", SetLastError = true)>]
    extern int private openFolder(string path, int flags)

    [<DllImport("libc", EntryPoint = "fsync", SetLastError = true)>]
    extern int private flushFolder(int descriptor)

    [<DllImport("libc", EntryPoint = "close", SetLastError = true)>]
    extern int private closeFolder(int descriptor)

    let private interrupted = 4
    let private mayNotList = 13
    // Linux and macOS number "not supported" differently. The first is what most file systems answer.
    let private cannotFlush = [ 22; 45; 95 ]

    let rec private retried call =
        let answer = call ()
        if answer < 0 && Marshal.GetLastWin32Error() = interrupted then retried call else answer

    let private failed (path: string) =
        IOException(String.Concat("Could not flush the folder '", path, "' (error ", string (Marshal.GetLastWin32Error()) + ")."))

    let flush (path: string) =
        if not (Directory.Exists path) then
            raise (DirectoryNotFoundException $"Could not find the folder '{path}'.")
        if not (RuntimeInformation.IsOSPlatform OSPlatform.Windows) then
            // So that a program started meanwhile does not take the open folder along.
            let closeOnStart = if RuntimeInformation.IsOSPlatform OSPlatform.OSX then 0x1000000 else 0x80000
            let folder = retried (fun () -> openFolder(path, closeOnStart))
            if folder < 0 then
                if Marshal.GetLastWin32Error() <> mayNotList then raise (failed path)
            else
                try
                    if retried (fun () -> flushFolder folder) < 0
                       && not (List.contains (Marshal.GetLastWin32Error()) cannotFlush) then
                        raise (failed path)
                finally
                    closeFolder folder |> ignore
#endif

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
[<RequireQualifiedAccess>]
module FileSystem =
    /// Reads the file-system service from the environment.
    let service<'env, 'error when 'env :> IHasFileSystem> : Flow<'env, 'error, IFileSystem> =
        Flow.envWith _.FileSystem

    let private directorySeparators =
        #if FABLE_COMPILER
        [| '/'; '\\' |]
#else
        [| Path.DirectorySeparatorChar; Path.AltDirectorySeparatorChar |]
#endif

    let private endsInDirectorySeparatorRaw (path: string) =
        not (String.IsNullOrEmpty path)
        && Array.contains path[path.Length - 1] directorySeparators

    let private trimEndingDirectorySeparatorRaw (path: string) =
        if endsInDirectorySeparatorRaw path then
            path.Substring(0, path.Length - 1)
        else
            path

    let private protect path flow =
        flow |> Flow.catch (FileSystemError.fromException path)

    let private withService
        (path: string option)
        (operation: IFileSystem -> 'value)
        : Flow<'env, FileSystemError, 'value>
        when 'env :> IHasFileSystem =
        flow {
            let! fileSystem = service
            return operation fileSystem
        }
        |> protect path

    let private withServiceFlow
        (operation: IFileSystem -> Flow<unit, FileSystemError, 'value>)
        : Flow<'env, FileSystemError, 'value>
        when 'env :> IHasFileSystem =
        flow {
            let! fileSystem = service
            return! operation fileSystem |> Flow.localEnv (fun _ -> ())
        }

    /// <summary>Reads all text through an explicit file-system service.</summary>
    let readAllText<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, string> =
        withService (Some path) (fun fileSystem -> fileSystem.ReadAllText path)

    /// <summary>Reads all text with the specified encoding through an explicit file-system service.</summary>
    let readAllTextWithEncoding<'env when 'env :> IHasFileSystem>
        (encoding: Encoding)
        (path: string)
        : Flow<'env, FileSystemError, string> =
        withService (Some path) (fun fileSystem -> fileSystem.ReadAllText(path, encoding))

    /// <summary>Asynchronously reads all text through an explicit file-system service.</summary>
    let readAllTextAsync<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, string> =
        withServiceFlow (fun fileSystem -> fileSystem.ReadAllTextAsync(path))

    /// <summary>Reads all lines through an explicit file-system service.</summary>
    let readAllLines<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, string array> =
        withService (Some path) (fun fileSystem -> fileSystem.ReadAllLines path)

    /// <summary>Reads all lines with the specified encoding through an explicit file-system service.</summary>
    let readAllLinesWithEncoding<'env when 'env :> IHasFileSystem>
        (encoding: Encoding)
        (path: string)
        : Flow<'env, FileSystemError, string array> =
        withService (Some path) (fun fileSystem -> fileSystem.ReadAllLines(path, encoding))

    /// <summary>Asynchronously reads all lines through an explicit file-system service.</summary>
    let readAllLinesAsync<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, string array> =
        withServiceFlow (fun fileSystem -> fileSystem.ReadAllLinesAsync(path))

    /// <summary>Reads all bytes through an explicit file-system service.</summary>
    let readAllBytes<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, byte array> =
        withService (Some path) (fun fileSystem -> fileSystem.ReadAllBytes path)

    /// <summary>Asynchronously reads all bytes through an explicit file-system service.</summary>
    let readAllBytesAsync<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, byte array> =
        withServiceFlow (fun fileSystem -> fileSystem.ReadAllBytesAsync(path))

    /// <summary>Writes all text through an explicit file-system service.</summary>
    let writeAllText<'env when 'env :> IHasFileSystem>
        (path: string)
        (contents: string)
        : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.WriteAllText(path, contents))

    /// <summary>Writes all text with the specified encoding through an explicit file-system service.</summary>
    let writeAllTextWithEncoding<'env when 'env :> IHasFileSystem>
        (encoding: Encoding)
        (path: string)
        (contents: string)
        : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.WriteAllText(path, contents, encoding))

    /// <summary>Asynchronously writes all text through an explicit file-system service.</summary>
    let writeAllTextAsync<'env when 'env :> IHasFileSystem>
        (path: string)
        (contents: string)
        : Flow<'env, FileSystemError, unit> =
        withServiceFlow (fun fileSystem -> fileSystem.WriteAllTextAsync(path, contents))

    /// <summary>Writes all lines through an explicit file-system service.</summary>
    let writeAllLines<'env when 'env :> IHasFileSystem>
        (path: string)
        (contents: seq<string>)
        : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.WriteAllLines(path, contents))

    /// <summary>Writes all lines with the specified encoding through an explicit file-system service.</summary>
    let writeAllLinesWithEncoding<'env when 'env :> IHasFileSystem>
        (encoding: Encoding)
        (path: string)
        (contents: seq<string>)
        : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.WriteAllLines(path, contents, encoding))

    /// <summary>Asynchronously writes all lines through an explicit file-system service.</summary>
    let writeAllLinesAsync<'env when 'env :> IHasFileSystem>
        (path: string)
        (contents: seq<string>)
        : Flow<'env, FileSystemError, unit> =
        withServiceFlow (fun fileSystem -> fileSystem.WriteAllLinesAsync(path, contents))

    /// <summary>Writes all bytes through an explicit file-system service.</summary>
    let writeAllBytes<'env when 'env :> IHasFileSystem>
        (path: string)
        (contents: byte array)
        : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.WriteAllBytes(path, contents))

    /// <summary>Asynchronously writes all bytes through an explicit file-system service.</summary>
    let writeAllBytesAsync<'env when 'env :> IHasFileSystem>
        (path: string)
        (contents: byte array)
        : Flow<'env, FileSystemError, unit> =
        withServiceFlow (fun fileSystem -> fileSystem.WriteAllBytesAsync(path, contents))

    /// <summary>Appends all text through an explicit file-system service.</summary>
    let appendAllText<'env when 'env :> IHasFileSystem>
        (path: string)
        (contents: string)
        : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.AppendAllText(path, contents))

    /// <summary>Appends all text with the specified encoding through an explicit file-system service.</summary>
    let appendAllTextWithEncoding<'env when 'env :> IHasFileSystem>
        (encoding: Encoding)
        (path: string)
        (contents: string)
        : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.AppendAllText(path, contents, encoding))

    /// <summary>Asynchronously appends all text through an explicit file-system service.</summary>
    let appendAllTextAsync<'env when 'env :> IHasFileSystem>
        (path: string)
        (contents: string)
        : Flow<'env, FileSystemError, unit> =
        withServiceFlow (fun fileSystem -> fileSystem.AppendAllTextAsync(path, contents))

    /// <summary>Appends all lines through an explicit file-system service.</summary>
    let appendAllLines<'env when 'env :> IHasFileSystem>
        (path: string)
        (contents: seq<string>)
        : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.AppendAllLines(path, contents))

    /// <summary>Appends all lines with the specified encoding through an explicit file-system service.</summary>
    let appendAllLinesWithEncoding<'env when 'env :> IHasFileSystem>
        (encoding: Encoding)
        (path: string)
        (contents: seq<string>)
        : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.AppendAllLines(path, contents, encoding))

    /// <summary>Checks file existence through an explicit file-system service.</summary>
    let fileExists<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, bool> =
        withService (Some path) (fun fileSystem -> fileSystem.FileExists path)

    /// <summary>Checks file existence through an explicit file-system service.</summary>
    let exists<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, bool> =
        fileExists path

    /// <summary>Deletes a file through an explicit file-system service.</summary>
    let deleteFile<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.DeleteFile path)

    /// <summary>Copies a file through an explicit file-system service.</summary>
    let copyFile<'env when 'env :> IHasFileSystem>
        (sourcePath: string)
        (destinationPath: string)
        (overwrite: bool)
        : Flow<'env, FileSystemError, unit> =
        withService (Some sourcePath) (fun fileSystem -> fileSystem.CopyFile(sourcePath, destinationPath, overwrite))

    /// <summary>Moves a file through an explicit file-system service.</summary>
    let moveFile<'env when 'env :> IHasFileSystem>
        (sourcePath: string)
        (destinationPath: string)
        (overwrite: bool)
        : Flow<'env, FileSystemError, unit> =
        withService (Some sourcePath) (fun fileSystem -> fileSystem.MoveFile(sourcePath, destinationPath, overwrite))

    /// <summary>Creates a symbolic link to a file through an explicit file-system service.</summary>
    /// <example><code>FileSystem.createFileSymbolicLink "current.json" "releases/v2.json"</code></example>
    let createFileSymbolicLink<'env when 'env :> IHasFileSystem>
        (linkPath: string)
        (targetPath: string)
        : Flow<'env, FileSystemError, unit> =
        withService (Some linkPath) (fun fileSystem -> fileSystem.CreateFileSymbolicLink(linkPath, targetPath))

    /// <summary>Creates a symbolic link to a directory through an explicit file-system service.</summary>
    /// <example><code>FileSystem.createDirectorySymbolicLink "current" "releases/v2"</code></example>
    let createDirectorySymbolicLink<'env when 'env :> IHasFileSystem>
        (linkPath: string)
        (targetPath: string)
        : Flow<'env, FileSystemError, unit> =
        withService (Some linkPath) (fun fileSystem -> fileSystem.CreateDirectorySymbolicLink(linkPath, targetPath))

    /// <summary>Returns the immediate target stored in a symbolic link.</summary>
    /// <example><code>FileSystem.getSymbolicLinkTarget "current"</code></example>
    let getSymbolicLinkTarget<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, string option> =
        withService (Some path) (fun fileSystem -> fileSystem.GetSymbolicLinkTarget path)

    /// <summary>Resolves a symbolic link target, optionally following the complete chain.</summary>
    /// <example><code>FileSystem.resolveSymbolicLinkTarget true "current"</code></example>
    let resolveSymbolicLinkTarget<'env when 'env :> IHasFileSystem>
        (returnFinalTarget: bool)
        (path: string)
        : Flow<'env, FileSystemError, string option> =
        withService (Some path) (fun fileSystem -> fileSystem.ResolveSymbolicLinkTarget(path, returnFinalTarget))

    /// <summary>Opens a file with the specified mode through an explicit file-system service.</summary>
    let openFile<'env when 'env :> IHasFileSystem>
        (mode: FileMode)
        (path: string)
        : Flow<'env, FileSystemError, FileStream> =
        withService (Some path) (fun fileSystem -> fileSystem.OpenFile(path, mode))

    /// <summary>Opens a file with the specified mode and access through an explicit file-system service.</summary>
    let openFileWithAccess<'env when 'env :> IHasFileSystem>
        (mode: FileMode)
        (access: FileAccess)
        (path: string)
        : Flow<'env, FileSystemError, FileStream> =
        withService (Some path) (fun fileSystem -> fileSystem.OpenFile(path, mode, access))

    /// <summary>Opens a file with the specified mode, access, and sharing behavior through an explicit file-system service.</summary>
    let openFileWithShare<'env when 'env :> IHasFileSystem>
        (mode: FileMode)
        (access: FileAccess)
        (share: FileShare)
        (path: string)
        : Flow<'env, FileSystemError, FileStream> =
        withService (Some path) (fun fileSystem -> fileSystem.OpenFile(path, mode, access, share))

    /// <summary>Opens a file for reading through an explicit file-system service.</summary>
    let openRead<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, Stream> =
        withService (Some path) (fun fileSystem -> fileSystem.OpenRead path)

    /// <summary>Opens a text reader through an explicit file-system service.</summary>
    let openText<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, StreamReader> =
        withService (Some path) (fun fileSystem -> fileSystem.OpenText path)

    /// <summary>Opens a file for writing through an explicit file-system service.</summary>
    let openWrite<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, Stream> =
        withService (Some path) (fun fileSystem -> fileSystem.OpenWrite path)

    /// <summary>Creates or overwrites a file through an explicit file-system service.</summary>
    let createFile<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, Stream> =
        withService (Some path) (fun fileSystem -> fileSystem.CreateFile path)

    /// <summary>Creates a text writer through an explicit file-system service.</summary>
    let createText<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, StreamWriter> =
        withService (Some path) (fun fileSystem -> fileSystem.CreateText path)

    /// <summary>Creates an append text writer through an explicit file-system service.</summary>
    let appendText<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, StreamWriter> =
        withService (Some path) (fun fileSystem -> fileSystem.AppendText path)

    /// <summary>Gets the size of a file in bytes through an explicit file-system service.</summary>
    /// <example><code>let sizeOf path = FileSystem.getFileLength path</code></example>
    let getFileLength<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, int64> =
        withService (Some path) (fun fileSystem -> fileSystem.GetFileLength path)

    /// <summary>Gets file attributes through an explicit file-system service.</summary>
    let getFileAttributes<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, FileAttributes> =
        withService (Some path) (fun fileSystem -> fileSystem.GetFileAttributes path)

    /// <summary>Sets file attributes through an explicit file-system service.</summary>
    let setFileAttributes<'env when 'env :> IHasFileSystem>
        (path: string)
        (attributes: FileAttributes)
        : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.SetFileAttributes(path, attributes))

    /// <summary>Gets file creation time through an explicit file-system service.</summary>
    let getFileCreationTime<'env when 'env :> IHasFileSystem> (path: string) : Flow<'env, FileSystemError, DateTime> =
        withService (Some path) (fun fileSystem -> fileSystem.GetFileCreationTime path)

    /// <summary>Gets file creation time in UTC through an explicit file-system service.</summary>
    let getFileCreationTimeUtc<'env when 'env :> IHasFileSystem> (path: string) : Flow<'env, FileSystemError, DateTime> =
        withService (Some path) (fun fileSystem -> fileSystem.GetFileCreationTimeUtc path)

    /// <summary>Sets file creation time through an explicit file-system service.</summary>
    let setFileCreationTime<'env when 'env :> IHasFileSystem> (path: string) (time: DateTime) : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.SetFileCreationTime(path, time))

    /// <summary>Sets file creation time in UTC through an explicit file-system service.</summary>
    let setFileCreationTimeUtc<'env when 'env :> IHasFileSystem> (path: string) (time: DateTime) : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.SetFileCreationTimeUtc(path, time))

    /// <summary>Gets file last access time through an explicit file-system service.</summary>
    let getFileLastAccessTime<'env when 'env :> IHasFileSystem> (path: string) : Flow<'env, FileSystemError, DateTime> =
        withService (Some path) (fun fileSystem -> fileSystem.GetFileLastAccessTime path)

    /// <summary>Gets file last access time in UTC through an explicit file-system service.</summary>
    let getFileLastAccessTimeUtc<'env when 'env :> IHasFileSystem> (path: string) : Flow<'env, FileSystemError, DateTime> =
        withService (Some path) (fun fileSystem -> fileSystem.GetFileLastAccessTimeUtc path)

    /// <summary>Sets file last access time through an explicit file-system service.</summary>
    let setFileLastAccessTime<'env when 'env :> IHasFileSystem> (path: string) (time: DateTime) : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.SetFileLastAccessTime(path, time))

    /// <summary>Sets file last access time in UTC through an explicit file-system service.</summary>
    let setFileLastAccessTimeUtc<'env when 'env :> IHasFileSystem> (path: string) (time: DateTime) : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.SetFileLastAccessTimeUtc(path, time))

    /// <summary>Gets file last write time through an explicit file-system service.</summary>
    let getFileLastWriteTime<'env when 'env :> IHasFileSystem> (path: string) : Flow<'env, FileSystemError, DateTime> =
        withService (Some path) (fun fileSystem -> fileSystem.GetFileLastWriteTime path)

    /// <summary>Gets file last write time in UTC through an explicit file-system service.</summary>
    let getFileLastWriteTimeUtc<'env when 'env :> IHasFileSystem> (path: string) : Flow<'env, FileSystemError, DateTime> =
        withService (Some path) (fun fileSystem -> fileSystem.GetFileLastWriteTimeUtc path)

    /// <summary>Sets file last write time through an explicit file-system service.</summary>
    let setFileLastWriteTime<'env when 'env :> IHasFileSystem> (path: string) (time: DateTime) : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.SetFileLastWriteTime(path, time))

    /// <summary>Sets file last write time in UTC through an explicit file-system service.</summary>
    let setFileLastWriteTimeUtc<'env when 'env :> IHasFileSystem> (path: string) (time: DateTime) : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.SetFileLastWriteTimeUtc(path, time))

    /// <summary>Checks directory existence through an explicit file-system service.</summary>
    let directoryExists<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, bool> =
        withService (Some path) (fun fileSystem -> fileSystem.DirectoryExists path)

    /// <summary>Creates a directory through an explicit file-system service.</summary>
    let createDirectory<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.CreateDirectory path)

    /// <summary>Deletes a directory through an explicit file-system service.</summary>
    let deleteDirectory<'env when 'env :> IHasFileSystem>
        (path: string)
        (recursive: bool)
        : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.DeleteDirectory(path, recursive))

    /// <summary>Moves a directory through an explicit file-system service.</summary>
    let moveDirectory<'env when 'env :> IHasFileSystem>
        (sourcePath: string)
        (destinationPath: string)
        : Flow<'env, FileSystemError, unit> =
        withService (Some sourcePath) (fun fileSystem -> fileSystem.MoveDirectory(sourcePath, destinationPath))

    /// <summary>Enumerates files through an explicit file-system service.</summary>
    let enumerateFiles<'env when 'env :> IHasFileSystem>
        (path: string)
        (searchPattern: string)
        (searchOption: SearchOption)
        : Flow<'env, FileSystemError, seq<string>> =
        withService (Some path) (fun fileSystem -> fileSystem.EnumerateFiles(path, searchPattern, searchOption))

    /// <summary>Gets files through an explicit file-system service.</summary>
    let getFiles<'env when 'env :> IHasFileSystem>
        (path: string)
        (searchPattern: string)
        (searchOption: SearchOption)
        : Flow<'env, FileSystemError, string array> =
        withService (Some path) (fun fileSystem -> fileSystem.GetFiles(path, searchPattern, searchOption))

    /// <summary>Enumerates directories through an explicit file-system service.</summary>
    let enumerateDirectories<'env when 'env :> IHasFileSystem>
        (path: string)
        (searchPattern: string)
        (searchOption: SearchOption)
        : Flow<'env, FileSystemError, seq<string>> =
        withService (Some path) (fun fileSystem -> fileSystem.EnumerateDirectories(path, searchPattern, searchOption))

    /// <summary>Gets directories through an explicit file-system service.</summary>
    let getDirectories<'env when 'env :> IHasFileSystem>
        (path: string)
        (searchPattern: string)
        (searchOption: SearchOption)
        : Flow<'env, FileSystemError, string array> =
        withService (Some path) (fun fileSystem -> fileSystem.GetDirectories(path, searchPattern, searchOption))

    /// <summary>Enumerates files and directories through an explicit file-system service.</summary>
    let enumerateFileSystemEntries<'env when 'env :> IHasFileSystem>
        (path: string)
        (searchPattern: string)
        (searchOption: SearchOption)
        : Flow<'env, FileSystemError, seq<string>> =
        withService (Some path) (fun fileSystem -> fileSystem.EnumerateFileSystemEntries(path, searchPattern, searchOption))

    /// <summary>Enumerates files and directories with metadata through the file-system service.</summary>
    let enumerateFileSystemInfos<'env when 'env :> IHasFileSystem>
        (path: string)
        (searchPattern: string)
        (searchOption: SearchOption)
        : Flow<'env, FileSystemError, seq<FileSystemEntry>> =
        withService (Some path) (fun fileSystem -> fileSystem.EnumerateFileSystemInfos(path, searchPattern, searchOption) |> Seq.toArray :> seq<_>)

    /// <summary>Gets files and directories through an explicit file-system service.</summary>
    let getFileSystemEntries<'env when 'env :> IHasFileSystem>
        (path: string)
        (searchPattern: string)
        (searchOption: SearchOption)
        : Flow<'env, FileSystemError, string array> =
        withService (Some path) (fun fileSystem -> fileSystem.GetFileSystemEntries(path, searchPattern, searchOption))

    /// <summary>Gets logical drives through an explicit file-system service.</summary>
    let getLogicalDrives<'env when 'env :> IHasFileSystem>
        : Flow<'env, FileSystemError, string array> =
        withService None (fun fileSystem -> fileSystem.GetLogicalDrives())

    /// <summary>Gets the directory root through an explicit file-system service.</summary>
    let getDirectoryRoot<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, string> =
        withService (Some path) (fun fileSystem -> fileSystem.GetDirectoryRoot path)

    /// <summary>Gets the parent directory through an explicit file-system service.</summary>
    let getParent<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, string option> =
        withService (Some path) (fun fileSystem -> fileSystem.GetParent path)

    /// <summary>Gets the current working directory through an explicit file-system service.</summary>
    let getCurrentDirectory<'env when 'env :> IHasFileSystem>
        : Flow<'env, FileSystemError, string> =
        withService None (fun fileSystem -> fileSystem.GetCurrentDirectory())

    /// <summary>Sets the current working directory through an explicit file-system service.</summary>
    let setCurrentDirectory<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.SetCurrentDirectory path)

    /// <summary>Gets directory creation time through an explicit file-system service.</summary>
    let getDirectoryCreationTime<'env when 'env :> IHasFileSystem> (path: string) : Flow<'env, FileSystemError, DateTime> =
        withService (Some path) (fun fileSystem -> fileSystem.GetDirectoryCreationTime path)

    /// <summary>Gets directory creation time in UTC through an explicit file-system service.</summary>
    let getDirectoryCreationTimeUtc<'env when 'env :> IHasFileSystem> (path: string) : Flow<'env, FileSystemError, DateTime> =
        withService (Some path) (fun fileSystem -> fileSystem.GetDirectoryCreationTimeUtc path)

    /// <summary>Sets directory creation time through an explicit file-system service.</summary>
    let setDirectoryCreationTime<'env when 'env :> IHasFileSystem> (path: string) (time: DateTime) : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.SetDirectoryCreationTime(path, time))

    /// <summary>Sets directory creation time in UTC through an explicit file-system service.</summary>
    let setDirectoryCreationTimeUtc<'env when 'env :> IHasFileSystem> (path: string) (time: DateTime) : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.SetDirectoryCreationTimeUtc(path, time))

    /// <summary>Gets directory last access time through an explicit file-system service.</summary>
    let getDirectoryLastAccessTime<'env when 'env :> IHasFileSystem> (path: string) : Flow<'env, FileSystemError, DateTime> =
        withService (Some path) (fun fileSystem -> fileSystem.GetDirectoryLastAccessTime path)

    /// <summary>Gets directory last access time in UTC through an explicit file-system service.</summary>
    let getDirectoryLastAccessTimeUtc<'env when 'env :> IHasFileSystem> (path: string) : Flow<'env, FileSystemError, DateTime> =
        withService (Some path) (fun fileSystem -> fileSystem.GetDirectoryLastAccessTimeUtc path)

    /// <summary>Sets directory last access time through an explicit file-system service.</summary>
    let setDirectoryLastAccessTime<'env when 'env :> IHasFileSystem> (path: string) (time: DateTime) : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.SetDirectoryLastAccessTime(path, time))

    /// <summary>Sets directory last access time in UTC through an explicit file-system service.</summary>
    let setDirectoryLastAccessTimeUtc<'env when 'env :> IHasFileSystem> (path: string) (time: DateTime) : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.SetDirectoryLastAccessTimeUtc(path, time))

    /// <summary>Gets directory last write time through an explicit file-system service.</summary>
    let getDirectoryLastWriteTime<'env when 'env :> IHasFileSystem> (path: string) : Flow<'env, FileSystemError, DateTime> =
        withService (Some path) (fun fileSystem -> fileSystem.GetDirectoryLastWriteTime path)

    /// <summary>Gets directory last write time in UTC through an explicit file-system service.</summary>
    let getDirectoryLastWriteTimeUtc<'env when 'env :> IHasFileSystem> (path: string) : Flow<'env, FileSystemError, DateTime> =
        withService (Some path) (fun fileSystem -> fileSystem.GetDirectoryLastWriteTimeUtc path)

    /// <summary>Sets directory last write time through an explicit file-system service.</summary>
    let setDirectoryLastWriteTime<'env when 'env :> IHasFileSystem> (path: string) (time: DateTime) : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.SetDirectoryLastWriteTime(path, time))

    /// <summary>Sets directory last write time in UTC through an explicit file-system service.</summary>
    let setDirectoryLastWriteTimeUtc<'env when 'env :> IHasFileSystem> (path: string) (time: DateTime) : Flow<'env, FileSystemError, unit> =
        withService (Some path) (fun fileSystem -> fileSystem.SetDirectoryLastWriteTimeUtc(path, time))

    /// <summary>Combines path segments through an explicit file-system service.</summary>
    let combine<'env when 'env :> IHasFileSystem>
        (paths: string array)
        : Flow<'env, FileSystemError, string> =
        withService None (fun fileSystem -> fileSystem.Combine paths)

    /// <summary>Changes a path extension through an explicit file-system service.</summary>
    let changeExtension<'env when 'env :> IHasFileSystem>
        (path: string)
        (extension: string)
        : Flow<'env, FileSystemError, string> =
        withService (Some path) (fun fileSystem -> fileSystem.ChangeExtension(path, extension))

    /// <summary>Gets the directory name for a path through an explicit file-system service.</summary>
    let getDirectoryName<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, string option> =
        withService (Some path) (fun fileSystem -> fileSystem.GetDirectoryName path)

    /// <summary>Gets invalid file-name characters through an explicit file-system service.</summary>
    let getInvalidFileNameChars<'env when 'env :> IHasFileSystem>
        : Flow<'env, FileSystemError, char array> =
        withService None (fun fileSystem -> fileSystem.GetInvalidFileNameChars())

    /// <summary>Gets invalid path characters through an explicit file-system service.</summary>
    let getInvalidPathChars<'env when 'env :> IHasFileSystem>
        : Flow<'env, FileSystemError, char array> =
        withService None (fun fileSystem -> fileSystem.GetInvalidPathChars())

    /// <summary>Gets the extension for a path through an explicit file-system service.</summary>
    let getExtension<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, string> =
        withService (Some path) (fun fileSystem -> fileSystem.GetExtension path)

    /// <summary>Gets the file name for a path through an explicit file-system service.</summary>
    let getFileName<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, string> =
        withService (Some path) (fun fileSystem -> fileSystem.GetFileName path)

    /// <summary>Gets the file name without extension for a path through an explicit file-system service.</summary>
    let getFileNameWithoutExtension<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, string> =
        withService (Some path) (fun fileSystem -> fileSystem.GetFileNameWithoutExtension path)

    /// <summary>Gets the full path through an explicit file-system service.</summary>
    let getFullPath<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, string> =
        withService (Some path) (fun fileSystem -> fileSystem.GetFullPath path)

    /// <summary>Gets the path root through an explicit file-system service.</summary>
    let getPathRoot<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, string option> =
        withService (Some path) (fun fileSystem -> fileSystem.GetPathRoot path)

    /// <summary>Gets a relative path through an explicit file-system service.</summary>
    let getRelativePath<'env when 'env :> IHasFileSystem>
        (relativeTo: string)
        (path: string)
        : Flow<'env, FileSystemError, string> =
        withService (Some path) (fun fileSystem -> fileSystem.GetRelativePath(relativeTo, path))

    /// <summary>Gets the temporary directory path through an explicit file-system service.</summary>
    let getTempPath<'env when 'env :> IHasFileSystem>
        : Flow<'env, FileSystemError, string> =
        withService None (fun fileSystem -> fileSystem.GetTempPath())

    /// <summary>Creates a temporary file through an explicit file-system service and returns its path.</summary>
    let getTempFileName<'env when 'env :> IHasFileSystem>
        : Flow<'env, FileSystemError, string> =
        withService None (fun fileSystem -> fileSystem.GetTempFileName())

    /// <summary>Gets a random file name through an explicit file-system service.</summary>
    let getRandomFileName<'env when 'env :> IHasFileSystem>
        : Flow<'env, FileSystemError, string> =
        withService None (fun fileSystem -> fileSystem.GetRandomFileName())

    /// <summary>Checks whether a path has an extension through an explicit file-system service.</summary>
    let hasExtension<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, bool> =
        withService (Some path) (fun fileSystem -> fileSystem.HasExtension path)

    /// <summary>Checks whether a path ends in a directory separator through an explicit file-system service.</summary>
    let endsInDirectorySeparator<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, bool> =
        withService (Some path) (fun fileSystem -> fileSystem.EndsInDirectorySeparator path)

    /// <summary>Trims one trailing directory separator through an explicit file-system service.</summary>
    let trimEndingDirectorySeparator<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, string> =
        withService (Some path) (fun fileSystem -> fileSystem.TrimEndingDirectorySeparator path)

    /// <summary>Checks whether a path is fully qualified through an explicit file-system service.</summary>
    let isPathFullyQualified<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, bool> =
        withService (Some path) (fun fileSystem -> fileSystem.IsPathFullyQualified path)

    /// <summary>Checks whether a path is rooted through an explicit file-system service.</summary>
    let isPathRooted<'env when 'env :> IHasFileSystem>
        (path: string)
        : Flow<'env, FileSystemError, bool> =
        withService (Some path) (fun fileSystem -> fileSystem.IsPathRooted path)

#if !FABLE_COMPILER
    /// <summary>Creates a live file-system service backed by <see cref="T:System.IO.File" />, <see cref="T:System.IO.Directory" />, and <see cref="T:System.IO.Path" />.</summary>
    let live : IFileSystem =
        { new IFileSystem with
            member _.Watch(path, recursive, onChange, onError) =
                let directory = if Directory.Exists path then path else Path.GetDirectoryName(Path.GetFullPath path)
                let filter = if Directory.Exists path then "*" else Path.GetFileName path
                let watcher = new FileSystemWatcher(directory, filter)
                watcher.IncludeSubdirectories <- recursive
                watcher.Created.Add(fun args -> onChange { Kind = FileSystemChangeKind.Created; Path = args.FullPath; OldPath = None })
                watcher.Changed.Add(fun args -> onChange { Kind = FileSystemChangeKind.Changed; Path = args.FullPath; OldPath = None })
                watcher.Deleted.Add(fun args -> onChange { Kind = FileSystemChangeKind.Deleted; Path = args.FullPath; OldPath = None })
                watcher.Renamed.Add(fun args -> onChange { Kind = FileSystemChangeKind.Renamed; Path = args.FullPath; OldPath = Some args.OldFullPath })
                watcher.Error.Add(fun args -> onError (args.GetException()))
                watcher.EnableRaisingEvents <- true
                watcher :> IDisposable
            member _.ReadAllText(path) = File.ReadAllText(path)
            member _.ReadAllText(path, encoding) = File.ReadAllText(path, encoding)
            member _.ReadAllTextAsync(path) =
                Flow.attemptTask (fun cancellationToken -> File.ReadAllTextAsync(path, cancellationToken))
                |> Flow.mapError (FileSystemError.fromException (Some path))
            member _.ReadAllLines(path) = File.ReadAllLines(path)
            member _.ReadAllLines(path, encoding) = File.ReadAllLines(path, encoding)
            member _.ReadAllLinesAsync(path) =
                Flow.attemptTask (fun cancellationToken -> File.ReadAllLinesAsync(path, cancellationToken))
                |> Flow.mapError (FileSystemError.fromException (Some path))
            member _.ReadAllBytes(path) = File.ReadAllBytes(path)
            member _.ReadAllBytesAsync(path) =
                Flow.attemptTask (fun cancellationToken -> File.ReadAllBytesAsync(path, cancellationToken))
                |> Flow.mapError (FileSystemError.fromException (Some path))
            member _.WriteAllText(path, contents) = File.WriteAllText(path, contents)
            member _.WriteAllText(path, contents, encoding) = File.WriteAllText(path, contents, encoding)
            member _.WriteAllTextAsync(path, contents) =
                Flow.attemptTask (fun cancellationToken -> File.WriteAllTextAsync(path, contents, cancellationToken) |> fun operation -> task {
                    do! operation
                    return ()
                })
                |> Flow.mapError (FileSystemError.fromException (Some path))
            member _.WriteAllLines(path, contents) = File.WriteAllLines(path, contents)
            member _.WriteAllLines(path, contents, encoding) = File.WriteAllLines(path, contents, encoding)
            member _.WriteAllLinesAsync(path, contents) =
                Flow.attemptTask (fun cancellationToken -> File.WriteAllLinesAsync(path, contents, cancellationToken) |> fun operation -> task {
                    do! operation
                    return ()
                })
                |> Flow.mapError (FileSystemError.fromException (Some path))
            member _.WriteAllBytes(path, contents) = File.WriteAllBytes(path, contents)
            member _.WriteAllBytesAsync(path, contents) =
                Flow.attemptTask (fun cancellationToken -> File.WriteAllBytesAsync(path, contents, cancellationToken) |> fun operation -> task {
                    do! operation
                    return ()
                })
                |> Flow.mapError (FileSystemError.fromException (Some path))
            member _.AppendAllText(path, contents) = File.AppendAllText(path, contents)
            member _.AppendAllText(path, contents, encoding) = File.AppendAllText(path, contents, encoding)
            member _.AppendAllTextAsync(path, contents) =
                Flow.attemptTask (fun cancellationToken -> File.AppendAllTextAsync(path, contents, cancellationToken) |> fun operation -> task {
                    do! operation
                    return ()
                })
                |> Flow.mapError (FileSystemError.fromException (Some path))
            member _.AppendAllLines(path, contents) = File.AppendAllLines(path, contents)
            member _.AppendAllLines(path, contents, encoding) = File.AppendAllLines(path, contents, encoding)
            member _.FileExists(path) = File.Exists(path)
            member _.DeleteFile(path) = File.Delete(path)
            member _.CopyFile(sourcePath, destinationPath, overwrite) = File.Copy(sourcePath, destinationPath, overwrite)
            member _.MoveFile(sourcePath, destinationPath, overwrite) =
#if NETSTANDARD2_1
                if overwrite && File.Exists destinationPath then
                    File.Replace(sourcePath, destinationPath, null)
                else
                    File.Move(sourcePath, destinationPath)
#else
                File.Move(sourcePath, destinationPath, overwrite)
#endif
            member _.CreateFileSymbolicLink(linkPath, targetPath) =
#if NETSTANDARD2_1
                raise (PlatformNotSupportedException("Symbolic links require a modern .NET runtime."))
#else
                File.CreateSymbolicLink(linkPath, targetPath) |> ignore
#endif
            member _.CreateDirectorySymbolicLink(linkPath, targetPath) =
#if NETSTANDARD2_1
                raise (PlatformNotSupportedException("Symbolic links require a modern .NET runtime."))
#else
                Directory.CreateSymbolicLink(linkPath, targetPath) |> ignore
#endif
            member _.GetSymbolicLinkTarget(path) =
#if NETSTANDARD2_1
                raise (PlatformNotSupportedException("Symbolic links require a modern .NET runtime."))
#else
                let attributes = File.GetAttributes path
                let info: FileSystemInfo =
                    if attributes.HasFlag FileAttributes.Directory then DirectoryInfo path else FileInfo path
                info.LinkTarget |> Option.ofObj
#endif
            member _.ResolveSymbolicLinkTarget(path, returnFinalTarget) =
#if NETSTANDARD2_1
                raise (PlatformNotSupportedException("Symbolic links require a modern .NET runtime."))
#else
                let attributes = File.GetAttributes path
                let info: FileSystemInfo =
                    if attributes.HasFlag FileAttributes.Directory then DirectoryInfo path else FileInfo path
                info.ResolveLinkTarget(returnFinalTarget) |> Option.ofObj |> Option.map _.FullName
#endif
            member _.OpenFile(path, mode) = File.Open(path, mode)
            member _.OpenFile(path, mode, access) = File.Open(path, mode, access)
            member _.OpenFile(path, mode, access, share) = File.Open(path, mode, access, share)
            member _.OpenRead(path) = File.OpenRead(path) :> Stream
            member _.OpenText(path) = File.OpenText(path)
            member _.OpenWrite(path) = File.OpenWrite(path) :> Stream
            member _.CreateFile(path) = File.Create(path) :> Stream
            member _.CreateText(path) = File.CreateText(path)
            member _.AppendText(path) = File.AppendText(path)
            member _.GetFileLength(path) = FileInfo(path).Length
            member _.GetFileAttributes(path) = File.GetAttributes(path)
            member _.SetFileAttributes(path, attributes) = File.SetAttributes(path, attributes)
            member _.GetFileCreationTime(path) = File.GetCreationTime(path)
            member _.GetFileCreationTimeUtc(path) = File.GetCreationTimeUtc(path)
            member _.SetFileCreationTime(path, creationTime) = File.SetCreationTime(path, creationTime)
            member _.SetFileCreationTimeUtc(path, creationTimeUtc) = File.SetCreationTimeUtc(path, creationTimeUtc)
            member _.GetFileLastAccessTime(path) = File.GetLastAccessTime(path)
            member _.GetFileLastAccessTimeUtc(path) = File.GetLastAccessTimeUtc(path)
            member _.SetFileLastAccessTime(path, lastAccessTime) = File.SetLastAccessTime(path, lastAccessTime)
            member _.SetFileLastAccessTimeUtc(path, lastAccessTimeUtc) = File.SetLastAccessTimeUtc(path, lastAccessTimeUtc)
            member _.GetFileLastWriteTime(path) = File.GetLastWriteTime(path)
            member _.GetFileLastWriteTimeUtc(path) = File.GetLastWriteTimeUtc(path)
            member _.SetFileLastWriteTime(path, lastWriteTime) = File.SetLastWriteTime(path, lastWriteTime)
            member _.SetFileLastWriteTimeUtc(path, lastWriteTimeUtc) = File.SetLastWriteTimeUtc(path, lastWriteTimeUtc)
            member _.DirectoryExists(path) = Directory.Exists(path)
            member _.CreateDirectory(path) = Directory.CreateDirectory(path) |> ignore
            member _.DeleteDirectory(path, recursive) = Directory.Delete(path, recursive)
            member _.MoveDirectory(sourcePath, destinationPath) = Directory.Move(sourcePath, destinationPath)
            member _.EnumerateFiles(path, searchPattern, searchOption) = Directory.EnumerateFiles(path, searchPattern, searchOption)
            member _.GetFiles(path, searchPattern, searchOption) = Directory.GetFiles(path, searchPattern, searchOption)
            member _.EnumerateDirectories(path, searchPattern, searchOption) = Directory.EnumerateDirectories(path, searchPattern, searchOption)
            member _.GetDirectories(path, searchPattern, searchOption) = Directory.GetDirectories(path, searchPattern, searchOption)
            member _.EnumerateFileSystemEntries(path, searchPattern, searchOption) = Directory.EnumerateFileSystemEntries(path, searchPattern, searchOption)
            member _.EnumerateFileSystemInfos(path, searchPattern, searchOption) =
                DirectoryInfo(path).EnumerateFileSystemInfos(searchPattern, searchOption)
                |> Seq.map (fun info ->
                    { Name = info.Name
                      FullPath = info.FullName
                      Kind = if info :? DirectoryInfo then FileSystemEntryKind.Directory else FileSystemEntryKind.File
                      Size = match info with | :? FileInfo as file -> file.Length | _ -> 0L
                      LastWriteTimeUtc = DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero) })
            member _.GetFileSystemEntries(path, searchPattern, searchOption) = Directory.GetFileSystemEntries(path, searchPattern, searchOption)
            member _.GetLogicalDrives() = Directory.GetLogicalDrives()
            member _.GetDirectoryRoot(path) = Directory.GetDirectoryRoot(path)
            member _.GetParent(path) = Directory.GetParent(path) |> Option.ofObj |> Option.map _.FullName
            member _.GetCurrentDirectory() = Directory.GetCurrentDirectory()
            member _.SetCurrentDirectory(path) = Directory.SetCurrentDirectory(path)
            member _.GetDirectoryCreationTime(path) = Directory.GetCreationTime(path)
            member _.GetDirectoryCreationTimeUtc(path) = Directory.GetCreationTimeUtc(path)
            member _.SetDirectoryCreationTime(path, creationTime) = Directory.SetCreationTime(path, creationTime)
            member _.SetDirectoryCreationTimeUtc(path, creationTimeUtc) = Directory.SetCreationTimeUtc(path, creationTimeUtc)
            member _.GetDirectoryLastAccessTime(path) = Directory.GetLastAccessTime(path)
            member _.GetDirectoryLastAccessTimeUtc(path) = Directory.GetLastAccessTimeUtc(path)
            member _.SetDirectoryLastAccessTime(path, lastAccessTime) = Directory.SetLastAccessTime(path, lastAccessTime)
            member _.SetDirectoryLastAccessTimeUtc(path, lastAccessTimeUtc) = Directory.SetLastAccessTimeUtc(path, lastAccessTimeUtc)
            member _.GetDirectoryLastWriteTime(path) = Directory.GetLastWriteTime(path)
            member _.GetDirectoryLastWriteTimeUtc(path) = Directory.GetLastWriteTimeUtc(path)
            member _.SetDirectoryLastWriteTime(path, lastWriteTime) = Directory.SetLastWriteTime(path, lastWriteTime)
            member _.SetDirectoryLastWriteTimeUtc(path, lastWriteTimeUtc) = Directory.SetLastWriteTimeUtc(path, lastWriteTimeUtc)
            member _.Combine(paths) = Path.Combine(paths)
            member _.ChangeExtension(path, extension) = Path.ChangeExtension(path, extension)
            member _.GetDirectoryName(path) = Path.GetDirectoryName(path) |> Option.ofObj
            member _.GetInvalidFileNameChars() = Path.GetInvalidFileNameChars()
            member _.GetInvalidPathChars() = Path.GetInvalidPathChars()
            member _.GetExtension(path) = Path.GetExtension(path)
            member _.GetFileName(path) = Path.GetFileName(path)
            member _.GetFileNameWithoutExtension(path) = Path.GetFileNameWithoutExtension(path)
            member _.GetFullPath(path) = Path.GetFullPath(path)
            member _.GetPathRoot(path) = Path.GetPathRoot(path) |> Option.ofObj
            member _.GetRelativePath(relativeTo, path) = Path.GetRelativePath(relativeTo, path)
            member _.GetTempPath() = Path.GetTempPath()
            member _.GetTempFileName() = Path.GetTempFileName()
            member _.CreateTemporaryDirectory(prefix) =
#if NETSTANDARD2_1
                let path = Path.Combine(Path.GetTempPath(), prefix + Path.GetRandomFileName())
                Directory.CreateDirectory path |> ignore
                path
#else
                Directory.CreateTempSubdirectory(prefix).FullName
#endif
            member _.CopyPermissions(sourcePath, destinationPath) =
#if NETSTANDARD2_1
                ()
#else
                if not (OperatingSystem.IsWindows()) then
                    File.SetUnixFileMode(destinationPath, File.GetUnixFileMode sourcePath)
#endif
            member _.FlushDirectory(path) = NativeDirectory.flush path
            member _.GetRandomFileName() = Path.GetRandomFileName()
            member _.HasExtension(path) = Path.HasExtension(path)
            member _.EndsInDirectorySeparator(path) = endsInDirectorySeparatorRaw path
            member _.TrimEndingDirectorySeparator(path) = trimEndingDirectorySeparatorRaw path
            member _.IsPathFullyQualified(path) = Path.IsPathFullyQualified(path)
            member _.IsPathRooted(path) = Path.IsPathRooted(path) }

    /// <summary>Creates an empty in-memory file-system test double; seed via the <c>TestFileSystem</c> constructor.</summary>
    let test () : TestFileSystem = TestFileSystem()
#endif

#if !FABLE_COMPILER
namespace Axial.FileSystem

open System
open System.Collections.Generic
open System.IO
open System.Text
open Axial

[<Sealed>]
type private PrefixedStream(prefix: byte array, length: int, rest: Stream) =
    inherit Stream()
    let mutable position = 0
    override _.CanRead = true
    override _.CanSeek = false
    override _.CanWrite = false
    override _.Length = raise (NotSupportedException())
    override _.Position with get () = raise (NotSupportedException()) and set _ = raise (NotSupportedException())
    override _.Flush() = ()
    override _.Seek(_, _) = raise (NotSupportedException())
    override _.SetLength _ = raise (NotSupportedException())
    override _.Write(_, _, _) = raise (NotSupportedException())
    override _.Read(buffer, offset, count) =
        if position < length then
            let copied = min count (length - position)
            Buffer.BlockCopy(prefix, position, buffer, offset, copied)
            position <- position + copied
            copied
        else rest.Read(buffer, offset, count)
    override _.Dispose(disposing) =
        if disposing then rest.Dispose()
        base.Dispose(disposing)

/// <summary>Describes why <c>Files.exclusively</c> did not get its lock.</summary>
[<RequireQualifiedAccess>]
type FileLockError =
    /// <summary>Another holder still had the lock when the patience had passed.</summary>
    | TimedOut of path: string * patience: TimeSpan

    /// <summary>The lock file or its folder could not be created or opened.</summary>
    | FileSystem of FileSystemError

    override this.ToString() =
        match this with
        | TimedOut(path, patience) -> (System.String.Format(Globalization.CultureInfo.InvariantCulture, "Lock {0} was still held elsewhere after {1}", path, patience))
        | FileSystem error -> error.ToString()

[<RequireQualifiedAccess>]
module Files =
    let private sniffLength = 8192
    let private batchSize = 2048
    // A runtime or file system without symbolic links has none to follow.
    let private linkTarget (fs: IFileSystem) path =
        if not (fs.FileExists path) then path
        else
            try fs.ResolveSymbolicLinkTarget(path, true) |> Option.defaultValue path
            with :? NotSupportedException -> path

    /// <summary>Creates a directory of its own under the temporary path, and deletes it with everything in it when the current scope closes.</summary>
    /// <remarks>The scope closes after success, failure and interruption alike. Wrap the work in <c>Flow.scoped</c> to
    /// delete the directory as soon as the work is done. A directory that is already gone is fine; one that cannot be
    /// deleted is a defect of the scope. A killed process leaves it behind.</remarks>
    /// <example>
    /// <code>
    /// let sizeOfReport = flow {
    ///     let! folder = Files.temporaryDirectory "report-"
    ///     let path = System.IO.Path.Combine(folder, "report.txt")
    ///     do! FileSystem.writeAllText path "ready"
    ///     return! FileSystem.getFileLength path
    /// }
    /// sizeOfReport |> Flow.scoped
    /// </code>
    /// </example>
    let temporaryDirectory (prefix: string) : Flow<'env, FileSystemError, string> when 'env :> IHasFileSystem =
        let blocking path work = Flow.attemptBlocking (fun _ -> work ()) |> Flow.mapError (FileSystemError.fromException path)
        Flow.scopeAcquireRelease
            (flow {
                let! fs = FileSystem.service
                return! blocking None (fun () -> fs.CreateTemporaryDirectory prefix)
            })
            (fun path ->
                flow {
                    let! fs = FileSystem.service
                    do! blocking (Some path) (fun () -> if fs.DirectoryExists path then fs.DeleteDirectory(path, true))
                }
                |> Flow.orDie)

    /// <summary>Finds the nearest folder that contains a file or folder with a name, from a starting folder upwards.</summary>
    /// <remarks>The starting folder comes first, then each parent up to the root. A folder that the user cannot read counts
    /// as one without the name.</remarks>
    /// <param name="name">One file or folder name. A name that is empty, <c>.</c> or <c>..</c>, or that contains a slash,
    /// a backslash or a colon, fails with <c>FileSystemError.InvalidPath</c>.</param>
    /// <param name="start">The folder to start in. A relative path starts from the current directory.</param>
    /// <returns>The full path of the folder that contains the name, or <c>None</c>.</returns>
    /// <example>
    /// <code>
    /// let repositoryRoot (start: string) = start |&gt; Files.findAbove ".git"
    /// </code>
    /// </example>
    let findAbove (name: string) (start: string) : Flow<'env, FileSystemError, string option> when 'env :> IHasFileSystem =
        flow {
            let! fs = FileSystem.service
            if String.IsNullOrEmpty name || name = "." || name = ".." || name.IndexOfAny [| '/'; '\\'; ':' |] >= 0 then
                return! Flow.fail (FileSystemError.InvalidPath(Option.ofObj name, "Expected the name of one file or folder, not a path"))
            return!
                Flow.attemptBlocking (fun token ->
                    let rec search folder =
                        token.ThrowIfCancellationRequested()
                        let candidate = fs.Combine [| folder; name |]
                        if fs.FileExists candidate || fs.DirectoryExists candidate then Some folder
                        else fs.GetDirectoryName folder |> Option.bind search
                    let full = fs.GetFullPath start
                    // The parent of "/a/" is "/a". A root has no parent and keeps its separator.
                    let withoutSeparator =
                        if fs.EndsInDirectorySeparator full then fs.GetDirectoryName full |> Option.defaultValue full else full
                    search withoutSeparator)
                |> Flow.mapError (FileSystemError.fromException (Some start))
        }

    let private lockRetryInterval = TimeSpan.FromMilliseconds 20.

    let private tryOpenAlone (fs: IFileSystem) (path: string) : FileStream option =
        let openAlone () = fs.OpenFile(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
        let createFolder () = fs.GetDirectoryName(fs.GetFullPath path) |> Option.iter fs.CreateDirectory
        try
            try Some(openAlone ())
            with
            | :? DirectoryNotFoundException
            // .NET reports the file as missing when another holder creates the folder just after the failed open.
            | :? FileNotFoundException ->
                createFolder ()
                Some(openAlone ())
        with :? IOException as error when SharingViolation.isCauseOf error -> None

    /// <summary>Runs a flow while holding an exclusive lock on a file, which keeps out other fibers and other processes.</summary>
    /// <remarks>
    /// <para>While another holder has the lock, it is tried again every 20 milliseconds of the runtime clock until the
    /// patience has passed. Waiters are not served in order. The lock file and its folder are created when missing.</para>
    /// <para>The lock is released after success, typed failure, defect and interruption, and by the operating system when the
    /// process dies. The work runs in a scope of its own, so what it acquires or forks there is closed before the lock is
    /// released. The lock file stays: deleting it would let two holders in, one on the deleted file and one on its
    /// successor.</para>
    /// <para>The lock works between programs that take it in this way; on Unix it does not stop a program that ignores
    /// locks. It is not reentrant: taking the same lock inside the work waits for itself. Some network file systems do not
    /// support file locks, and there it keeps nobody out.</para>
    /// </remarks>
    /// <param name="patience">How long to wait for another holder. Zero or less tries once.</param>
    /// <param name="path">The lock file. Use a file that holds nothing else.</param>
    /// <param name="lockError">Turns a failure to get the lock into the error type of the work.</param>
    /// <param name="work">The flow to run while holding the lock.</param>
    /// <returns>The outcome of the work, or the mapped <c>FileLockError</c> when the work did not start.</returns>
    /// <example>
    /// <code>
    /// type DeployError =
    ///     | Busy of FileLockError
    ///     | Disk of FileSystemError
    ///
    /// let deploy (release: string) =
    ///     Files.writeAllTextAtomic "current.txt" release
    ///     |&gt; Flow.mapError Disk
    ///     |&gt; Files.exclusively (TimeSpan.FromSeconds 5.0) "deploy.lock" Busy
    /// </code>
    /// </example>
    let exclusively
        (patience: TimeSpan)
        (path: string)
        (lockError: FileLockError -> 'error)
        (work: Flow<'env, 'error, 'value>)
        : Flow<'env, 'error, 'value>
        when 'env :> IHasFileSystem =
        flow {
            let! fs = FileSystem.service
            let! started = Clock.elapsed
            let mutable held = false
            let handle : FileStream option ref = ref None
            // Registered before the first try: an interruption during a try cannot lose the handle that it opened.
            do! Flow.scopeFinalizer (Flow.delay (fun () -> handle.Value |> Option.iter _.Dispose(); Flow.succeed ()))
            while not held do
                do!
                    Flow.attemptBlocking (fun _ -> handle.Value <- tryOpenAlone fs path)
                    |> Flow.mapError (FileSystemError.fromException (Some path) >> FileLockError.FileSystem >> lockError)
                held <- handle.Value.IsSome
                if not held then
                    let! now = Clock.elapsed
                    let left = max TimeSpan.Zero patience - (now - started)
                    if left <= TimeSpan.Zero then return! Flow.fail (lockError (FileLockError.TimedOut(path, patience)))
                    do! Flow.sleep (min lockRetryInterval left)
            return! work
        }
        |> Flow.scoped

    /// <summary>Writes bytes to a sibling temporary file, flushes them to disk, then replaces the destination by rename.</summary>
    /// <remarks>A symbolic link stays a link: the file it names is replaced. On Unix the new file has the permissions of the old one. A process crash cannot leave a partial destination file.
    /// The folder is flushed after the rename, so on Unix the new file survives a power cut once this has succeeded. An error of
    /// that last step means that the new contents are in place, but may not survive one.
    /// A killed process may leave a .&lt;name&gt;.*.tmp sibling, safe to remove with cleanupStaleTemps.</remarks>
    /// <example>
    /// <code>
    /// let saveConfig (json: string) =
    ///     Files.writeAtomic "config.json" (System.Text.Encoding.UTF8.GetBytes json)
    /// </code>
    /// </example>
    let writeAtomic (path: string) (contents: byte array) : Flow<'env, FileSystemError, unit> when 'env :> IHasFileSystem =
        flow {
            let! fs = FileSystem.service
            let! guid = Guid.service
            return!
                Flow.attemptBlocking (fun token ->
                    let destination = linkTarget fs path
                    let directory = Path.GetDirectoryName(Path.GetFullPath destination)
                    let name = Path.GetFileName destination
                    let mutable temporary = ""
                    let mutable owned = false
                    try
                        let mutable opened = false
                        let mutable stream = Unchecked.defaultof<FileStream>
                        let mutable attempts = 0
                        while not opened && attempts < 5 do
                            attempts <- attempts + 1
                            let identifier = guid.NewGuid().ToString("N")
                            temporary <- Path.Combine(directory, "." + name + "." + identifier + ".tmp")
                            try
                                stream <- fs.OpenFile(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                                owned <- true
                                opened <- true
                            with :? IOException when fs.FileExists temporary && attempts < 5 -> ()
                        do
                            use output = stream
                            output.Write(contents, 0, contents.Length)
                            output.Flush(true)
                        if fs.FileExists destination then fs.CopyPermissions(destination, temporary)
                        token.ThrowIfCancellationRequested()
                        fs.MoveFile(temporary, destination, true)
                        owned <- false
                        fs.FlushDirectory directory
                    with error ->
                        if owned then
                            // axial-note swallowed-exn: temporary-file cleanup must not replace the original atomic-write failure rethrown below.
                            try fs.DeleteFile temporary with _ -> ()
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw())
                |> Flow.mapError (FileSystemError.fromException (Some path))
        }

    /// <summary>Deletes sibling atomic-write temporary files older than age for the target path.</summary>
    /// <remarks>Only names matching .&lt;name&gt;.&lt;32 hex digits&gt;.tmp are removed. Do not run concurrently with writers using an age shorter than their write duration.</remarks>
    let cleanupStaleTemps (path: string) (age: TimeSpan) : Flow<'env, FileSystemError, unit> when 'env :> IHasFileSystem =
        flow {
            let! fs = FileSystem.service
            let! now = Clock.now
            return!
                Flow.attemptBlocking (fun token ->
                    let directory = Path.GetDirectoryName(Path.GetFullPath path)
                    let prefix = "." + Path.GetFileName path + "."
                    let cutoff = now.UtcDateTime - age
                    for candidate in fs.EnumerateFiles(directory, prefix + "*.tmp", SearchOption.TopDirectoryOnly) do
                        token.ThrowIfCancellationRequested()
                        let name = Path.GetFileName candidate
                        if name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal) &&
                           name.Length = prefix.Length + 32 + 4 &&
                           (name.Substring(prefix.Length, 32) |> Seq.forall Uri.IsHexDigit) then
                            if fs.GetFileLastWriteTimeUtc candidate < cutoff then fs.DeleteFile candidate)
                |> Flow.mapError (FileSystemError.fromException (Some path))
        }

    /// <summary>Encodes text as UTF-8 and atomically replaces a file.</summary>
    let writeAllTextAtomic (path: string) (contents: string) : Flow<'env, FileSystemError, unit> when 'env :> IHasFileSystem =
        writeAtomic path (Encoding.UTF8.GetBytes contents)

    /// <summary>Encodes text with the supplied encoding and atomically replaces a file.</summary>
    let writeAllTextAtomicWithEncoding (path: string) (contents: string) (encoding: Encoding) : Flow<'env, FileSystemError, unit> when 'env :> IHasFileSystem =
        writeAtomic path (encoding.GetBytes contents)

    /// <summary>Watches a directory (optionally recursively) or one file until consumption ends.</summary>
    /// <remarks>The 1024-event buffer fails on overflow rather than silently losing changes. Rescan after any failure.</remarks>
    let watch (recursive: bool) (path: string) : FlowStream<'env, FileSystemError, FileSystemChange> when 'env :> IHasFileSystem =
        FlowStream.fromCallbackWith 1024 (CallbackOverflow.Fail (FileSystemError.Io(Some path, "Watcher buffer overflow; rescan required")))
            (fun emit ->
                flow {
                    let! fs = FileSystem.service
                    return fs.Watch(path, recursive, (fun change -> emit.Value change |> ignore),
                                    (fun error -> emit.Fail (FileSystemError.fromException (Some path) error)))
                }
                |> Flow.catch (FileSystemError.fromException (Some path)))

    /// <summary>Walks the children of root breadth-first. Directories are listed only when pulled and permitted by descend.</summary>
    let walk (descend: string -> bool) (root: string) : FlowStream<'env, FileSystemError, FileSystemEntry> when 'env :> IHasFileSystem =
        let rec step (pending: string list, entries: FileSystemEntry list) =
            (
                match entries, pending with
                | entry :: tail, _ ->
                    let next =
                        if entry.Kind = FileSystemEntryKind.Directory && descend entry.FullPath then
                            pending @ [ entry.FullPath ]
                        else pending
                    Flow.succeed (Some(entry, (next, tail)))
                | [], directory :: remaining ->
                    FileSystem.enumerateFileSystemInfos directory "*" SearchOption.TopDirectoryOnly
                    |> Flow.bind (fun found -> step (remaining, List.ofSeq found))
                | [], [] -> Flow.succeed None)
        FlowStream.unfoldFlow step ([ root ], [])

    /// <summary>Opens a BOM-aware text reader, or None if the first 8192 bytes contain a NUL (except UTF-16 with a BOM).</summary>
    let reader (path: string) : Resource<'env, FileSystemError, TextReader option> when 'env :> IHasFileSystem =
        Resource.create
            (flow {
                let! raw = FileSystem.openRead path
                return!
                    Flow.attemptBlocking (fun _ ->
                        // Sniffing failures are mapped to FileSystemError by attemptBlocking.
                        try
                            let prefix = Array.zeroCreate<byte> sniffLength
                            let mutable length = 0
                            let mutable reading = true
                            while reading && length < sniffLength do
                                let count = raw.Read(prefix, length, sniffLength - length)
                                if count = 0 then reading <- false else length <- length + count
                            let utf16 = length >= 2 &&
                                        ((prefix[0] = 0xFFuy && prefix[1] = 0xFEuy) ||
                                         (prefix[0] = 0xFEuy && prefix[1] = 0xFFuy))
                            if not utf16 && Array.IndexOf(prefix, 0uy, 0, length) >= 0 then
                                raw.Dispose()
                                None
                            else
                                let replay = new PrefixedStream(prefix, length, raw)
                                Some(new StreamReader(replay, Encoding.UTF8, true) :> TextReader)
                        with error ->
                            raw.Dispose()
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw()
                            Unchecked.defaultof<_>)
                    |> Flow.mapError (FileSystemError.fromException (Some path))
            })
            (fun text -> Flow.delay (fun () -> text |> Option.iter _.Dispose(); Flow.succeed ()))

    /// <summary>Streams text in 2048-line batches. Binary files produce no lines; stopping early closes the reader.</summary>
    let lines (path: string) : FlowStream<'env, FileSystemError, string> when 'env :> IHasFileSystem =
        FlowStream.using (reader path) (function
            | None -> FlowStream.empty
            | Some text ->
                FlowStream.repeatFlow (
                    Flow.attemptBlocking (fun _ ->
                        let batch = ResizeArray<string>(batchSize)
                        let mutable line = text.ReadLine()
                        while not (isNull line) && batch.Count < batchSize - 1 do
                            batch.Add line
                            line <- text.ReadLine()
                        if not (isNull line) then batch.Add line
                        batch.ToArray())
                    |> Flow.mapError (FileSystemError.fromException (Some path)))
                |> FlowStream.takeWhile (fun batch -> batch.Length > 0)
                |> FlowStream.collect FlowStream.fromSeq)

namespace Axial.FileSystem

open System
open System.IO
open Axial

/// <summary>A bounded framed file log retaining two generations. Dispose the resource before opening another writer.</summary>
[<Sealed>]
type AppendLog internal (path: string, maxBytes: int64, fs: IFileSystem, stream: FileStream) =
    let mutable current = stream
    let gate = Semaphore.make 1 |> Flow.run () |> function Exit.Success value -> value | _ -> failwith "Invalid semaphore"
    let mutable failed = false
    member internal _.Gate = gate
    member internal _.Failed with get () = failed and set value = failed <- value
    member internal _.Path = path
    member internal _.MaxBytes = maxBytes
    member internal _.FileSystem = fs
    member internal _.Stream with get () = current and set value = current <- value
    override _.ToString() = $"AppendLog({path})"

[<RequireQualifiedAccess>]
module AppendLog =
    let private table =
        Array.init 256 (fun index ->
            let mutable value = uint32 index
            for _ in 1 .. 8 do
                value <- if value &&& 1u = 1u then (value >>> 1) ^^^ 0xEDB88320u else value >>> 1
            value)

    let private crc (bytes: byte array) =
        let mutable value = 0xFFFFFFFFu
        for b in bytes do
            value <- table[int ((value ^^^ uint32 b) &&& 0xFFu)] ^^^ (value >>> 8)
        ~~~value

    let private scan (maxBytes: int64) (stream: FileStream) =
        stream.Position <- 0L
        let header = Array.zeroCreate<byte> 8
        let records = ResizeArray<byte array>()
        let mutable valid = 0L
        let mutable scanning = true
        while scanning && stream.Length - stream.Position >= 8L do
            let mutable count = 0
            while count < 8 do
                let n = stream.Read(header, count, 8 - count)
                if n = 0 then raise (EndOfStreamException())
                count <- count + n
            let length = BitConverter.ToInt32(header, 0)
            if length < 0 || int64 length > maxBytes - 8L || int64 length > stream.Length - stream.Position then
                scanning <- false
            else
                let payload = Array.zeroCreate<byte> length
                let mutable offset = 0
                while offset < length do
                    let n = stream.Read(payload, offset, length - offset)
                    if n = 0 then raise (EndOfStreamException())
                    offset <- offset + n
                if crc payload <> BitConverter.ToUInt32(header, 4) then scanning <- false
                else
                    valid <- stream.Position
                    records.Add payload
        valid, records.ToArray()

    /// <summary>Opens a log, preserving the rotated generation when the current file is missing, and truncates a corrupt tail. Frame lengths are bounded by maxBytes.</summary>
    let openLog (path: string) (maxBytes: int64) : Resource<'env, FileSystemError, AppendLog> when 'env :> IHasFileSystem =
        Resource.create
            (flow {
                let! fs = FileSystem.service
                if maxBytes < 8L then
                    return! Flow.fail (FileSystemError.InvalidPath(Some path, "Log cap must fit a frame header"))
                return!
                    Flow.attemptBlocking (fun _ ->
                        let stream = fs.OpenFile(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read)
                        try
                            let valid, _ = scan maxBytes stream
                            if valid <> stream.Length then
                                stream.SetLength valid
                                stream.Flush(true)
                            stream.Position <- valid
                            AppendLog(path, maxBytes, fs, stream)
                        with error ->
                            stream.Dispose()
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw()
                            Unchecked.defaultof<_>)
                    |> Flow.mapError (FileSystemError.fromException (Some path))
            })
            (fun log -> Flow.delay (fun () -> log.Stream.Dispose(); Flow.succeed ()))

    /// <summary>Serialises appends and flushes record contents to storage before acknowledgement. Rotation retains two generations; directory entries are not fsynced for power-loss durability.</summary>
    let append (record: byte array) (log: AppendLog) : Flow<'env, FileSystemError, unit> =
        (Flow.attemptBlocking (fun _ ->
            if log.Failed then raise (IOException("AppendLog is unavailable after failed rotation"))
            let size = int64 record.Length + 8L
            if size > log.MaxBytes then invalidArg (nameof record) "Record exceeds log cap"
            let stream = log.Stream
            if stream.Length + size > log.MaxBytes then
                stream.Flush(true)
                stream.Dispose()
                try
                    log.FileSystem.MoveFile(log.Path, log.Path + ".1", true)
                    log.Stream <- log.FileSystem.OpenFile(log.Path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read)
                with error ->
                    try
                        if log.FileSystem.FileExists log.Path then
                            log.Stream <- log.FileSystem.OpenFile(log.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)
                            log.Stream.Position <- log.Stream.Length
                        else log.Failed <- true
                    // axial-note swallowed-exn: failed recovery poisons the log; rethrow the original write failure below rather than replace it with the reopen failure.
                    with _ -> log.Failed <- true
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw()
            let stream = log.Stream
            let header = Array.zeroCreate<byte> 8
            Buffer.BlockCopy(BitConverter.GetBytes(record.Length), 0, header, 0, 4)
            Buffer.BlockCopy(BitConverter.GetBytes(crc record), 0, header, 4, 4)
            stream.Write(header, 0, 8)
            stream.Write(record, 0, record.Length)
            stream.Flush(true))
        |> Flow.mapError (FileSystemError.fromException (Some log.Path)))
        |> Semaphore.withPermit log.Gate

    /// <summary>Replays valid frames from the current file.</summary>
    let readAll (log: AppendLog) : FlowStream<'env, FileSystemError, byte array> =
        FlowStream.fromFlow (
            Flow.attemptBlocking (fun _ ->
                let read path =
                    if log.FileSystem.FileExists path then
                        use stream = log.FileSystem.OpenFile(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
                        scan log.MaxBytes stream |> snd
                    else [||]
                Array.append (read (log.Path + ".1")) (read log.Path))
            |> Flow.mapError (FileSystemError.fromException (Some log.Path)))
        |> FlowStream.collect FlowStream.fromSeq
#endif
