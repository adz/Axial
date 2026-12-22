namespace Axial.Tests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Axial
open Axial.Tests.TestSupport
open Swensen.Unquote
open Xunit

module WorkflowParallelTests =
    [<Fact>]
    let ``Flow: zipPar combines results concurrently`` () =
        let workflow =
            Flow.zipPar
                (flow { 
                    do! Flow.sleep (TimeSpan.FromMilliseconds 100.0)
                    return 1 
                })
                (flow { 
                    do! Flow.sleep (TimeSpan.FromMilliseconds 100.0)
                    return 2 
                })

        test <@ Flow.runSync () workflow = Exit.Success (1, 2) @>

    [<Fact>]
    let ``Flow: zipPar interrupts on failure`` () =
        let mutable executed = false
        let workflow =
            Flow.zipPar
                (flow { 
                    do! Flow.sleep (TimeSpan.FromMilliseconds 500.0)
                    executed <- true
                    return 1 
                })
                (Flow.fail "boom")

        let outcome = Flow.runSync () workflow
        test <@ outcome = Exit.Failure (Cause.Fail "boom") @>
        test <@ executed = false @>

    /// Completes only once every one of the given number of siblings has started.
    type private Meeting(siblings: int) =
        let mutable started = 0
        let all = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        member _.Arrive(value: 'value) : Flow<unit, string, 'value> =
            flow {
                if Interlocked.Increment(&started) = siblings then all.TrySetResult(()) |> ignore
                do! Flow.fromTask (fun token -> all.Task.WaitAsync token)
                return value
            }

    let private forever onInterrupt : Flow<unit, string, int> =
        Flow.fromTask (fun token -> task {
            try
                do! Task.Delay(Timeout.Infinite, token)
                return 0
            finally
                onInterrupt ()
        })

    [<Fact>]
    let ``flow: and! runs its siblings at the same time`` () =
        let two = Meeting 2
        let three = Meeting 3
        let five = Meeting 5

        let workflow : Flow<unit, string, int * string * int> =
            flow {
                let! a = two.Arrive 1
                and! b = two.Arrive "b"
                let! c = three.Arrive 1
                and! d = three.Arrive 2
                and! e = three.Arrive 3
                let! f = five.Arrive 1
                and! g = five.Arrive 2
                and! h = five.Arrive 3
                and! i = five.Arrive 4
                and! j = five.Arrive 5
                return a, b, c + d + e + f + g + h + i + j
            }

        let exit = workflow |> Flow.timeout (TimeSpan.FromSeconds 10.0) "not concurrent" |> Flow.runSync ()
        test <@ exit = Exit.Success(1, "b", 21) @>

    [<Fact>]
    let ``flow: and! accepts everything let! accepts, and the body may bind again`` () =
        let workflow : Flow<unit, string, int> =
            flow {
                let! a = Ok 1
                and! b = async { return 2 }
                and! c = Flow.ok 3
                let! d = Flow.ok 4
                return a + b + c + d
            }

        test <@ Flow.runSync () workflow = Exit.Success 10 @>

    [<Fact>]
    let ``flow: and! interrupts and awaits the siblings of the first failure`` () =
        for failing in 0..2 do
            let mutable interrupted = 0
            let stopped () = Interlocked.Increment(&interrupted) |> ignore

            let branch index =
                if index = failing then
                    Flow.sleep (TimeSpan.FromMilliseconds 20.0) |> Flow.bind (fun () -> Flow.fail "boom")
                else
                    forever stopped

            let workflow =
                flow {
                    let! a = branch 0
                    and! b = branch 1
                    and! c = branch 2
                    return a + b + c
                }

            let exit = Flow.runSync () workflow
            test <@ exit = Exit.Failure(Cause.Fail "boom") @>
            test <@ interrupted = 2 @>

    [<Fact>]
    let ``flow: and! drops a sibling's typed failure but keeps its defect`` () =
        let afterInterrupt (outcome: Flow<unit, string, int>) : Flow<unit, string, int> =
            forever ignore |> Flow.foldCauseFlow Flow.ok (fun _ -> outcome)

        let pair sibling : Flow<unit, string, int> =
            flow {
                let! a = Flow.fail "first"
                and! b = sibling
                return a + b
            }

        let bug = InvalidOperationException "bug"
        let typed = Flow.runSync () (pair (Flow.fail "second"))
        let defect = Flow.runSync () (pair (Flow.ofExit (Exit.Failure(Cause.Then(Cause.Fail "second", Cause.Die bug)))))
        let late = Flow.runSync () (pair (afterInterrupt (Flow.ofExit (Exit.Failure(Cause.Die bug)))))
        test <@ typed = Exit.Failure(Cause.Fail "first") @>

        for exit in [ defect; late ] do
            match exit with
            | Exit.Failure cause ->
                test <@ Cause.failures cause = [ "first" ] @>
                test <@ Cause.defects cause = [ bug :> exn ] @>
            | Exit.Success value -> failwith $"Expected a failure, got {value}"

    [<Fact>]
    let ``Flow: race returns first result and interrupts loser`` () =
        let loserStarted = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let mutable loserExecuted = false
        let workflow =
            Flow.race
                (flow {
                    do! Flow.fromTask (fun _ -> loserStarted.Task)
                    return 1
                })
                (flow {
                    loserStarted.TrySetResult(()) |> ignore
                    do! Flow.fromTask (fun token -> task { do! Task.Delay(Timeout.Infinite, token) })
                    loserExecuted <- true
                    return 2
                })

        test <@ Flow.runSync () workflow = Exit.Success 1 @>
        test <@ loserStarted.Task.IsCompletedSuccessfully @>
        test <@ loserExecuted = false @>

    [<Fact>]
    let ``traversePar keeps input order and never exceeds the bound`` () =
        let active = ref 0
        let peak = ref 0
        let gate = obj ()

        let work (value: int) : Flow<unit, string, int> =
            flow {
                lock gate (fun () ->
                    active.Value <- active.Value + 1
                    peak.Value <- max peak.Value active.Value)

                do! Flow.sleep (TimeSpan.FromMilliseconds(float (10 - value % 5)))
                lock gate (fun () -> active.Value <- active.Value - 1)
                return value * 10
            }

        let traversal = [ 1..20 ] |> Flow.traversePar (Parallelism.bounded 3) work

        test <@ Flow.runSync () traversal = Exit.Success [ for value in 1..20 -> value * 10 ] @>
        test <@ peak.Value <= 3 && peak.Value >= 2 @>
        // The flow value is a description: running it again starts from the first item.
        test <@ Flow.runSync () traversal = Exit.Success [ for value in 1..20 -> value * 10 ] @>

    [<Fact>]
    let ``traversePar fails fast and interrupts running siblings`` () =
        let interrupted = ref 0
        let started = ref 0

        let work (value: int) : Flow<unit, string, int> =
            flow {
                System.Threading.Interlocked.Increment(&started.contents) |> ignore

                if value = 2 then
                    do! Flow.sleep (TimeSpan.FromMilliseconds 20.0)
                    return! Flow.fail "boom"
                else
                    do!
                        Flow.sleep (TimeSpan.FromSeconds 30.0)
                        |> Flow.foldCauseFlow Flow.ok (fun cause ->
                            if Cause.isInterrupted cause then
                                System.Threading.Interlocked.Increment(&interrupted.contents) |> ignore

                            Flow.ofExit (Exit.Failure cause))

                    return value
            }

        let stopwatch = Diagnostics.Stopwatch.StartNew()
        let result = [ 1..10 ] |> Flow.traversePar (Parallelism.bounded 3) work |> Flow.runSync ()

        test <@ result = Exit.Failure(Cause.Fail "boom") @>
        test <@ stopwatch.Elapsed < TimeSpan.FromSeconds 10.0 @>
        test <@ started.Value = 3 @>
        test <@ interrupted.Value = 2 @>

    [<Fact>]
    let ``forEachPar runs every item and handles empty input`` () =
        let seen = System.Collections.Concurrent.ConcurrentBag<int>()

        let result =
            [ 1..50 ]
            |> Flow.forEachPar (Parallelism.bounded 4) (fun value -> Flow.delay (fun () -> seen.Add value; Flow.ok ()))
            |> Flow.runSync ()

        let empty : Exit<unit, string> = [] |> Flow.forEachPar (Parallelism.bounded 4) (fun (_: int) -> Flow.ok ()) |> Flow.runSync ()
        let emptyTraversal : Exit<int list, string> = [] |> Flow.traversePar (Parallelism.bounded 4) Flow.ok |> Flow.runSync ()

        test <@ result = Exit.Success () @>
        test <@ seen |> Seq.sort |> List.ofSeq = [ 1..50 ] @>
        test <@ empty = Exit.Success () @>
        test <@ emptyTraversal = Exit.Success [] @>

    [<Fact>]
    let ``Parallelism adaptive creates a fresh learner for every traversal run`` () =
        let caller = Thread.CurrentThread.ManagedThreadId
        let inlineRuns = ref 0
        let mapping value : Flow<unit, string, int> =
            Flow.delay (fun () ->
                if Thread.CurrentThread.ManagedThreadId = caller then
                    Interlocked.Increment(&inlineRuns.contents) |> ignore
                Thread.SpinWait 50_000
                Flow.ok value)
        let traversal = [ 1..4 ] |> Flow.traversePar (Parallelism.adaptive 1) mapping

        test <@ traversal.RunSynchronously(()) = Exit.Success [ 1..4 ] @>
        test <@ traversal.RunSynchronously(()) = Exit.Success [ 1..4 ] @>
        test <@ inlineRuns.Value = 6 @>

    [<Fact>]
    let ``sequenceParWith bounds work and applies its placement`` () =
        let active = ref 0
        let peak = ref 0
        let caller = Thread.CurrentThread.ManagedThreadId
        let callerRuns = ref 0
        let entered = ref 0
        let total = 8
        let operation value : Flow<unit, string, int> =
            Flow.delay (fun () ->
                if Thread.CurrentThread.ManagedThreadId = caller then
                    Interlocked.Increment(&callerRuns.contents) |> ignore
                let now = Interlocked.Increment(&active.contents)
                let mutable seen = peak.Value
                while now > seen && Interlocked.CompareExchange(&peak.contents, now, seen) <> seen do
                    seen <- peak.Value
                Interlocked.Increment(&entered.contents) |> ignore
                // Hold the slot until overlap is observed: two were active at once (peak is monotonic), or too few operations remain to ever overlap.
                TestSupport.waitUntil
                    (fun () -> Volatile.Read(&peak.contents) >= 2 || Volatile.Read(&entered.contents) >= total)
                    (TimeSpan.FromSeconds 10.)
                |> ignore
                Interlocked.Decrement(&active.contents) |> ignore
                Flow.ok value)
        let policy = Parallelism.bounded 2 |> Parallelism.runOn RunOn.ThreadPool
        let result = [ 1..total ] |> List.map operation |> Flow.sequenceParWith policy |> Flow.runSync ()

        test <@ result = Exit.Success [ 1..total ] @>
        test <@ peak.Value = 2 @>
        test <@ callerRuns.Value = 0 @>

    let private countingResource (acquired: int ref) (released: int ref) : Resource<unit, string, int> =
        Resource.create
            (Flow.delay (fun () -> Flow.ok (Interlocked.Increment(&acquired.contents))))
            (fun _ -> Flow.delay (fun () -> Interlocked.Increment(&released.contents) |> ignore; Flow.succeed ()))

    [<Fact>]
    let ``traverseParUsing gives each worker one resource and releases it`` () =
        let acquired = ref 0
        let released = ref 0
        let usedBy = System.Collections.Concurrent.ConcurrentDictionary<int, int>()

        let result =
            [ 1..30 ]
            |> Flow.traverseParUsing (Parallelism.bounded 3) (countingResource acquired released) (fun reader value ->
                flow {
                    usedBy.AddOrUpdate(reader, 1, (fun _ count -> count + 1)) |> ignore
                    do! Flow.sleep (TimeSpan.FromMilliseconds 2.0)
                    return value * 2
                })
            |> Flow.runSync ()

        test <@ result = Exit.Success [ for value in 1..30 -> value * 2 ] @>
        test <@ acquired.Value = 3 && released.Value = 3 @>
        test <@ usedBy.Values |> Seq.sum = 30 @>

    [<Fact>]
    let ``forEachParUsing releases every resource when a value fails`` () =
        let acquired = ref 0
        let released = ref 0

        let result =
            [ 1..20 ]
            |> Flow.forEachParUsing (Parallelism.bounded 4) (countingResource acquired released) (fun _ value ->
                if value = 5 then Flow.fail "bad value" else Flow.sleep (TimeSpan.FromMilliseconds 5.0))
            |> Flow.runSync ()

        test <@ result = Exit.Failure(Cause.Fail "bad value") @>
        test <@ acquired.Value >= 1 && acquired.Value <= 4 @>
        test <@ released.Value = acquired.Value @>

    [<Fact>]
    let ``mapFlowParUsing reuses at most the bound of resources`` () =
        let acquired = ref 0
        let released = ref 0

        let result =
            FlowStream.fromSeq [ 1..40 ]
            |> FlowStream.mapFlowParUsing (Parallelism.bounded 3) (countingResource acquired released) (fun _ value ->
                flow {
                    do! Flow.sleep (TimeSpan.FromMilliseconds 2.0)
                    return value
                })
            |> FlowStream.runCollect
            |> Flow.runSync ()

        test <@ match result with Exit.Success values -> List.sort values = [ 1..40 ] | _ -> false @>
        test <@ acquired.Value <= 3 && acquired.Value >= 1 @>
        test <@ released.Value = acquired.Value @>

    [<Fact>]
    let ``mapFlowParUsing returns a pooled resource when the mapper throws`` () =
        let acquired = ref 0
        let released = ref 0
        let mapperError = InvalidOperationException("mapper threw")

        let result =
            FlowStream.fromSeq [ 1..8 ]
            |> FlowStream.mapFlowParUsing (Parallelism.bounded 2) (countingResource acquired released) (fun _ value ->
                if value = 3 then
                    raise mapperError

                flow {
                    do! Flow.sleep (TimeSpan.FromMilliseconds 2.0)
                    return value
                })
            |> FlowStream.runCollect
            |> Flow.runSync ()

        test <@ match result with Exit.Failure(Cause.Die thrown) -> obj.ReferenceEquals(thrown, mapperError) | _ -> false @>
        test <@ released.Value = acquired.Value @>
        test <@ acquired.Value >= 1 @>
