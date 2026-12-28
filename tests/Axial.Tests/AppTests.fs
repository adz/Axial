namespace Axial.Tests

open System
open System.Diagnostics
open System.Threading
open System.Threading.Tasks
open Axial
open Swensen.Unquote
open Xunit

type AppShutdownTests() =
    [<Fact>]
    member _.``stop from a single threaded context runs release without pumping`` () =
        let previous = SynchronizationContext.Current
        SynchronizationContext.SetSynchronizationContext(SynchronizationContext())
        try
            let started = new ManualResetEventSlim()
            let released = new ManualResetEventSlim()
            let application : Flow<unit, string, unit> =
                flow {
                    do! Flow.scopeFinalizer (Flow.delay (fun () -> released.Set(); Flow.succeed ()))
                    started.Set()
                    return! Flow.never
                }
            let running = App.start () application
            test <@ started.Wait(TimeSpan.FromSeconds 2.) @>
            let elapsed = Stopwatch.StartNew()
            test <@ running.StopAndWait(TimeSpan.FromSeconds 5.) @>
            test <@ released.IsSet @>
            test <@ elapsed.Elapsed < TimeSpan.FromSeconds 3. @>
        finally
            SynchronizationContext.SetSynchronizationContext(previous)

    [<Fact>]
    member _.``root synchronous prefix runs on another thread`` () =
        let caller = Thread.CurrentThread.ManagedThreadId
        let started = TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)
        let application : Flow<unit, string, unit> =
            flow {
                started.TrySetResult(Thread.CurrentThread.ManagedThreadId) |> ignore
                return! Flow.never
            }
        let running = App.start () application
        test <@ started.Task.Wait(TimeSpan.FromSeconds 2.) @>
        test <@ started.Task.Result <> caller @>
        test <@ running.StopAndWait(TimeSpan.FromSeconds 5.) @>

    [<Fact>]
    member _.``stop timeout includes unfinished release`` () =
        let started = new ManualResetEventSlim()
        let releaseGate = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let application : Flow<unit, string, unit> =
            flow {
                do! Flow.scopeFinalizer (Flow.fromTask (fun _ -> releaseGate.Task))
                started.Set()
                return! Flow.never
            }
        let running = App.start () application
        test <@ started.Wait(TimeSpan.FromSeconds 2.) @>
        let elapsed = Stopwatch.StartNew()
        let settled = running.StopAndWait(TimeSpan.FromMilliseconds 200.)
        test <@ not settled @>
        test <@ elapsed.Elapsed >= TimeSpan.FromMilliseconds 150. @>
        test <@ elapsed.Elapsed < TimeSpan.FromSeconds 3. @>
        releaseGate.SetResult()
        test <@ running.StopAndWait(TimeSpan.FromSeconds 5.) @>

