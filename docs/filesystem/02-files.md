---
title: Files
linkTitle: Files
description: Streaming traversal, atomic writes, file locks, and the append log as first-use operations over IFileSystem.
project: src/Axial.FileSystem/Axial.FileSystem.fsproj
---

# Files in Axial.FileSystem

Install `Axial.FileSystem`; it composes `IFileSystem` operations into lazy streams:

```bash
dotnet add package Axial.FileSystem
```

`Files.walk descend root` lists descendants breadth-first; `descend` receives each directory path and decides whether to list its children. `Files.lines path` reads text in batches of 2048 lines, detects UTF-8 and UTF-16 BOMs, and returns an empty stream for files with NUL bytes in the first 8192 bytes (unless they have a UTF-16 BOM). Stopping a line stream early closes its reader. Both operations work with `FileSystem.test`.

`Files.writeAtomic path bytes` requires an environment with `IHasFileSystem`; its temporary-file names come from the runtime GUID generator, which a test controls with `Flow.withGuid`. It writes the full contents to a sibling temporary file in the same directory, flushes it
to disk, then renames it over the destination with `MoveFile(overwrite = true)`. Because the temporary file lives in
the same directory as the destination, the rename stays on one filesystem and is atomic: readers see either the
previous contents — or no file, when the destination did not exist yet — or the complete new contents, never a
partially written destination. A crash before the rename leaves the destination untouched and may leave a
`.name.*.tmp` sibling, which `cleanupStaleTemps` removes. `Files.writeAllTextAtomic path text` uses UTF-8;
`Files.writeAllTextAtomicWithEncoding path text encoding` selects an encoding. Failures return `FileSystemError` and
attempt to remove the temporary file. On Unix it also flushes the folder after the
rename, so the new file survives a power cut. Some file systems cannot flush a folder; the write then succeeds without it.

A symbolic link stays a link: the file it names is replaced. On Unix the new file has the permissions of the old one.

## Find a folder by what it contains

`Files.findAbove name start` returns the nearest folder that contains a file or a folder with that name. It looks in
`start` first, then in each parent. The result is the full path of the folder, or `None` when the root does not contain
the name either.

```fsharp
open Axial
open Axial.FileSystem

let repositoryRoot (start: string) : Flow<IHasFileSystem, FileSystemError, string option> =
    start |> Files.findAbove ".git"
```

A name with a slash, a backslash or a colon fails with `FileSystemError.InvalidPath`, as do an empty name, `.` and `..`.

## Temporary directories

`Files.temporaryDirectory prefix` creates a directory of its own and deletes it, with everything in it, when the scope
closes: after success, failure and interruption alike. Without `Flow.scoped` that is the end of the program.

```fsharp
open Axial
open Axial.FileSystem

let sizeOfReport : Flow<IHasFileSystem, FileSystemError, int64> =
    flow {
        let! folder = Files.temporaryDirectory "report-"
        let path = System.IO.Path.Combine(folder, "report.txt")
        do! FileSystem.writeAllText path "ready"
        return! FileSystem.getFileLength path
    }
    |> Flow.scoped
```

On Unix only the current user may open it. `FileSystem.test ()` keeps it in memory. A killed process leaves it behind.

## Exclusive locks

`Files.exclusively patience path lockError work` runs `work` while it holds a lock on the file `path`. It keeps out other
fibers and other processes that take the same lock.

```fsharp
open System
open Axial
open Axial.FileSystem

type DeployError =
    | Busy of FileLockError
    | Disk of FileSystemError

let deploy (release: string) : Flow<IHasFileSystem, DeployError, unit> =
    Files.writeAllTextAtomic "current.txt" release
    |> Flow.mapError DeployError.Disk
    |> Files.exclusively (TimeSpan.FromSeconds 5.0) "deploy.lock" DeployError.Busy
```

If another holder has the lock, it is tried again every 20 milliseconds until `patience` has passed. `TimeSpan.Zero`
tries once. The wait uses the runtime clock, so a test clock drives it. Waiters are not served in order.

`lockError` turns a `FileLockError` into the error type of the work:

