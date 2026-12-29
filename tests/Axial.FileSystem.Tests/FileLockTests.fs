namespace Axial.FileSystem.Tests

open System
open System.IO
open Axial
open Axial.FileSystem
open Xunit

type private LockTestError =
    | Lock of FileLockError
    | Work of string

/// Every test runs against the disk and against the in-memory file system.
type FileLockTests() =
    let seconds (count: float) = TimeSpan.FromSeconds count

    let withLockPath onDisk (test: IHasFileSystem -> string -> unit) =
        let root = Path.Combine(Path.GetTempPath(), "axial-lock-" + Guid.NewGuid().ToString("N"))
        // The folder of the lock file is missing at first, so that every test also creates it.
        let path = Path.Combine(root, "locks", "state.lock")
        let disk = if onDisk then FileSystem.live else FileSystem.test ()
        try test { new IHasFileSystem with member _.FileSystem = disk } path
        finally if Directory.Exists root then Directory.Delete(root, true)

    let takeAtOnce path : Flow<IHasFileSystem, LockTestError, string> =
        Flow.succeed "mine" |> Files.exclusively TimeSpan.Zero path Lock

    /// Holds the lock in a fiber, and returns once it is held.
    let hold path (work: Flow<IHasFileSystem, LockTestError, unit>) =
        flow {
            let! held = Deferred.make<IHasFileSystem, LockTestError, unit, _> ()
            let! holder =
                flow {
                    do! Deferred.succeed () held |> Flow.ignore
                    return! work
                }
                |> Files.exclusively TimeSpan.Zero path Lock
                |> Flow.fork
            // A holder that could not start fails the test here.
            do! Flow.race (Deferred.await held) (Fiber.join holder)
            return holder
        }

    /// Waits until the fiber sleeps, or has ended against expectation, so that a broken lock fails the test and does not
    /// hang it.
    let awaitSleep fiber =
        Flow.race (TestClock.awaitSleepers 1) (Fiber.awaitExit fiber |> Flow.ignore)

    [<Theory>]
    [<InlineData(true)>]
    [<InlineData(false)>]
    member _.``a second holder is kept out until the first is done, and the file remains``(onDisk: bool) =
        withLockPath onDisk (fun env path ->
            let result =
                flow {
                    let! inside = takeAtOnce path |> Flow.exit |> Files.exclusively TimeSpan.Zero path Lock
                    let! after = takeAtOnce path
                    return inside, after
                }
                |> Flow.run env
            let refused = Exit.Failure(Cause.Fail(Lock(FileLockError.TimedOut(path, TimeSpan.Zero))))
            Assert.Equal(Exit.Success(refused, "mine"), result)
            Assert.True(env.FileSystem.FileExists path))

    [<Theory>]
    [<InlineData(true)>]
    [<InlineData(false)>]
    member _.``the lock is released after a typed failure and after a defect``(onDisk: bool) =
        withLockPath onDisk (fun env path ->
            let failed : Exit<unit, LockTestError> =
                Flow.fail (Work "failed") |> Files.exclusively TimeSpan.Zero path Lock |> Flow.run env
            Assert.Equal(Exit.Failure(Cause.Fail(Work "failed")), failed)
            Assert.Equal(Exit.Success "mine", takeAtOnce path |> Flow.run env)
            let died : Exit<unit, LockTestError> =
                Flow.delay (fun () -> invalidOp "broken") |> Files.exclusively TimeSpan.Zero path Lock |> Flow.run env
            match died with
            | Exit.Failure cause -> Assert.NotEmpty(Cause.defects cause)
            | other -> failwithf "Expected a defect, got %A" other
            Assert.Equal(Exit.Success "mine", takeAtOnce path |> Flow.run env))

    [<Theory>]
    [<InlineData(true)>]
    [<InlineData(false)>]
    member _.``the lock is released after interruption``(onDisk: bool) =
        withLockPath onDisk (fun env path ->
            let result =
                flow {
                    let! holder = hold path Flow.never
                    let! during = takeAtOnce path |> Flow.exit
                    let! stopped = Fiber.interrupt holder
                    let! after = takeAtOnce path
                    return during, stopped, after
                }
                |> Flow.run env
            match result with
            | Exit.Success(Exit.Failure(Cause.Fail(Lock(FileLockError.TimedOut _))), Exit.Failure cause, "mine") ->
                Assert.True(Cause.isInterrupted cause)
            | other -> failwithf "%A" other)

    [<Theory>]
    [<InlineData(true)>]
    [<InlineData(false)>]
    member _.``a waiter gets the lock once the holder lets go, on the test clock``(onDisk: bool) =
        withLockPath onDisk (fun env path ->
            let result =
                flow {
                    let! letGo = Deferred.make<IHasFileSystem, LockTestError, unit, _> ()
                    let! holder = hold path (Deferred.await letGo)
                    let! waiter = Flow.succeed "waited" |> Files.exclusively (seconds 60.) path Lock |> Flow.fork
                    do! awaitSleep waiter
                    do! TestClock.advance (seconds 30.)
                    do! awaitSleep waiter
                    let! early = Fiber.poll waiter
                    do! Deferred.succeed () letGo |> Flow.ignore
                    do! Fiber.join holder
                    let! exit = TestClock.driveUntilDone waiter
                    return early.IsSome, exit
                }
                |> Flow.runTest env
            Assert.Equal(Exit.Success(false, Exit.Success "waited"), result))

    [<Theory>]
    [<InlineData(true)>]
    [<InlineData(false)>]
    member _.``waiting ends when the patience has passed on the test clock``(onDisk: bool) =
        withLockPath onDisk (fun env path ->
            let mutable worked = false
            let result =
                flow {
                    let! _ = hold path Flow.never
                    let! started = Clock.elapsed
                    let! waiter =
                        Flow.delay (fun () -> worked <- true; Flow.succeed ())
                        |> Files.exclusively (seconds 2.) path Lock
                        |> Flow.fork
                    let! exit = TestClock.driveUntilDone waiter
                    let! ended = Clock.elapsed
                    return exit, ended - started
                }
                |> Flow.runTest env
            let expected : Exit<unit, LockTestError> = Exit.Failure(Cause.Fail(Lock(FileLockError.TimedOut(path, seconds 2.))))
            Assert.Equal(Exit.Success(expected, seconds 2.), result)
            Assert.False worked)

    [<Fact>]
    member _.``what the work acquired is released before the lock``() =
        withLockPath true (fun env path ->
            let mutable freeDuringRelease = None
            let release (_: unit) =
                takeAtOnce path
                |> Flow.exit
                |> Flow.map (fun exit -> freeDuringRelease <- Some(exit = Exit.Success "mine"))
            let result =
                Flow.scopeAcquireRelease (Flow.succeed ()) release |> Files.exclusively TimeSpan.Zero path Lock |> Flow.run env
            Assert.Equal(Exit.Success (), result)
            Assert.Equal(Some false, freeDuringRelease))

    [<Fact>]
    member _.``a failure other than a held lock is reported at once``() =
        withLockPath true (fun env path ->
            Directory.CreateDirectory path |> ignore
            // A folder is in the place of the lock file.
            match Flow.succeed () |> Files.exclusively (TimeSpan.FromDays 1.) path Lock |> Flow.run env with
            | Exit.Failure(Cause.Fail(Lock(FileLockError.FileSystem(FileSystemError.Unauthorized _)))) -> ()
            | other -> failwithf "%A" other)

    [<Fact>]
    member _.``a closed in-memory handle does not release a later holder``() =
        let disk = FileSystem.test () :> IFileSystem
        let openAlone () = disk.OpenFile("/state.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
        let first = openAlone ()
        first.Dispose()
        use _second = openAlone ()
        first.Dispose()
        Assert.Throws<IOException>(fun () -> openAlone () |> ignore) |> ignore

    [<Fact>]
    member _.``the in-memory file system opens only an empty file on its own``() =
        let disk = TestFileSystem([ "/full", "text" ]) :> IFileSystem
        Assert.Throws<NotSupportedException>(fun () ->
            disk.OpenFile("/full", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None) |> ignore) |> ignore
        Assert.Throws<NotSupportedException>(fun () ->
            disk.OpenFile("/empty", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read) |> ignore) |> ignore