module AppTests =
    [<Fact>]
    let ``startWith defect returns promptly with original exception`` () =
        let defect = InvalidOperationException("build died")
        let build : Flow<unit, string, int> = Flow.die defect
        let task = App.startWith () build |> Async.StartAsTask
        try task.Wait(TimeSpan.FromSeconds 2.) |> ignore with :? AggregateException -> ()
        test <@ task.IsCompleted @>
        let error = Assert.Throws<InvalidOperationException>(fun () -> task.GetAwaiter().GetResult() |> ignore)
        test <@ obj.ReferenceEquals(error, defect) @>

    [<Fact>]
    let ``startWith interruption returns promptly`` () =
        let build : Flow<unit, string, int> = Flow.fromAsync (async {
            return raise (OperationCanceledException("interrupted"))
        })
        let task = App.startWith () build |> Async.StartAsTask
        try task.Wait(TimeSpan.FromSeconds 2.) |> ignore with :? AggregateException -> ()
        test <@ task.IsCompleted @>
        Assert.ThrowsAny<OperationCanceledException>(fun () -> task.GetAwaiter().GetResult() |> ignore) |> ignore

    [<Fact>]
    let ``startWith caller cancellation waits for finalizer`` () =
        use source = new CancellationTokenSource()
        let entered = new ManualResetEventSlim()
        let released = new ManualResetEventSlim()
        let build : Flow<unit, string, int> = flow {
            do! Flow.scopeFinalizer (Flow.delay (fun () -> released.Set(); Flow.succeed ()))
            entered.Set()
            return! Flow.never
        }
        let task = Async.StartAsTask(App.startWith () build, cancellationToken = source.Token)
        test <@ entered.Wait(TimeSpan.FromSeconds 2.) @>
        source.Cancel()
        try task.Wait(TimeSpan.FromSeconds 2.) |> ignore with :? AggregateException -> ()
        test <@ task.IsCompleted @>
        test <@ released.IsSet @>

    // The caller cancels at a slightly different moment each round, from before startWith listens for it to after the
    // services are published. The app must stop, or its handle must reach the caller.
    [<Fact>]
    let ``startWith never leaves an app running that the caller cannot stop`` () =
        let left = ResizeArray<int>()

        for round in 1..3000 do
            use source = new CancellationTokenSource()
            use released = new ManualResetEventSlim()

            let build : Flow<unit, string, unit> =
                flow {
                    do! Flow.scopeFinalizer (Flow.delay (fun () -> released.Set(); Flow.succeed ()))
                    Thread.SpinWait(round % 300)
                    source.Cancel()
                }

            let task = Async.StartAsTask(App.startWith () build, cancellationToken = source.Token)
            let handed = try (match task.GetAwaiter().GetResult() with Ok(running, ()) -> Some running | Error _ -> None) with :? OperationCanceledException -> None
            handed |> Option.iter (fun running -> running.StopAndWait(TimeSpan.FromSeconds 5.) |> ignore)
            if not (released.Wait(TimeSpan.FromMilliseconds 200.)) then left.Add round

            if left.Count >= 5 then failwith $"Apps left running in rounds {List.ofSeq left}"

        test <@ left.Count = 0 @>

    [<Fact>]
    let ``startWith cancellation before publication still stops the app and cancels the caller`` () =
        use source = new CancellationTokenSource()
        let released = new ManualResetEventSlim()
        let build : Flow<unit, string, int> = flow {
            do! Flow.scopeFinalizer (Flow.delay (fun () -> released.Set(); Flow.succeed ()))
            do! Flow.fromAsync (async {
                source.Cancel()
                return ()
            })
            return 7
        }
        let task = Async.StartAsTask(App.startWith () build, cancellationToken = source.Token)
        Assert.ThrowsAny<OperationCanceledException>(fun () -> task.GetAwaiter().GetResult() |> ignore) |> ignore
        test <@ task.IsCompleted @>
        test <@ released.IsSet @>

    [<Fact>]
    let ``startWith keeps cache lookups alive after publishing`` () =
        let environment = ()
        let build = Cache.make (fun key -> Flow.succeed (key + 1))
        let running, cache =
            match App.startWith environment build |> Async.RunSynchronously with
            | Ok value -> value
            | Error _ -> failwith "build failed"
        let result = Cache.get 41 cache |> Flow.run environment
        test <@ result = Exit.Success 42 @>
        test <@ running.StopAndWait(TimeSpan.FromSeconds 5.) @>

    [<Fact>]
    let ``startWith stop waits for build finalizer`` () =
        let released = new ManualResetEventSlim()
        let build : Flow<unit, string, int> = flow {
            do! Flow.scopeFinalizer (Flow.delay (fun () -> released.Set(); Flow.succeed ()))
            return 7
        }
        let running, value = App.startWith () build |> Async.RunSynchronously |> function Ok value -> value | Error _ -> failwith "build failed"
        test <@ value = 7 @>
        test <@ not released.IsSet @>
        test <@ running.StopAndWait(TimeSpan.FromSeconds 5.) @>
        test <@ released.IsSet @>

    [<Fact>]
    let ``startWith failure leaves no running scope`` () =
        let released = new ManualResetEventSlim()
        let build : Flow<unit, string, int> = flow {
            do! Flow.scopeFinalizer (Flow.delay (fun () -> released.Set(); Flow.succeed ()))
            return! Flow.fail "failed"
        }
        let result = App.startWith () build |> Async.RunSynchronously
        test <@ Result.isError result @>
        test <@ released.IsSet @>

    [<Fact>]
    let ``startWith handles own independent scopes`` () =
        let build : Flow<unit, string, unit> = Flow.succeed ()
        let first, _ = App.startWith () build |> Async.RunSynchronously |> function Ok value -> value | Error _ -> failwith "build failed"
        let second, _ = App.startWith () build |> Async.RunSynchronously |> function Ok value -> value | Error _ -> failwith "build failed"
        test <@ first.StopAndWait(TimeSpan.FromSeconds 5.) @>
        test <@ second.Status = AppStatus.Running @>
        test <@ second.StopAndWait(TimeSpan.FromSeconds 5.) @>

    [<Fact>]
    let ``App start exposes completion and completed status`` () =
        let running = App.start "environment" (Flow.envWith (fun value -> value.Length))

        let exit = running.Completion |> Async.RunSynchronously

        test <@ exit = Exit.Success 11 @>
        test <@ running.Status = AppStatus.Completed @>

    [<Fact>]
    let ``App stop interrupts once and waits for root finalizers`` () =
        let started = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let finalized = ResizeArray<bool>()

        let application : Flow<unit, string, unit> =
            flow {
                do!
                    Flow.scopeFinalizer (
                        Flow.cancellationToken
                        |> Flow.map (fun token -> finalized.Add token.IsCancellationRequested)
                    )
                started.TrySetResult() |> ignore
                do! Flow.sleep(TimeSpan.FromSeconds 30.0)
            }

        let running = App.start () application
        test <@ started.Task.Wait(TimeSpan.FromSeconds 2.0) @>

        let first = running.Stop() |> Async.StartAsTask
        let second = running.Stop() |> Async.StartAsTask
        Task.WaitAll [| first :> Task; second :> Task |]

        test <@ first.Result = Exit.Failure Cause.Interrupt @>
        test <@ second.Result = first.Result @>
        // The release runs without interruption, even though stopping interrupted the application.
        test <@ List.ofSeq finalized = [ false ] @>
        test <@ running.Status = AppStatus.Completed @>

    [<Fact>]
    let ``App external cancellation requests stop`` () =
        use cancellationSource = new CancellationTokenSource()

        let running =
            (Flow.sleep(TimeSpan.FromSeconds 30.0) : Flow<unit, string, unit>)
            |> App.startWithCancellation cancellationSource.Token ()

        cancellationSource.Cancel()
        let exit = running.Completion |> Async.RunSynchronously

        test <@ exit = Exit.Failure Cause.Interrupt @>
        test <@ running.Status = AppStatus.Completed @>

    [<Fact>]
    let ``App run preserves typed failure`` () =
        let exit =
            (Flow.fail "configuration failed" : Flow<int, string, unit>)
            |> App.run 42
            |> Async.RunSynchronously

        test <@ exit = Exit.Failure(Cause.Fail "configuration failed") @>