| Case | Meaning |
| --- | --- |
| `FileLockError.TimedOut(path, patience)` | Another holder still had the lock when `patience` had passed. |
| `FileLockError.FileSystem error` | The lock file or its folder could not be created or opened. |

The lock is released after success, typed failure, defect and interruption. The operating system releases it when the
process dies. The work runs in its own scope: resources and fibers that it starts there are closed before the lock is
released.

Follow these rules for the lock file:

- Use a file that holds nothing else. The file and its folder are created when missing.
- Do not delete the file. After a deletion, a second holder can lock a new file while the first holds the old one.
- Do not take the same lock inside the work. The inner attempt waits for the outer one and times out.
- Put the file on a local disk. Some network file systems do not support file locks, and there the lock excludes nobody.

`FileSystem.test ()` supports `Files.exclusively`. Its lock excludes the holders that use the same `TestFileSystem`.

## AppendLog

`AppendLog.openLog path maxBytes` opens a scoped, single-writer log. `AppendLog.append record log` writes an 8-byte length/CRC32 header followed by the payload and flushes before acknowledging the append. On open, recovery scans frames and truncates the current file at the first incomplete or corrupt frame. `AppendLog.readAll log` replays valid records from `<path>.1` followed by `<path>` in order. When the next frame would exceed `maxBytes`, append rotates the current file to `<path>.1`, replacing the previous rotated file; each file stays within the cap. This is a bounded two-file log, not unlimited history.

Concurrent appends to one log are serialised. Recovery rejects frame lengths larger than `maxBytes - 8` before allocating. If a kill occurs after rotation's rename but before creation of the new current file, opening the log keeps `<path>.1` and creates an empty current file.

```fsharp prepare
open System
open System.IO
open System.Text
open Axial
open Axial.FileSystem
open Axial.FileSystem
open Axial

let shouldEqual expected actual =
    if actual <> expected then failwithf "Expected %A but got %A" expected actual
```

```fsharp
open System.Text
open Axial
open Axial.FileSystem
open Axial.FileSystem
open Axial

type FileEnvironment =
    { FileSystem: IFileSystem }
    interface IHasFileSystem with member this.FileSystem = this.FileSystem

let fileSystemEnv = { FileSystem = FileSystem.live }

let appendAndReplay (path: string) : Flow<IHasFileSystem, FileSystemError, byte array list> =
    flow {
        // Open the log, append two records, and let the scope close it.
        let! log = AppendLog.openLog path 1024L |> Flow.scopeResource
        do! [ "first"; "second" ]
            |> List.map Encoding.ASCII.GetBytes
            |> List.fold (fun step record -> step |> Flow.bind (fun () -> AppendLog.append record log)) (Flow.succeed ())

        // Reopen and replay the acknowledged records in order.
        let! log = AppendLog.openLog path 1024L |> Flow.scopeResource
        return! AppendLog.readAll log |> FlowStream.runCollect
    }
```

```fsharp run
let path = Path.Combine(Path.GetTempPath(), "axial-docs-append-log")
for candidate in [ path; path + ".1" ] do
    if File.Exists candidate then File.Delete candidate
try
    appendAndReplay path
    |> Flow.run fileSystemEnv
    |> Exit.map (List.map (fun bytes -> System.Text.Encoding.ASCII.GetString bytes))
    |> shouldEqual (Exit.Success [ "first"; "second" ])
finally
    for candidate in [ path; path + ".1" ] do
        if File.Exists candidate then File.Delete candidate
```

`AppendLog.openLog` returns a `Resource`, so the scope acquires and later closes the log; `AppendLog.readAll`
replays the records written by the earlier append.

`Flush(true)` makes acknowledged record contents durable. Process kills lose no acknowledged records; an unacknowledged tail can be discarded on recovery. A newly created or renamed file's directory entry is durable across power loss only when the directory is fsynced; this package does not fsync directories.

`Files.watch recursive path` streams `FileSystemChange` events for a directory or one file. Set `recursive` to `true` to include nested directories. The watcher is disposed when the stream ends, including after `FlowStream.take`. Watcher errors are typed `FileSystemError` failures. The buffer holds 1024 events; overflow fails the stream rather than silently dropping changes. Rescan the watched path after an error or overflow because filesystem notifications are not a durable log.
