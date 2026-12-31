namespace Axial.FileSystem.Tests

open System
open System.IO
open System.Text
open Xunit
open Axial
open Axial.FileSystem
open Axial.FileSystem

type private CleanupEnv =
    { FileSystem: IFileSystem; Clock: IClock }
    interface IHasFileSystem with member this.FileSystem = this.FileSystem

type private AtomicEnv =
    { FileSystem: IFileSystem; Guid: Axial.IGuid }
    interface IHasFileSystem with member this.FileSystem = this.FileSystem

/// Passes each call on and remembers it.
[<AllowNullLiteral>]
type CallsRecorded() =
    inherit System.Reflection.DispatchProxy()
    let calls = ResizeArray<string * obj array>()
    member val Target: IFileSystem = Unchecked.defaultof<_> with get, set
    member _.Calls = calls
    override this.Invoke(method, arguments) =
        calls.Add(method.Name, arguments)
        method.Invoke(this.Target, arguments)
    static member Around target =
        let recorded = System.Reflection.DispatchProxy.Create<IFileSystem, CallsRecorded>()
        (box recorded :?> CallsRecorded).Target <- target
        recorded

type FilesTests() = 
    [<Fact>]
    member _.``stale cleanup removes only old matching temporary files``() =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory root |> ignore
        try
            let path = Path.Combine(root, "data")
            let old = Path.Combine(root, ".data." + String.replicate 32 "a" + ".tmp")
            let fresh = Path.Combine(root, ".data." + String.replicate 32 "b" + ".tmp")
            let unrelated = Path.Combine(root, ".data.other.tmp")
            for file in [ old; fresh; unrelated ] do File.WriteAllText(file, "keep")
            let now = DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero)
            File.SetLastWriteTimeUtc(old, now.UtcDateTime.AddHours(-2.))
            File.SetLastWriteTimeUtc(fresh, now.UtcDateTime)
            let clock =
                { new IClock with
                    member _.UtcNow() = now
                    member _.Elapsed() = TimeSpan.Zero
                    member _.Sleep(_, _) = System.Threading.Tasks.Task.CompletedTask }
            let env = { FileSystem = FileSystem.live; Clock = clock }
            Assert.Equal(Exit.Success (), Files.cleanupStaleTemps path (TimeSpan.FromHours 1.) |> Flow.withClock clock |> Flow.run env)
            Assert.False(File.Exists old)
            Assert.True(File.Exists fresh)
            Assert.True(File.Exists unrelated)
        finally Directory.Delete(root, true)


    [<Fact>]
    member _.``atomic replacement leaves complete contents and no temporary files``() =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())
        Directory.CreateDirectory root |> ignore
        try
            let path = Path.Combine(root, "data")
            File.WriteAllText(path, String.replicate 10000 "old")
            let env =
                { FileSystem = FileSystem.live
                  Guid = Axial.Guid.live }
            Assert.Equal(Exit.Success (), Files.writeAllTextAtomic path "new" |> Flow.withGuid env.Guid |> Flow.run env)
            Assert.Equal("new", File.ReadAllText path)
            Assert.Equal<string>([| "data" |], Directory.GetFiles(root) |> Array.map Path.GetFileName)
            match Files.writeAtomic (Path.Combine(root, "missing", "data")) [| 1uy |] |> Flow.withGuid env.Guid |> Flow.run env with
            | Exit.Failure(Cause.Fail(FileSystemError.DirectoryNotFound _)) -> ()
            | other -> failwithf "%A" other
            Assert.Equal("new", File.ReadAllText path)
            Assert.Equal<string>([| "data" |], Directory.GetFiles(root) |> Array.map Path.GetFileName)
        finally Directory.Delete(root, true)

    [<Fact>]
    member _.``atomic write uses the GUID service for its temporary name``() =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory root |> ignore
        try
            let path = Path.Combine(root, "data")
            let first = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff")
            let second = Guid.Parse("ffeeddcc-bbaa-9988-7766-554433221100")
            let predictableTemp = Path.Combine(root, ".data.00112233445566778899aabbccddeeff.tmp")
            File.WriteAllText(predictableTemp, "existing")
            let env =
                { FileSystem = FileSystem.live
                  Guid = Axial.Guid.sequence [ first; second ] }

            Assert.Equal(Exit.Success (), Files.writeAllTextAtomic path "new" |> Flow.withGuid env.Guid |> Flow.run env)
            Assert.Equal("existing", File.ReadAllText predictableTemp)
            Assert.Equal("new", File.ReadAllText path)
        finally Directory.Delete(root, true)

    [<Fact>]
    member _.``atomic write stops after five collisions and preserves the existing temporary file``() =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory root |> ignore
        try
            let path = Path.Combine(root, "data")
            let fixedGuid = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff")
            let temporary = Path.Combine(root, ".data.00112233445566778899aabbccddeeff.tmp")
            File.WriteAllText(temporary, "untouched")
            let mutable calls = 0
            let guid =
                { new Axial.IGuid with
                    member _.NewGuid() =
                        calls <- calls + 1
                        fixedGuid }
            let env = { FileSystem = FileSystem.live; Guid = guid }

            match Files.writeAtomic path [| 1uy |] |> Flow.withGuid env.Guid |> Flow.run env with
            | Exit.Failure(Cause.Fail(_: FileSystemError)) -> ()
            | other -> failwithf "Expected a typed file-system failure, got %A" other
            Assert.Equal(5, calls)
            Assert.Equal("untouched", File.ReadAllText temporary)
            Assert.False(File.Exists path)
        finally Directory.Delete(root, true)

    [<Fact>]
    member _.``concurrent atomic replacements never mix payloads``() =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())
        Directory.CreateDirectory root |> ignore
        try
            let path = Path.Combine(root, "data")
            let env =
                { FileSystem = FileSystem.live
                  Guid = Axial.Guid.live }
            let payloads = [| for n in 0 .. 15 -> Array.create 65536 (byte n) |]
            let jobs = payloads |> Array.map (fun bytes -> System.Threading.Tasks.Task.Run(fun () -> Files.writeAtomic path bytes |> Flow.withGuid env.Guid |> Flow.run env))
            System.Threading.Tasks.Task.WaitAll(jobs |> Array.map (fun job -> job :> System.Threading.Tasks.Task))
            for job in jobs do Assert.Equal(Exit.Success (), job.Result)
            let result = File.ReadAllBytes path
            Assert.Contains(payloads, fun payload -> payload = result)
            Assert.Equal(1, Directory.GetFiles(root).Length)
        finally Directory.Delete(root, true)
    [<Fact>]
    member _.``watch delivers changes in order and take disposes``() =
        let fs = TestFileSystem()
        let environment = { new IHasFileSystem with member _.FileSystem = fs :> IFileSystem }
        let changes = [ 1; 2 ] |> List.map (fun n -> { Kind = FileSystemChangeKind.Created; Path = $"/tree/{n}"; OldPath = None })
        let producer = System.Threading.Tasks.Task.Run(fun () ->
            Assert.True(System.Threading.SpinWait.SpinUntil((fun () -> fs.ActiveWatchers = 1), 5000))
            for change in changes do fs.RaiseChange change)
        let result = Files.watch true "/tree" |> FlowStream.take 2 |> FlowStream.runCollect |> Flow.run environment
        producer.GetAwaiter().GetResult()
        Assert.Equal(Exit.Success changes, result)
        Assert.Equal(0, fs.ActiveWatchers)

    [<Fact>]
    member _.``nonrecursive watch ignores nested changes``() =
        let fs = TestFileSystem()
        let direct = { Kind = FileSystemChangeKind.Created; Path = "/tree/direct"; OldPath = None }
        let producer = System.Threading.Tasks.Task.Run(fun () ->
            Assert.True(System.Threading.SpinWait.SpinUntil((fun () -> fs.ActiveWatchers = 1), 5000))
            fs.RaiseChange { direct with Path = "/tree/nested/hidden" }
            fs.RaiseChange direct)
        let result = Files.watch false "/tree" |> FlowStream.take 1 |> FlowStream.runCollect
                     |> Flow.run { new IHasFileSystem with member _.FileSystem = fs :> IFileSystem }
        producer.GetAwaiter().GetResult()
        Assert.Equal(Exit.Success [ direct ], result)

    [<Fact>]
    member _.``watch error is typed``() =
        let fs = TestFileSystem()
        let producer = System.Threading.Tasks.Task.Run(fun () ->
            Assert.True(System.Threading.SpinWait.SpinUntil((fun () -> fs.ActiveWatchers = 1), 5000))
            fs.RaiseWatchError(IOException("broken")))
        let result = Files.watch true "/tree" |> FlowStream.runCollect |> Flow.run { new IHasFileSystem with member _.FileSystem = fs :> IFileSystem }
        producer.GetAwaiter().GetResult()
        match result with
        | Exit.Failure(Cause.Fail(FileSystemError.Io(Some "/tree", "broken"))) -> ()
        | other -> failwithf "%A" other

    [<Fact>]
    member _.``live recursive watch sees nested creation``() =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())
        let nested = Path.Combine(root, "nested")
        Directory.CreateDirectory nested |> ignore
        try
            let target = Path.Combine(nested, "created.txt")
            let consumer = System.Threading.Tasks.Task.Run(fun () ->
                Files.watch true root
                |> FlowStream.filter (fun change -> change.Kind = FileSystemChangeKind.Created && change.Path = target)
                |> FlowStream.runTryHead
                |> Flow.run { new IHasFileSystem with member _.FileSystem = FileSystem.live })
            // The watcher's start is not observable, so recreate the file until the consumer sees a creation: each
            // attempt is a real event, and the 50 ms interval only paces the retries.
            let producer = System.Threading.Tasks.Task.Run(fun () ->
                let deadline = DateTime.UtcNow + TimeSpan.FromSeconds 30.
                while not consumer.IsCompleted && DateTime.UtcNow < deadline do
                    if File.Exists target then File.Delete target
                    File.WriteAllText(target, "hello")
                    consumer.Wait(TimeSpan.FromMilliseconds 50.) |> ignore)
            Assert.True(consumer.Wait(TimeSpan.FromSeconds 30.), $"Timed out waiting for creation of {target}")
            let result = consumer.Result
            producer.GetAwaiter().GetResult()
            Assert.Equal(Exit.Success(Some { Kind = FileSystemChangeKind.Created; Path = target; OldPath = None }), result)
        finally Directory.Delete(root, true)

    [<Fact>]
    member _.``walk lists breadth first and skips excluded directories``() =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())
        let entered = Path.Combine(root, "entered")
        let skipped = Path.Combine(root, "skipped")
        Directory.CreateDirectory entered |> ignore
        Directory.CreateDirectory skipped |> ignore
        try
            File.WriteAllText(Path.Combine(entered, "child"), "text")
            File.WriteAllText(Path.Combine(skipped, "hidden"), "text")
            let result =
                Files.walk (fun path -> path <> skipped) root
                |> FlowStream.runCollect
                |> Flow.run { new IHasFileSystem with member _.FileSystem = FileSystem.live }
            match result with
            | Exit.Success entries ->
                Assert.Contains(entries, fun entry -> entry.FullPath = entered && entry.Kind = FileSystemEntryKind.Directory)
                Assert.Contains(entries, fun entry -> entry.FullPath = skipped && entry.Kind = FileSystemEntryKind.Directory)
                Assert.Contains(entries, fun entry -> entry.Name = "child" && entry.Kind = FileSystemEntryKind.File)
                Assert.DoesNotContain(entries, fun entry -> entry.Name = "hidden")
            | other -> failwithf "%A" other
        finally Directory.Delete(root, true)

    [<Fact>]
    member _.``walk uses in-memory file system and respects descend``() =
        let fs = FileSystem.test () :> IFileSystem
        fs.CreateDirectory "/tree"
        fs.CreateDirectory "/tree/enter"
        fs.CreateDirectory "/tree/skip"
        fs.WriteAllText("/tree/root.txt", "root")
        fs.WriteAllText("/tree/enter/visible.txt", "visible")
        fs.WriteAllText("/tree/skip/hidden.txt", "hidden")
        let result =
            Files.walk (fun path -> path <> "/tree/skip") "/tree"
            |> FlowStream.runCollect
            |> Flow.run { new IHasFileSystem with member _.FileSystem = fs }
        match result with
        | Exit.Success entries ->
            Assert.Equal<string list>(
                [ "/tree/enter"; "/tree/root.txt"; "/tree/skip"; "/tree/enter/visible.txt" ] |> List.sort,
                entries |> List.map _.FullPath |> List.sort)
        | other -> failwithf "%A" other

    [<Fact>]
    member _.``walk without descent lists only direct children``() =
        let fs = FileSystem.test () :> IFileSystem
        fs.CreateDirectory "/tree"
        fs.CreateDirectory "/tree/child"
        fs.WriteAllText("/tree/file", "a")
        fs.WriteAllText("/tree/child/grandchild", "b")
        let result =
            Files.walk (fun _ -> false) "/tree"
            |> FlowStream.runCollect
            |> Flow.run { new IHasFileSystem with member _.FileSystem = fs }
        match result with
        | Exit.Success entries ->
            Assert.Equal<string list>([ "/tree/child"; "/tree/file" ], entries |> List.map _.FullPath |> List.sort)
        | other -> failwithf "%A" other

    [<Fact>]
    member _.``UTF files stream and binary files are empty``() =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())
        Directory.CreateDirectory root |> ignore
        try
            for encoding in [ Encoding.UTF8; Encoding.Unicode ] do
                let path = Path.Combine(root, Guid.NewGuid().ToString())
                File.WriteAllText(path, "one\ntwo", encoding)
                let result = Files.lines path |> FlowStream.runCollect |> Flow.run { new IHasFileSystem with member _.FileSystem = FileSystem.live }
                match result with
                | Exit.Success values -> Assert.Equal<string list>([ "one"; "two" ], values)
                | other -> failwithf "%A" other
            let binary = Path.Combine(root, "binary")
            File.WriteAllBytes(binary, [| 1uy; 0uy; 2uy |])
            let result = Files.lines binary |> FlowStream.runCollect |> Flow.run { new IHasFileSystem with member _.FileSystem = FileSystem.live }
            match result with
            | Exit.Success values -> Assert.Empty values
            | other -> failwithf "%A" other
        finally Directory.Delete(root, true)

    [<Fact>]
    member _.``lines reads UTF-16 LE BOM``() =
        let path = Path.GetTempFileName()
        try
            File.WriteAllBytes(path, Array.append [| 0xFFuy; 0xFEuy |] (Encoding.Unicode.GetBytes("alpha\nbeta")))
            let result = Files.lines path |> FlowStream.runCollect |> Flow.run { new IHasFileSystem with member _.FileSystem = FileSystem.live }
            match result with
            | Exit.Success lines -> Assert.Equal<string list>([ "alpha"; "beta" ], lines)
            | other -> failwithf "%A" other
        finally File.Delete path

    [<Fact>]
    member _.``lines skips binary content containing NUL``() =
        let path = Path.GetTempFileName()
        try
            File.WriteAllBytes(path, [| 65uy; 0uy; 66uy |])
            let result = Files.lines path |> FlowStream.runCollect |> Flow.run { new IHasFileSystem with member _.FileSystem = FileSystem.live }
            match result with
            | Exit.Success lines -> Assert.Empty lines
            | other -> failwithf "%A" other
        finally File.Delete path

    [<Fact>]
    member _.``taking one line releases the reader``() =
        let path = Path.GetTempFileName()
        try
            File.WriteAllText(path, "first\nsecond")
            let result =
                Files.lines path
                |> FlowStream.take 1
                |> FlowStream.runCollect
                |> Flow.run { new IHasFileSystem with member _.FileSystem = FileSystem.live }
            match result with
            | Exit.Success lines -> Assert.Equal<string list>([ "first" ], lines)
            | other -> failwithf "%A" other
            use exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
            Assert.True(exclusive.CanRead)
        finally File.Delete path

    [<Fact>]
    member _.``lines streams ten thousand lines in order``() =
        let path = Path.GetTempFileName()
        try
            let expected = [ for i in 0 .. 9999 -> string i ]
            File.WriteAllLines(path, expected)
            let result = Files.lines path |> FlowStream.runCollect |> Flow.run { new IHasFileSystem with member _.FileSystem = FileSystem.live }
            match result with
            | Exit.Success lines -> Assert.Equal<string list>(expected, lines)
            | other -> failwithf "%A" other
        finally File.Delete path

    [<Fact>]
    member _.``lines reports missing file as typed error``() =
        let path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())
        let result = Files.lines path |> FlowStream.runCollect |> Flow.run { new IHasFileSystem with member _.FileSystem = FileSystem.live }
        match result with
        | Exit.Failure(Cause.Fail(FileSystemError.FileNotFound missing)) -> Assert.Equal(path, missing)
        | other -> failwithf "Expected FileNotFound, got %A" other

    [<Fact>]
    member _.``a temporary directory is gone after success, failure and interruption``() =
        let env = { new IHasFileSystem with member _.FileSystem = FileSystem.live }
        let mutable seen = []
        let work after =
            flow {
                let! path = Files.temporaryDirectory "axial-test-"
                do! FileSystem.writeAllText (Path.Combine(path, "inside")) "text"
                Assert.StartsWith("axial-test-", Path.GetFileName path)
                Assert.True(File.Exists(Path.Combine(path, "inside")))
                seen <- path :: seen
                return! after
            }
            |> Flow.scoped
        Assert.Equal(Exit.Success 1, work (Flow.succeed 1) |> Flow.run env)
        Assert.Equal(Exit.Failure(Cause.Fail(FileSystemError.FileNotFound "x")), work (Flow.fail (FileSystemError.FileNotFound "x")) |> Flow.run env)
        let stopped = work Flow.never |> Flow.timeoutOption (TimeSpan.FromMilliseconds 200.) |> Flow.run env
        Assert.Equal(Exit.Success None, stopped)
        Assert.Equal(3, seen.Length)
        for path in seen do Assert.False(Directory.Exists path, path)

    [<Fact>]
    member _.``a temporary directory works without a disk``() =
        let disk = TestFileSystem()
        let env = { new IHasFileSystem with member _.FileSystem = disk }
        let result =
            flow {
                let! first = Files.temporaryDirectory "work-"
                let! second = Files.temporaryDirectory "work-"
                do! FileSystem.writeAllText (Path.Combine(first, "a")) "text"
                let! there = FileSystem.directoryExists first
                return first, first <> second, there
            }
            |> Flow.scoped
            |> Flow.run env
        match result with
        | Exit.Success(path, true, true) -> Assert.False((disk :> IFileSystem).DirectoryExists path)
        | other -> failwithf "%A" other

    [<Fact>]
    member _.``atomic replacement flushes the folder after the rename``() =
        let root = Directory.CreateTempSubdirectory("axial-flush-").FullName
        try
            let fs = CallsRecorded.Around FileSystem.live
            let env = { new IHasFileSystem with member _.FileSystem = fs }
            let path = Path.Combine(root, "data")
            Assert.Equal(Exit.Success (), Files.writeAllTextAtomic path "new" |> Flow.run env)
            let calls = (box fs :?> CallsRecorded).Calls |> Seq.toList
            let last = calls |> List.skip (calls.Length - 2)
            Assert.Equal<string list>([ "MoveFile"; "FlushDirectory" ], last |> List.map fst)
            Assert.Equal<obj list>([ box root ], List.ofArray (snd last[1]))
        finally Directory.Delete(root, true)

    [<Fact>]
    member _.``flushing a folder works on the disk and in the test double, and a missing folder is an error``() =
        let root = Directory.CreateTempSubdirectory("axial-flush-").FullName
        try
            for fs in [ FileSystem.live; FileSystem.test () ] do
                fs.CreateDirectory root
                fs.FlushDirectory root
                Assert.Throws<DirectoryNotFoundException>(fun () -> fs.FlushDirectory(Path.Combine(root, "missing")))
                |> ignore
        finally Directory.Delete(root, true)

    [<Fact>]
    member _.``atomic replacement keeps a link and the permissions of the file``() =
        if not (OperatingSystem.IsWindows()) then
            let root = Directory.CreateTempSubdirectory("axial-link-").FullName
            try
                let real, link = Path.Combine(root, "real"), Path.Combine(root, "link")
                File.WriteAllText(real, "old")
                let mode = UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                File.SetUnixFileMode(real, mode)
                File.CreateSymbolicLink(link, "real") |> ignore
                let env = { new IHasFileSystem with member _.FileSystem = FileSystem.live }
                Assert.Equal(Exit.Success (), Files.writeAllTextAtomic link "new" |> Flow.run env)
                Assert.Equal("real", FileInfo(link).LinkTarget)
                Assert.Equal("new", File.ReadAllText real)
                Assert.Equal(mode, File.GetUnixFileMode real)
            finally Directory.Delete(root, true)

    [<Fact>]
    member _.``findAbove returns the nearest folder that contains the name, as a file or as a folder``() =
        let root = Directory.CreateTempSubdirectory("axial-above-").FullName
        try
            let env = { new IHasFileSystem with member _.FileSystem = FileSystem.live }
            let nearest name start = start |> Files.findAbove name |> Flow.run env
            let project = Path.Combine(root, "project")
            let inner = Path.Combine(project, "inner")
            let deep = Path.Combine(inner, "source", "deep")
            Directory.CreateDirectory deep |> ignore
            Directory.CreateDirectory(Path.Combine(project, ".marker")) |> ignore
            Assert.Equal(Exit.Success(Some project), nearest ".marker" deep)
            // The marker is a file here, and nearer.
            File.WriteAllText(Path.Combine(inner, ".marker"), "")
            Assert.Equal(Exit.Success(Some inner), nearest ".marker" deep)
            Assert.Equal(Exit.Success(Some inner), nearest ".marker" (inner + string Path.DirectorySeparatorChar))
            Assert.Equal(Exit.Success(Some project), nearest ".marker" project)
            // Relative parts are resolved, and a start that does not exist still has parents.
            Assert.Equal(Exit.Success(Some inner), nearest ".marker" (Path.Combine(deep, "..", "missing")))
            Assert.Equal(Exit.Success None, nearest ("missing-" + Guid.NewGuid().ToString("N")) deep)
        finally Directory.Delete(root, true)

    [<Fact>]
    member _.``findAbove looks in the root too and works without a disk``() =
        let disk = TestFileSystem([ "/marker", ""; "/work/project/file", "" ])
        let env = { new IHasFileSystem with member _.FileSystem = disk }
        let root = Path.GetFullPath "/"
        Assert.Equal(Exit.Success(Some root), Files.findAbove "marker" "/work/project" |> Flow.run env)
        Assert.Equal(Exit.Success(Some root), Files.findAbove "marker" "/" |> Flow.run env)
        Assert.Equal(Exit.Success None, Files.findAbove "other" "/work/project" |> Flow.run env)

    [<Theory>]
    [<InlineData("")>]
    [<InlineData(".")>]
    [<InlineData("..")>]
    [<InlineData("a/b")>]
    [<InlineData("a\\b")>]
    [<InlineData("c:")>]
    [<InlineData(null)>]
    member _.``findAbove rejects anything but one name``(name: string) =
        let env = { new IHasFileSystem with member _.FileSystem = FileSystem.test () }
        match Files.findAbove name "/work" |> Flow.run env with
        | Exit.Failure(Cause.Fail(FileSystemError.InvalidPath _)) -> ()
        | other -> failwithf "Expected InvalidPath, got %A" other
