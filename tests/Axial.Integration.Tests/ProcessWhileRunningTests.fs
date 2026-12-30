namespace Axial.Tests

open System
open System.Threading
open System.Threading.Tasks
open Axial
open Axial.Console
open Axial.FileSystem
open Axial.Process
open Xunit

type private WhileRunningEnv =
    { Process: IProcess
      FileSystem: IFileSystem }
    interface IHasProcess with member this.Process = this.Process
    interface IHasFileSystem with member this.FileSystem = this.FileSystem

/// The error of a program that has a server and work of its own.
type private PhotoError =
    | ServerFailed of ProcessError
    | TooDark

module ProcessWhileRunningTests =
    let private live () = { Process = Process.live FileSystem.live Console.live; FileSystem = FileSystem.live }

    let private shell script = Process.commandArgs "sh" [ "-c"; script ]

    /// Fails with an interruption, instead of hanging, when the program or the work never ends.
    let private run (work: Flow<WhileRunningEnv, 'error, 'value>) =
        use limit = new CancellationTokenSource(TimeSpan.FromSeconds 30.)
        work.RunSynchronously(live (), limit.Token)

    let private isRunning (processId: int) =
        try
            use found = System.Diagnostics.Process.GetProcessById processId
            not found.HasExited
        with :? ArgumentException -> false

    [<Fact>]
    let ``the work runs beside the program, gives the value, and the program is stopped`` () =
        if not (OperatingSystem.IsWindows()) then
            let mutable processId = 0
            let outcome =
                shell "exec sleep 60"
                |> Process.onStarted (fun started -> Flow.delay (fun () -> processId <- started.ProcessId; Flow.succeed ()))
                |> Process.whileRunning (Flow.delay (fun () -> Flow.succeed (processId > 0 && isRunning processId))) ServerFailed
                |> run

            Assert.Equal(Exit.Success true, outcome)
            Assert.False(isRunning processId, "the program must be gone when the flow ends")

    [<Fact>]
    let ``the work starts after every stage of a pipeline has started`` () =
        if not (OperatingSystem.IsWindows()) then
            let mutable stages = []
            let outcome =
                shell "exec sleep 60"
                |> Process.pipe (Process.commandArgs "cat" [])
                |> Process.onStarted (fun started -> flow {
                    // Work that waits only for the first stage would see an incomplete list.
                    if started.Stage = 1 then do! Flow.sleep (TimeSpan.FromMilliseconds 100.)
                    stages <- stages @ [ started.Stage ]
                })
                |> Process.whileRunning (Flow.delay (fun () -> Flow.succeed stages)) ServerFailed
                |> run

            Assert.Equal(Exit.Success [ 0; 1 ], outcome)

    [<Fact>]
    let ``a program that ends early stops the work, even with exit code 0`` () =
        if not (OperatingSystem.IsWindows()) then
            let mutable cleaned = false
            let work: Flow<WhileRunningEnv, PhotoError, unit> =
                Flow.never |> Flow.onInterrupt (Flow.delay (fun () -> cleaned <- true; Flow.succeed ()))

            match shell "echo bye" |> Process.whileRunning work ServerFailed |> run with
            | Exit.Failure(Cause.Fail(ServerFailed(ProcessError.StageFailed failure))) ->
                Assert.Equal(0, failure.Stage.ExitCode)
                Assert.Equal("bye\n", failure.Result.StdOut)
            | other -> failwithf "Expected StageFailed, got %A" other

            Assert.True(cleaned, "the work must be interrupted")

    [<Fact>]
    let ``a program that fails keeps its exit code and its error output`` () =
        if not (OperatingSystem.IsWindows()) then
            let work: Flow<WhileRunningEnv, PhotoError, unit> = Flow.never

            match shell "echo broken >&2; exit 3" |> Process.whileRunning work ServerFailed |> run with
            | Exit.Failure(Cause.Fail(ServerFailed(ProcessError.StageFailed failure))) ->
                Assert.Equal(3, failure.Stage.ExitCode)
                Assert.Equal("broken\n", failure.Stage.StdErrCapture.Text)
            | other -> failwithf "Expected StageFailed, got %A" other

    [<Fact>]
    let ``the work does not start when the program cannot start`` () =
        let mutable worked = false
        let work: Flow<WhileRunningEnv, PhotoError, unit> = Flow.delay (fun () -> worked <- true; Flow.succeed ())

        match Process.commandArgs "axial-no-such-program" [] |> Process.whileRunning work ServerFailed |> run with
        | Exit.Failure(Cause.Fail(ServerFailed(ProcessError.StartFailed failure))) ->
            Assert.Contains("axial-no-such-program", failure.Command)
        | other -> failwithf "Expected StartFailed, got %A" other

        Assert.False worked

    [<Fact>]
    let ``when the work fails, the program is stopped by its own stop policy`` () =
        if not (OperatingSystem.IsWindows()) then
            let checking folder = flow {
                let stopped = IO.Path.Combine(folder, "stopped")
                let ready = IO.Path.Combine(folder, "ready")

                let rec untilReady () = flow {
                    let! isReady = FileSystem.fileExists ready |> Flow.mapError (fun _ -> TooDark)

                    if not isReady then
                        do! Flow.sleep (TimeSpan.FromMilliseconds 10.)
                        return! untilReady ()
                }

                let! outcome =
                    shell $"trap 'touch {stopped}; exit 0' TERM; touch {ready}; while :; do sleep 0.05; done"
                    |> Process.stopGracefully [ StopRequest.Terminate, TimeSpan.FromSeconds 20. ]
                    |> Process.whileRunning (untilReady () |> Flow.bind (fun () -> Flow.fail TooDark)) ServerFailed
                    |> Flow.exit

                let! askedToStop = FileSystem.fileExists stopped
                return (outcome: Exit<unit, PhotoError>), askedToStop
            }

            let result =
                Files.temporaryDirectory "axial-while-running" |> Flow.bind checking |> Flow.scoped |> run

            Assert.Equal(Exit.Success(Exit.Failure(Cause.Fail TooDark), true), result)

    [<Fact>]
    let ``an interruption stays an interruption and stops both`` () = task {
        if not (OperatingSystem.IsWindows()) then
            let started = TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)
            let working = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            use stop = new CancellationTokenSource()
            let work: Flow<WhileRunningEnv, PhotoError, unit> =
                Flow.delay (fun () -> working.TrySetResult() |> ignore; Flow.never)
            let running =
                (shell "exec sleep 60"
                 |> Process.onStarted (fun handle ->
                     Flow.delay (fun () -> started.TrySetResult handle.ProcessId |> ignore; Flow.succeed ()))
                 |> Process.whileRunning work ServerFailed)
                    .StartAsTask(live (), stop.Token)

            let! processId = started.Task.WaitAsync(TimeSpan.FromSeconds 10.)
            do! working.Task.WaitAsync(TimeSpan.FromSeconds 10.)
            stop.Cancel()
            let! outcome = running.WaitAsync(TimeSpan.FromSeconds 10.)
            Assert.Equal((Exit.Failure Cause.Interrupt: Exit<unit, PhotoError>), outcome)
            Assert.False(isRunning processId)
    }

    [<Fact>]
    let ``only the end of the program's output is kept`` () =
        if not (OperatingSystem.IsWindows()) then
            let work: Flow<WhileRunningEnv, PhotoError, unit> = Flow.never

            match shell "head -c 200000 /dev/zero | tr '\\0' x; echo end" |> Process.whileRunning work ServerFailed |> run with
            | Exit.Failure(Cause.Fail(ServerFailed(ProcessError.StageFailed failure))) ->
                Assert.Equal(65536, failure.Result.StdOutCapture.Bytes.Length)
                Assert.True failure.Result.StdOutTruncated
                Assert.EndsWith("xend\n", failure.Result.StdOut)
            | other -> failwithf "Expected StageFailed, got %A" other

    [<Fact>]
    let ``a test process that stays running lets the work finish`` () =
        let host = ProcessHostEnvironment.test ()
        host.Process.StaysRunning <- true

        let outcome =
            Process.commandArgs "camera-server" [ "--port"; "9000" ]
            |> Process.whileRunning (Flow.succeed "photo": Flow<_, PhotoError, _>) ServerFailed
            |> Flow.run host.Environment

        Assert.Equal(Exit.Success "photo", outcome)
        Assert.Equal(1, host.Process.RunSpecs.Count)

    [<Fact>]
    let ``the error says that the program ended`` () =
        let host = ProcessHostEnvironment.test ()
        host.Process.RunHandler <- fun _ -> TestProcess.Result(0, "")

        match
            Process.commandArgs "camera-server" []
            |> Process.whileRunning (Flow.never: Flow<_, PhotoError, unit>) ServerFailed
            |> Flow.run host.Environment
        with
        | Exit.Failure(Cause.Fail(ServerFailed error)) -> Assert.Equal("Stage 0 (camera-server) exited with code 0.", error.ToString())
        | other -> failwithf "Expected the program's end, got %A" other
