namespace Axial.Tests

open System
open System.Text
open System.Threading
open System.Threading.Tasks
open Axial
open Axial.Process
open Axial.Process.DSL
open Axial
open Xunit

module ProcessStreamingTests =
    [<Fact>]
    let ``stream deadline guard preserves a defect that races runtime cancellation`` () =
        use cancellation = new CancellationTokenSource()
        cancellation.Cancel()
        let defect = InvalidOperationException "deadline wait defect"

        match Process.classifyDeadlineWaitFailure cancellation.Token defect with
        | Cause.Die error -> Assert.Same(defect, error)
        | other -> failwithf "Expected racing defect, got %A" other

        let canceled = OperationCanceledException(cancellation.Token)
        Assert.Equal(Cause.Interrupt, Process.classifyDeadlineWaitFailure cancellation.Token canceled)

    let private succeeded =
        function
        | Exit.Success value -> value
        | failure -> failwithf "Expected success, got %A" failure

    let private completed =
        function
        | ProcessCompletion.Completed result -> result
        | ProcessCompletion.StoppedEarly -> failwith "Expected full completion"

    let private tooLarge stage channel limit outcome =
        match outcome with
        | Exit.Failure(Cause.Fail(ProcessError.OutputTooLarge error)) ->
            Assert.Equal(stage, error.Stage)
            Assert.Equal(channel, error.Channel)
            Assert.Equal(limit, error.Limit)
            Assert.NotEmpty(error.Command)
        | other -> failwithf "Expected OutputTooLarge, got %A" other

    /// .NET hangs when a pipe is disposed while a first read or write on it begins. A child that exits without reading
    /// its input makes the run close that pipe at just that moment.
    [<Fact>]
    let ``a program that exits without reading its input never leaves the run waiting`` () = task {
        let input = String('x', 3_000_000)
        let once = Process.commandArgs "/bin/sh" [ "-c"; "exit 0" ] |> Process.stdinFromText input |> toFlow |> Flow.ignore
        let lane = List.replicate 150 once |> Flow.sequence |> Flow.ignore
        let host =
            { new IHasProcess with
                member _.Process =
                    Process.live Axial.FileSystem.FileSystem.live Axial.Console.Console.live
            }
        let all = List.replicate 8 lane |> Flow.sequencePar |> Flow.ignore
        // The deadline is outside the runtime: a run that never ends would keep one inside it waiting too.
        let! outcome = all.StartAsTask(host, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds 60.0)
        Assert.Equal(Exit.Success (), outcome)
    }

    /// Waits, through the process service, until the process with this id has exited (gone or a zombie), and fails
    /// after ten seconds. Tests use it to fail a consumer only once a child has really ended.
    let private untilExited (pid: string) =
        let rec poll attempt =
            flow {
                let! result = shText $"ps -o stat= -p {pid} || true" |> toFlow |> Flow.mapError string
                let state = result.StdOut.Trim()
                if state = "" || state.StartsWith "Z" then return ()
                elif attempt >= 1000 then return! Flow.fail $"process {pid} still running"
                else
                    do! Flow.sleep (TimeSpan.FromMilliseconds 10.0)
                    return! poll (attempt + 1)
            }
        poll 0

    [<Fact>]
    let ``OutputTooLarge terminates unbounded batch stdout`` () =
        let started = Diagnostics.Stopwatch.StartNew()
        shText "yes" |> maxOutputBytes (Some 65536L) None |> Process.tryRun
        |> tooLarge 0 OutputChannel.StdOut 65536L
        Assert.True(started.Elapsed < TimeSpan.FromSeconds 10.)

    [<Fact>]
    let ``OutputTooLarge limits stderr independently in streaming`` () =
        shText "head -c 100000 /dev/zero >&2"
        |> maxOutputBytes (Some 1L) (Some 65536L)
        |> streamStdoutLines
        |> ProcessStream.runDrain
        |> Process.tryRun
        |> tooLarge 0 OutputChannel.StdErr 65536L

    [<Fact>]
    let ``OutputTooLarge preserves output below cap`` () =
        let result =
            shText "printf hello; printf error >&2"
            |> maxOutputBytes (Some 5L) (Some 5L)
            |> Process.tryRun |> succeeded
        Assert.Equal("hello", result.StdOut)
        Assert.Equal("error", result.StdErr)

    [<Fact>]
    let ``OutputTooLarge kills a pipeline when stage zero overflows`` () =
        shText "yes" |> pipeTo (shText "cat >/dev/null; sleep 30")
        |> maxOutputBytes (Some 65536L) None
        |> Process.tryRun
        |> tooLarge 0 OutputChannel.StdOut 65536L

    [<Fact>]
    let ``orphan holding output pipe cannot block cap failure`` () =
        let marker = $"axial-orphan-{Guid.NewGuid():N}"
        let work = Task.Run(fun () ->
            shText $"sh -c 'yes {marker}' & exit 0"
            |> maxOutputBytes (Some 65536L) None
            |> Process.tryRun)
        Assert.True(work.Wait(TimeSpan.FromSeconds 10.), "Output drain hung after parent exited")
        tooLarge 0 OutputChannel.StdOut 65536L work.Result
        // The grandchild that held the pipe must not outlive the run.
        let survivors () =
            Diagnostics.Process.GetProcessesByName "yes"
            |> Array.filter (fun proc ->
                try IO.File.ReadAllText($"/proc/{proc.Id}/cmdline").Contains marker with _ -> false)
        Threading.SpinWait.SpinUntil((fun () -> survivors().Length = 0), TimeSpan.FromSeconds 5.) |> ignore
        Assert.Empty(survivors ())

    [<Fact>]
    let ``nonzero exit does not conceal buffered output overflow`` () =
        shText "head -c 200000 /dev/zero; exit 3"
        |> maxOutputBytes (Some 65536L) None
        |> Process.tryRun
        |> tooLarge 0 OutputChannel.StdOut 65536L

    [<Fact>]
    let ``an exit before the output is read does not conceal an overflow`` () =
        // The background writer starts only once the shell has exited and been reaped, so the run has seen the exit
        // before any output arrives.
        shText "{ while kill -0 $$ 2>/dev/null; do sleep 0.01; done; head -c 200000 /dev/zero; } & exit 3"
        |> maxOutputBytes (Some 65536L) None
        |> Process.tryRun
        |> tooLarge 0 OutputChannel.StdOut 65536L

    [<Theory>]
    [<InlineData(false, false)>]
    [<InlineData(true, false)>]
    [<InlineData(false, true)>]
    [<InlineData(true, true)>]
    let ``a failing exit keeps all the output the process wrote`` stderr capped =
        let redirect = if stderr then " >&2" else ""
        let cap = if capped then Some 65536L else None
        // The background writer starts only once the shell has exited and been reaped, so the run has seen the exit
        // before any output arrives.
        let script = $"{{ while kill -0 $$ 2>/dev/null; do sleep 0.01; done; head -c 60000 /dev/zero{redirect}; }} & exit 3"
        match shText script |> maxOutputBytes cap cap |> Process.tryRun with
        | Exit.Failure(Cause.Fail(ProcessError.StageFailed failure)) ->
            let capture = if stderr then failure.Result.StdErrCapture else failure.Result.StdOutCapture
            Assert.Equal(3, failure.Stage.ExitCode)
            Assert.Equal(60000, capture.Bytes.Length)
            Assert.False(capture.Truncated)
        | other -> failwithf "Expected StageFailed, got %A" other

    [<Theory>]
    [<InlineData(false, 64)>]
    [<InlineData(true, 64)>]
    let ``byte caps accept exactly the limit and reject one more`` stderr limit =
        let command count =
            shText (sprintf "head -c %d /dev/zero%s" count (if stderr then " >&2" else ""))
            |> maxOutputBytes (if stderr then None else Some(int64 limit)) (if stderr then Some(int64 limit) else None)
        command limit |> Process.tryRun |> succeeded |> ignore
        command (limit + 1) |> Process.tryRun
        |> tooLarge 0 (if stderr then OutputChannel.StdErr else OutputChannel.StdOut) (int64 limit)

    [<Fact>]
    let ``inherited channel cannot have a cap`` () =
        Assert.Throws<ArgumentException>(fun () ->
            shText "true" |> stdoutToInheritHandles |> maxOutputBytes (Some 1L) None |> ignore)
        |> ignore

    [<Fact>]
    let ``batch and streaming resolve distinct capture defaults`` () =
        let command = shText "head -c 70000 /dev/zero; head -c 70000 /dev/zero >&2"
        let batch = command |> Process.tryRun |> succeeded
        Assert.Equal(70000, batch.StdOutCapture.Bytes.Length)
        Assert.Equal(65536, batch.StdErrCapture.Bytes.Length)
        Assert.True(batch.StdErrTruncated)

        let finish =
            command
            |> streamStdout
            |> ProcessStream.runDrain
            |> Process.tryRun
            |> succeeded
            |> completed

        Assert.Equal(65536, finish.StdOutCapture.Bytes.Length)
        Assert.Equal(65536, finish.StdErrCapture.Bytes.Length)
        Assert.True(finish.StdOutTruncated)

    [<Fact>]
    let ``capture helpers only affect their named channel and explicit settings win`` () =
        let command =
            shText "printf output; printf diagnostic >&2"
            |> captureNothing
            |> captureStderrAll

        let result =
            command
            |> streamStdoutLines
            |> ProcessStream.runCollect
            |> Process.tryRun
            |> succeeded

        let values, finish = result
        Assert.Equal<string list>([ "output" ], values)
        let captured = completed finish
        Assert.Equal("", captured.StdOut)
        Assert.True(captured.StdOutTruncated)
        Assert.Equal("diagnostic", captured.StdErr)

        let full =
            command
            |> captureAll
            |> streamStdoutLines
            |> ProcessStream.runDrain
            |> Process.tryRun
            |> succeeded
            |> completed

        Assert.Equal("output", full.StdOut)

    [<Fact>]
    let ``line framing ends lines at LF CRLF and a bare CR and keeps blank lines and final text`` () =
        let values, finish =
            shText "printf 'one\r\n\nthree\rfour\nlast'"
            |> streamStdoutLines
            |> ProcessStream.runCollect
            |> Process.tryRun
            |> succeeded

        Assert.Equal<string list>([ "one"; ""; "three"; "four"; "last" ], values)
        completed finish |> ignore

    let private linesWithEndings source =
        let values, finish =
            source
            |> framing OutputFraming.Lines
            |> streamOutputs
            |> ProcessStream.runCollect
            |> Process.tryRun
            |> succeeded
        completed finish |> ignore
        values |> List.map (fun (output: ProcessOutput) -> output.Text, output.Ending)

    let private rebuild (lines: (string * LineEnding option) list) =
        lines
        |> List.map (fun (text, ending) ->
            match ending with
            | Some LineEnding.Lf -> text + "\n"
            | Some LineEnding.CrLf -> text + "\r\n"
            | Some LineEnding.Cr -> text + "\r"
            | Some LineEnding.EndOfOutput | None -> text)
        |> String.concat ""

    [<Fact>]
    let ``each line says how it ended so redrawn progress is told apart and the output rebuilds exactly`` () =
        // The shape of git --progress on stderr: a counter redrawn with bare CRs, finished with LF.
        let lines = linesWithEndings (shText "printf 'Counting: 1%%\rCounting: 50%%\rdone.\nnext\r\n\rlast' >&2")
        Assert.Equal<(string * LineEnding option) list>(
            [ "Counting: 1%", Some LineEnding.Cr
              "Counting: 50%", Some LineEnding.Cr
              "done.", Some LineEnding.Lf
              "next", Some LineEnding.CrLf
              "", Some LineEnding.Cr
              "last", Some LineEnding.EndOfOutput ],
            lines)
        Assert.Equal("Counting: 1%\rCounting: 50%\rdone.\nnext\r\n\rlast", rebuild lines)

    [<Fact>]
    let ``a CR and LF that arrive in separate reads end one line`` () =
        let lines = linesWithEndings (shText "printf 'one\r'; sleep 0.2; printf '\ntwo\r'")
        Assert.Equal<(string * LineEnding option) list>([ "one", Some LineEnding.CrLf; "two", Some LineEnding.Cr ], lines)

    [<Fact>]
    let ``progress redrawn past the line limit is many short lines not one long one`` () =
        let values, _ =
            shText "for i in 1 2 3 4 5 6 7 8; do printf '12345678\r'; done; printf 'done\n'"
            |> maxLineLength 10
            |> streamStdoutLines
            |> ProcessStream.runCollect
            |> Process.tryRun
            |> succeeded
        Assert.Equal<string list>(List.replicate 8 "12345678" @ [ "done" ], values)

    [<Fact>]
    let ``chunks carry no line ending`` () =
        let values, _ =
            shText "printf 'a\rb\n'"
            |> streamStdout
            |> ProcessStream.runCollect
            |> Process.tryRun
            |> succeeded
        Assert.All(values, fun (output: ProcessOutput) -> Assert.Equal(None, output.Ending))
        Assert.Equal("a\rb\n", values |> List.map _.Text |> String.concat "")

    [<Fact>]
    let ``line limit counts UTF16 units and rejects unterminated lines`` () =
        let outcome =
            shText "printf abcd"
            |> maxLineLength 3
            |> streamStdoutLines
            |> ProcessStream.runCollect
            |> Process.tryRun

        match outcome with
        | Exit.Failure(Cause.Fail(ProcessError.LineTooLong error)) -> Assert.Equal(3, error.Limit)
        | other -> failwithf "Expected line limit failure, got %A" other

        let values, _ =
            shText "printf 'abc\r\n'"
            |> maxLineLength 3
            |> streamStdoutLines
            |> ProcessStream.runCollect
            |> Process.tryRun
            |> succeeded

        Assert.Equal<string list>([ "abc" ], values)

    [<Fact>]
    let ``merged output keeps original channel and stderr observation excludes it`` () =
        let values, finish =
            shText "printf out; printf err >&2"
            |> mergeStderr
            |> streamStdout
            |> ProcessStream.runCollect
            |> Process.tryRun
            |> succeeded

        Assert.True(
            values
            |> List.forall (fun output -> output.ObservedChannel = OutputChannel.StdOut)
        )

        Assert.True(
            values
            |> List.exists (fun output -> output.OriginalChannel = OutputChannel.StdErr)
        )

        Assert.Equal("", (completed finish).StdErr)

        let errors, _ =
            shText "printf err >&2"
            |> mergeStderr
            |> streamStderrLines
            |> ProcessStream.runCollect
            |> Process.tryRun
            |> succeeded

        Assert.Empty errors

    [<Fact>]
    let ``stream transforms preserve completion and are reusable`` () =
        let source =
            shText "printf '1\n2\n3\n'"
            |> streamStdoutLines
            |> ProcessStream.map Int32.Parse
            |> ProcessStream.filter (fun value -> value > 1)

        for _ in 1..2 do
            let sum, finish =
                source |> ProcessStream.runFold (+) 0 |> Process.tryRun |> succeeded

            Assert.Equal(5, sum)
            Assert.Equal(0, (completed finish).ExitCode)

        let values, finish =
            source
            |> ProcessStream.takeWhile (fun value -> value < 3)
            |> ProcessStream.runCollect
            |> Process.tryRun
            |> succeeded

        Assert.Equal<int list>([ 2 ], values)
        Assert.Equal(ProcessCompletion.StoppedEarly, finish)

    [<Fact>]
    let ``take zero never calls the process service`` () =
        let host = ProcessHostEnvironment.test ()

        let values, finish =
            cmd $"missing"
            |> streamStdoutLines
            |> ProcessStream.take 0
            |> ProcessStream.runCollect
            |> Process.tryRunWith host.Environment
            |> succeeded

        Assert.Empty values
        Assert.Equal(ProcessCompletion.StoppedEarly, finish)
        Assert.Empty host.Process.RunSpecs

    [<Fact>]
    let ``consumer typed errors stay distinct and generic outcome runner accepts them`` () =
        let outcome =
            shText "echo ready; sleep 30"
            |> streamStdoutLines
            |> ProcessStream.runForEachFlow (fun _ -> Flow.fail "consumer failed")
            |> Process.tryRun

        match outcome with
        | Exit.Failure(Cause.Fail(ProcessStreamError.ConsumerFailed error)) -> Assert.Equal("consumer failed", error)
        | other -> failwithf "Expected consumer error, got %A" other

    [<Fact>]
    let ``inline settings and env removal override defaults through composition`` () =
        let sourceDefaults =
            StageDefaults.empty
            |> StageDefaults.environment "A" "source"
            |> StageDefaults.timeout (TimeSpan.FromSeconds 4.)

        let destinationDefaults =
            StageDefaults.empty
            |> StageDefaults.environment "A" "destination"
            |> StageDefaults.environment "B" "value"

        let first =
            cmd $"true"
            |> env "A" "explicit"
            |> Process.ofCommand
            |> stageDefaults sourceDefaults

        let final =
            cmd $"true"
            |> Process.removeEnvironment "B"
            |> Process.withoutTimeout
            |> Process.ofCommand
            |> stageDefaults destinationDefaults

        let plan = first => final |> Process.plan
        Assert.Equal(Some "explicit", plan.Stages[0].Environment["A"])
        Assert.Equal(Some "destination", plan.Stages[1].Environment["A"])
        Assert.Equal(None, plan.Stages[1].Environment["B"])
        Assert.Equal(None, plan.Stages[1].Timeout)
        Assert.Equal(Some(TimeSpan.FromSeconds 4.), plan.Stages[0].Timeout)

    [<Fact>]
    let ``routing conflicts and disconnected fan in fail before launch`` () =
        Assert.Throws<ArgumentException>(fun () -> (cmd $"true" |> stdoutToDiscard) => cmd $"cat" |> ignore)
        |> ignore

        Assert.Throws<ArgumentException>(fun () -> cmd $"true" => (cmd $"cat" |> stdinFromText "conflict") |> ignore)
        |> ignore

        Assert.Throws<ArgumentException>(fun () -> (cmd $"true" |> stderrToDiscard) |> mergeStderr |> ignore)
        |> ignore

        let host = ProcessHostEnvironment.test ()

        let outcome =
            mergeStdout [ cmd $"true"; cmd $"true" ] |> Process.tryRunWith host.Environment

        match outcome with
        | Exit.Failure(Cause.Die _) -> ()
        | other -> failwithf "Expected invalid disconnected topology, got %A" other

        Assert.Empty host.Process.RunSpecs

    [<Fact>]
    let ``inheritance marks capture unavailable and explicit observation fails`` () =
        let command = cmd $"true" |> stdoutToInheritHandles
        let result = command |> Process.tryRun |> succeeded
        Assert.False(result.StdOutCaptureAvailable)
        let outcome = command |> streamStdout |> ProcessStream.runDrain |> Process.tryRun

        match outcome with
        | Exit.Failure(Cause.Fail(ProcessError.ObservationUnavailable _)) -> ()
        | other -> failwithf "Expected unavailable observation, got %A" other

    [<Fact>]
    let ``tryRunWith retains Exit while runWith returns the value`` () =
        let host = ProcessHostEnvironment.test ()
        host.Process.RunHandler <- fun _ -> TestProcess.Result(0, "")
        cmd $"true" |> Process.tryRunWith host.Environment |> succeeded |> ignore
        Assert.Single(host.Process.RunSpecs) |> ignore
        let batchPlan = host.Process.RunSpecs[0] |> Process.plan
        Assert.Equal(OutputRetention.All, batchPlan.Stages[0].StdOutCapture)
        let result = cmd $"true" |> Process.runWith host.Environment
        Assert.Equal(0, result.ExitCode)
        Assert.Equal(2, host.Process.RunSpecs.Count)
        let hostPlan = host.Process.RunSpecs[1] |> Process.plan
        Assert.Equal("discard", hostPlan.Stages[0].StdOut)
        Assert.Equal(OutputRetention.All, hostPlan.Stages[0].StdOutCapture)
        Assert.Equal(OutputRetention.Tail 65536, hostPlan.Stages[0].StdErrCapture)

    [<Fact>]
    let ``run returns values and raises a typed cause while tryRun retains Exit`` () =
        let success = cmd $"printf ready" |> Process.run
        Assert.Equal("ready", success.StdOut)
        let command = shText "exit 7"

        match command |> Process.tryRun with
        | Exit.Failure(Cause.Fail(ProcessError.StageFailed failure)) -> Assert.Equal(7, failure.Stage.ExitCode)
        | other -> failwithf "Expected typed failure, got %A" other

        let raised =
            Assert.Throws<ProcessRunException<ProcessError>>(fun () -> command |> Process.run |> ignore)

        match raised.Cause with
        | Cause.Fail(ProcessError.StageFailed failure) -> Assert.Equal(7, failure.Stage.ExitCode)
        | other -> failwithf "Expected typed failure, got %A" other

        let workflow: Flow<ProcessHostEnvironment, string, int> = Flow.fail "script failure"

        match workflow |> Process.tryRun with
        | Exit.Failure(Cause.Fail "script failure") -> ()
        | other -> failwithf "Expected Flow failure, got %A" other

        let raisedFlow =
            Assert.Throws<ProcessRunException<string>>(fun () -> workflow |> Process.run |> ignore)

        Assert.Equal(Cause.Fail "script failure", raisedFlow.Cause)

    [<Fact>]
    let ``overall deadline interrupts a slow final consumer and awaits cleanup`` () =
        task {
            use rescue = new System.Threading.CancellationTokenSource()

            let entered =
                System.Threading.Tasks.TaskCompletionSource<unit>(
                    System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
                )

            let stopped =
                System.Threading.Tasks.TaskCompletionSource<unit>(
                    System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
                )

            let action _ =
                Flow.fromAsync (
                    async {
                        entered.TrySetResult() |> ignore

                        try
                            // axial-note guessed-wait: keep the consumer suspended after entered so interruption must run the stopped finalizer.
                            do! Async.Sleep 30000
                        finally
                            stopped.TrySetResult() |> ignore
                    }
                )

            let running =
                shText "echo ready"
                |> overallTimeout (TimeSpan.FromMilliseconds 250.)
                |> streamStdoutLines
                |> ProcessStream.runForEachFlow action
                |> fun workflow -> workflow.StartAsTask(ProcessHostEnvironment.live, rescue.Token)

            try
                do! entered.Task.WaitAsync(TimeSpan.FromSeconds 3.)
                let! outcome = running.WaitAsync(TimeSpan.FromSeconds 3.)

                match outcome with
                | Exit.Failure(Cause.Fail(ProcessStreamError.ProcessFailed(ProcessError.OverallTimedOut _))) -> ()
                | other -> failwithf "Expected overall timeout, got %A" other

                Assert.True(stopped.Task.IsCompleted)
            finally
                rescue.Cancel()
        }

    [<Fact>]
    let ``per-stage timeout ends at native exit while callback remains active`` () =
        let values, finish =
            shText "echo ready"
            |> timeout (TimeSpan.FromMilliseconds 150.)
            |> streamStdoutLines
            |> ProcessStream.runFoldFlow
                (fun values item ->
                    Flow.fromAsync (
                        async {
                            // axial-note guessed-wait: simulate a slow fold consumer to exercise bounded output backpressure rather than wait for readiness.
                            do! Async.Sleep 250
                            return item :: values
                        }
                    ))
                []
            |> Process.tryRun
            |> succeeded

        Assert.Equal<string list>([ "ready" ], values)
        Assert.Equal(0, (completed finish).ExitCode)

    [<Fact>]
    let ``byte tails decode split Unicode and aggregate stderr remains bounded`` () =
        let unicode =
            Process.commandArgs "printf" [ "€" ]
            |> captureTail 2
            |> Process.tryRun
            |> succeeded

        Assert.Equal<byte array>([| 0x82uy; 0xacuy |], unicode.StdOutCapture.Bytes)
        Assert.True(unicode.StdOutTruncated)
        Assert.Contains("�", unicode.StdOut)
        let producer = shText "head -c 70000 /dev/zero >&2; printf ready"
        let second = shText "cat >/dev/null; head -c 70000 /dev/zero >&2; printf ready"
        let result = producer => second => cmd $"cat" |> Process.tryRun |> succeeded
        let plan = producer => second => cmd $"cat" |> Process.plan
        Assert.Equal(OutputRetention.Nothing, plan.Stages[0].StdOutCapture)
        Assert.Equal("pipe", plan.Stages[0].Provenance["stdout"])
        Assert.Equal(65536, result.StdErrCapture.Bytes.Length)
        Assert.True(result.StdErrTruncated)
        Assert.False(result.Stages[0].StdOutCapture.Available)
        Assert.Empty(result.Stages[0].StdOutCapture.Bytes)

    [<Fact>]
    let ``fan in forwards a bare CR as a line end so redrawn progress stays under the line limit`` () =
        let result =
            mergeStdout [ shText "printf 'a1\ra2\ra3\r\n'"; cmd $"true" ] |> maxLineLength 3
            => cmd $"cat"
            |> Process.tryRun
            |> succeeded
        Assert.Equal("a1\ra2\ra3\r\n", result.StdOut)

    [<Fact>]
    let ``fan in line limits apply to UTF16 characters instead of encoded bytes`` () =
        let outcome =
            mergeStdout [ shText "printf abcd"; cmd $"true" ] |> maxLineLength 3
            => cmd $"cat"
            |> Process.tryRun

        match outcome with
        | Exit.Failure(Cause.Fail(ProcessError.LineTooLong error)) -> Assert.Equal(0, error.Stage)
        | other -> failwithf "Expected producer line limit, got %A" other

    [<Fact>]
    let ``map final command validates identity and fresh writer decoders work across runs`` () =
        let specification = cmd $"printf hello" => cmd $"cat"

        Assert.Throws<ArgumentException>(fun () ->
            specification |> Process.mapFinalCommand (Process.arg "replacement") |> ignore)
        |> ignore

        let configured = specification |> Process.mapFinalCommand (Process.captureTail 2)
        let result = configured |> Process.tryRun |> succeeded
        Assert.Equal("lo", result.StdOut)
        let token = secret "token"
        let sensitive = cmd $"true" => cmd $"printf %%s {token}"

        let reconstructed =
            sensitive
            |> Process.mapFinalCommand (fun _ -> Process.commandArgs "printf" [ "%s"; "token" ])

        let rendered = Process.render reconstructed
        Assert.DoesNotContain("token", rendered)
        Assert.Contains("***", rendered)
        use writer = new System.IO.StringWriter()

        let command =
            Process.commandArgs "printf" [ "€" ]
            |> stdoutTo (Output.textWriter Encoding.UTF8 writer)

        for _ in 1..2 do
            command |> Process.tryRun |> succeeded |> ignore

        Assert.Equal("€€", writer.ToString())
        writer.Write("!")
        Assert.Equal("€€!", writer.ToString())

    [<Fact>]
    let ``Process stream cleanup does not observe a producer defect`` () =
        let host = ProcessHostEnvironment.test ()
        let defect = InvalidOperationException "producer defect"
        let unobserved = ResizeArray<exn>()
        host.Process.ExecuteHandler <- Some(fun _ _ -> Flow.die defect)
        let observer =
            { FiberObserver.none with
                OnUnobservedDefect = fun _ error -> unobserved.Add error }

        let outcome =
            shText "printf unused"
            |> streamStdoutLines
            |> ProcessStream.runDrain
            |> Flow.withFiberObserver observer
            |> Process.tryRunWith host.Environment

        match outcome with
        | Exit.Failure cause -> Assert.True(Cause.defects cause |> List.exists (fun error -> obj.ReferenceEquals(error, defect)))
        | other -> failwithf "Expected producer defect, got %A" other
        Assert.Empty unobserved

    [<Fact>]
    let ``early process stream stop reports subsequent producer defect`` () =
        let host = ProcessHostEnvironment.test ()
        let defect = InvalidOperationException "producer died after first line"
        let unobserved = ResizeArray<exn>()
        host.Process.ExecuteHandler <- Some(fun _ publish ->
            Flow.fromTask (fun token -> task {
                Async.Start(publish {
                    Stage = 0
                    ObservedChannel = OutputChannel.StdOut
                    OriginalChannel = OutputChannel.StdOut
                    Text = "first"
                    Timestamp = DateTimeOffset.UnixEpoch
                    Ending = Some LineEnding.Lf
                }, cancellationToken = token)
                try
                    do! Task.Delay(Timeout.Infinite, token)
                with :? OperationCanceledException -> ()
                return raise defect
            }))
        let observer =
            { FiberObserver.none with
                OnUnobservedDefect = fun _ error -> unobserved.Add error }

        let outcome =
            shText "printf unused"
            |> streamStdoutLines
            |> ProcessStream.take 1
            |> ProcessStream.runCollect
            |> Flow.withFiberObserver observer
            |> Process.tryRunWith host.Environment

        let values, completion = succeeded outcome
        Assert.Equal<string list>([ "first" ], values)
        Assert.Equal(ProcessCompletion.StoppedEarly, completion)
        Assert.Contains(unobserved, fun error -> obj.ReferenceEquals(error, defect))

    [<Fact>]
    let ``producer and consumer failures during the same published callback both survive`` () =
        let outcome =
            // The shell sleeps until the run, failing on the stderr overflow, kills it.
            shText "echo $$; head -c 100 /dev/zero >&2; sleep 30"
            |> maxOutputBytes None (Some 10L)
            |> streamStdoutLines
            |> ProcessStream.runForEachFlow (fun pid ->
                flow {
                    do! untilExited pid
                    // The run kills the shell first and records its own failure just after. Failing in between
                    // interrupts the run, and then there is only the consumer's failure.
                    do! Flow.sleep (TimeSpan.FromSeconds 1.0)
                    return! Flow.fail "consumer"
                })
            |> Process.tryRun

        match outcome with
        | Exit.Failure(Cause.Both(Cause.Fail(ProcessStreamError.ConsumerFailed "consumer"),
                                  Cause.Fail(ProcessStreamError.ProcessFailed(ProcessError.OutputTooLarge _)))) -> ()
        | other -> failwithf "Expected both observed failures, got %A" other

    [<Fact>]
    let ``a failing exit waits for its output to be consumed`` () =
        // The exit is not a failure of the run until its output has been delivered, as with a successful exit. A
        // consumer that fails on that output reports only its own failure.
        let outcome =
            shText "echo $$; exit 7"
            |> streamStdoutLines
            |> ProcessStream.runForEachFlow (fun pid ->
                flow {
                    do! untilExited pid
                    return! Flow.fail "consumer"
                })
            |> Process.tryRun

        match outcome with
        | Exit.Failure(Cause.Fail(ProcessStreamError.ConsumerFailed "consumer")) -> ()
        | other -> failwithf "Expected the consumer failure, got %A" other

    [<Fact>]
    let ``shell patterns route per-stage stderr append files tee and generated input`` () =
        let path = System.IO.Path.GetTempFileName()
        let diagnosticPath = System.IO.Path.GetTempFileName()

        try
            let first =
                shText "printf first; printf stage-error >&2" |> stderrToFile diagnosticPath

            let final = cmd $"cat" |> stdoutToFile path
            first => final |> Process.tryRun |> succeeded |> ignore
            Assert.Equal("first", System.IO.File.ReadAllText path)
            Assert.Equal("stage-error", System.IO.File.ReadAllText diagnosticPath)

            cmd $"printf second"
            |> stdoutToAppendFile path
            |> Process.tryRun
            |> succeeded
            |> ignore

            Assert.Equal("firstsecond", System.IO.File.ReadAllText path)

            shText "printf out; printf err >&2"
            |> stdoutToFile path
            |> mergeStderr
            |> Process.tryRun
            |> succeeded
            |> ignore

            let merged = System.IO.File.ReadAllText path
            Assert.Contains("out", merged)
            Assert.Contains("err", merged)

            cmd $"printf tee"
            |> stdoutTo (Output.tee [ Output.file path; Output.discard ])
            |> Process.tryRun
            |> succeeded
            |> ignore

            Assert.Equal("tee", System.IO.File.ReadAllText path)

            let generated =
                cmd $"cat"
                |> stdinFrom (
                    Input.flowStream (FlowStream.fromSeq [ Encoding.UTF8.GetBytes "one"; Encoding.UTF8.GetBytes "two" ])
                )
                |> Process.tryRun
                |> succeeded

            Assert.Equal("onetwo", generated.StdOut)

            let sequential =
                flow {
                    do!
                        shText "exit 7"
                        |> toFlow
                        |> Flow.map ignore
                        |> Flow.orElseWith (function
                            | ProcessError.StageFailed _ -> Flow.succeed ()
                            | error -> Flow.fail error)

                    return! cmd $"printf continued" |> toFlow
                }

            Assert.Equal("continued", (sequential |> Process.tryRun |> succeeded).StdOut)
        finally
            System.IO.File.Delete path
            System.IO.File.Delete diagnosticPath

    [<Fact>]
    let ``stage deadline is registered immediately after its own launch`` () =
        task {
            use cancellation = new System.Threading.CancellationTokenSource()

            let registered =
                System.Threading.Tasks.TaskCompletionSource<int>(
                    System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
                )

            let mutable utcReads = 0

            let clock = {
                new IClock with
                    member _.UtcNow() =
                        System.Threading.Interlocked.Increment(&utcReads) |> ignore
                        DateTimeOffset.UnixEpoch

                    member _.Elapsed() = TimeSpan.Zero

                    member _.Sleep(_, token) =
                        registered.TrySetResult(utcReads) |> ignore
                        System.Threading.Tasks.Task.Delay(System.Threading.Timeout.Infinite, token)
            }

            let processService =
                Process.live Axial.FileSystem.FileSystem.live Axial.Console.Console.live

            let host =
                ProcessHostEnvironment.ofParts processService Axial.Console.Console.live

            let running =
                (cmd $"sleep 30" |> timeout (TimeSpan.FromSeconds 5.)) => cmd $"cat"
                |> toFlow
                |> Flow.withClock clock
                |> fun workflow -> workflow.StartAsTask(host, cancellation.Token)

            try
                let! readsAtRegistration = registered.Task.WaitAsync(TimeSpan.FromSeconds 3.)
                Assert.Equal(2, readsAtRegistration)
            finally
                cancellation.Cancel()

            let! outcome = running.WaitAsync(TimeSpan.FromSeconds 3.)

            match outcome with
            | Exit.Failure Cause.Interrupt -> ()
            | other -> failwithf "Expected caller cancellation, got %A" other
        }

    [<Fact>]
    let ``file routing failures before launch stay in the IO error channel`` () =
        let missing =
            System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "axial-missing-" + System.Guid.NewGuid().ToString("N"),
                "output"
            )

        let outcome = cmd $"true" |> stdoutToFile missing |> Process.tryRun

        match outcome with
        | Exit.Failure(Cause.Fail(ProcessError.IoFailed _)) -> ()
        | other -> failwithf "Expected route IO failure, got %A" other

    // T28: a producer whose IProcess throws must publish its defect; before the fix the consumer waited forever.
    let private completesWithin (run: unit -> Exit<'value, ProcessError>) : Exit<'value, ProcessError> =
        let running = Task.Run(fun () -> run ())
        Assert.True(running.Wait(TimeSpan.FromSeconds 20.0), "The process stream did not finish; the producer defect was not published.")
        running.Result

    let private expectDie (message: string) (outcome: Exit<'value, ProcessError>) =
        match outcome with
        | Exit.Failure cause ->
            Assert.True(
                Cause.defects cause |> List.exists (fun error -> error.Message = message),
                $"Expected a defect with message {message}, got %A{cause}")
        | other -> failwithf "Expected a producer defect, got %A" other

    [<Fact>]
    let ``process stream over a TestProcess without RunHandler fails with the RunHandler message`` () =
        let host = ProcessHostEnvironment.test ()

        completesWithin (fun () ->
            shText "printf unused" |> streamStdoutLines |> ProcessStream.runDrain |> Process.tryRunWith host.Environment)
        |> expectDie "Configure TestProcess.RunHandler."

        completesWithin (fun () ->
            shText "printf unused" |> streamStdoutLines |> ProcessStream.runCollect |> Process.tryRunWith host.Environment)
        |> expectDie "Configure TestProcess.RunHandler."

    [<Fact>]
    let ``process stream over an IProcess whose Execute throws fails with that defect`` () =
        let host = ProcessHostEnvironment.test ()
        host.Process.ExecuteHandler <- Some(fun _ _ -> flow { return raise (InvalidOperationException "execute threw") })

        completesWithin (fun () ->
            shText "printf unused" |> streamStdoutLines |> ProcessStream.runDrain |> Process.tryRunWith host.Environment)
        |> expectDie "execute threw"

        host.Process.ExecuteHandler <- Some(fun _ _ -> Flow.delay (fun () -> raise (InvalidOperationException "execute threw")))

        completesWithin (fun () ->
            shText "printf unused" |> streamStdoutLines |> ProcessStream.runDrain |> Process.tryRunWith host.Environment)
        |> expectDie "execute threw"
