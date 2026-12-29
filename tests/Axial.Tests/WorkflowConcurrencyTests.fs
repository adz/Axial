namespace Axial.Tests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Axial
open Axial.Tests.TestSupport
open Swensen.Unquote
open Xunit

module WorkflowConcurrencyTests =
    [<Fact>]
    let ``Deferred: await receives successful completion`` () =
        let workflow : Flow<unit, string, bool * int> =
            flow {
                let! deferred = Deferred.make<unit, string, int, _> ()
                let! fiber = Deferred.await deferred |> Flow.fork
                let! completed = Deferred.succeed 42 deferred
                let! value = Fiber.join fiber
                return completed, value
            }

        test <@ Flow.runSync () workflow = Exit.Success(true, 42) @>

    [<Fact>]
    let ``Deferred: completion is idempotent`` () =
        let workflow : Flow<unit, string, bool * bool * int> =
            flow {
                let! deferred = Deferred.make<unit, string, int, _> ()
                let! first = Deferred.succeed 1 deferred
                let! second = Deferred.fail "late" deferred
                let! value = Deferred.await deferred
                return first, second, value
            }

        test <@ Flow.runSync () workflow = Exit.Success(true, false, 1) @>

    [<Fact>]
    let ``Deferred: direct completion reports the winner to a synchronous callback`` () =
        let workflow : Flow<unit, string, bool * bool * int> =
            flow {
                let! deferred = Deferred.make<unit, string, int, _> ()
                let first = Deferred.succeedNow 42 deferred
                let late = Deferred.failNow "late" deferred
                let! value = Deferred.await deferred
                return first, late, value
            }

        test <@ Flow.runSync () workflow = Exit.Success(true, false, 42) @>

    [<Fact>]
    let ``Deferred: direct completion preserves every Exit shape`` () =
        let defect = InvalidOperationException("defect")

        let setup : Flow<unit, string, Deferred<string, int> list> =
            flow {
                let! completed = Deferred.make<unit, string, int, _> ()
                let! failed = Deferred.make<unit, string, int, _> ()
                let! died = Deferred.make<unit, string, int, _> ()
                let! interrupted = Deferred.make<unit, string, int, _> ()
                return [ completed; failed; died; interrupted ]
            }

        match Flow.runSync () setup with
        | Exit.Success [ completed; failed; died; interrupted ] ->
            test <@ Deferred.completeNow (Exit.Success 1) completed @>
            test <@ Deferred.failNow "failure" failed @>
            test <@ Deferred.dieNow defect died @>
            test <@ Deferred.interruptNow interrupted @>
            test <@ Flow.runSync () (Deferred.await completed) = Exit.Success 1 @>
            test <@ Flow.runSync () (Deferred.await failed) = Exit.Failure(Cause.Fail "failure") @>
            test <@ Flow.runSync () (Deferred.await died) = Exit.Failure(Cause.Die defect) @>
            test <@ Flow.runSync () (Deferred.await interrupted) = Exit.Failure Cause.Interrupt @>
        | other -> failwith $"Expected four deferreds, got {other}"

    [<Fact>]
    let ``Deferred: await preserves typed failure defect and interruption`` () =
        let typedFailure : Flow<unit, string, int> =
            flow {
                let! deferred = Deferred.make<unit, string, int, _> ()
                let! _ = Deferred.fail "boom" deferred
                return! Deferred.await deferred
            }

        let defect = InvalidOperationException("defect")

        let defective : Flow<unit, string, int> =
            flow {
                let! deferred = Deferred.make<unit, string, int, _> ()
                let! _ = Deferred.die defect deferred
                return! Deferred.await deferred
            }

        let interrupted : Flow<unit, string, int> =
            flow {
                let! deferred = Deferred.make<unit, string, int, _> ()
                let! _ = Deferred.interrupt deferred
                return! Deferred.await deferred
            }

        test <@ Flow.runSync () typedFailure = Exit.Failure(Cause.Fail "boom") @>
        test <@ Flow.runSync () defective = Exit.Failure(Cause.Die defect) @>
        test <@ Flow.runSync () interrupted = Exit.Failure Cause.Interrupt @>

    [<Fact>]
    let ``Deferred: await respects runtime cancellation`` () =
        use cts = new CancellationTokenSource()

        let workflow : Flow<unit, string, int> =
            flow {
                let! deferred = Deferred.make<unit, string, int, _> ()
                return! Deferred.await deferred
            }

        cts.Cancel()

        test <@ Flow.runSyncWithToken () cts.Token workflow = Exit.Failure Cause.Interrupt @>

    [<Fact>]
    let ``Deferred: await composes with race`` () =
        let workflow : Flow<unit, string, int> =
            flow {
                let! deferred = Deferred.make<unit, string, int, _> ()
                let! _ = Deferred.succeed 7 deferred

                return!
                    Flow.race
                        (Deferred.await deferred)
                        (flow {
                            do! Flow.sleep (TimeSpan.FromMilliseconds 100.0)
                            return 99
                        })
            }

        test <@ Flow.runSync () workflow = Exit.Success 7 @>

    [<Fact>]
    let ``Semaphore: withPermit serializes concurrent sections`` () =
        let gate = obj()
        let mutable active = 0
        let mutable maxActive = 0

        let enter () =
            lock gate (fun () ->
                active <- active + 1
                maxActive <- max maxActive active)

        let leave () =
            lock gate (fun () -> active <- active - 1)

        let workflow : Flow<unit, string, int> =
            flow {
                let! semaphore = Semaphore.make 1

                let protectedFlow =
                    Semaphore.withPermit semaphore (
                        flow {
                            enter ()
                            do! Flow.sleep (TimeSpan.FromMilliseconds 40.0)
                            leave ()
                        })

                let! left = Flow.fork protectedFlow
                let! right = Flow.fork protectedFlow
                do! Fiber.join left
                do! Fiber.join right
                return maxActive
            }

        test <@ Flow.runSync () workflow = Exit.Success 1 @>

    [<Fact>]
    let ``Semaphore: withPermit releases after typed failure and defect`` () =
        let semaphore =
            match Flow.runSync () (Semaphore.make 1) with
            | Exit.Success semaphore -> semaphore
            | other -> failwithf "Expected semaphore creation, got %A" other

        let afterTypedFailure : Flow<unit, string, string> =
            Semaphore.withPermit semaphore (Flow.fail "boom")
            |> Flow.orElseWith (fun error ->
                flow {
                    let! next = Semaphore.withPermit semaphore (Flow.succeed "next")
                    return $"{error}:{next}"
                })

        let defect = InvalidOperationException("defect")
        let afterDefect = Semaphore.withPermit semaphore (Flow.die defect)
        let afterDefectRelease = Semaphore.withPermit semaphore (Flow.succeed "released")

        test <@ Flow.runSync () afterTypedFailure = Exit.Success "boom:next" @>
        test <@ Flow.runSync () afterDefect = Exit.Failure(Cause.Die defect) @>
        test <@ Flow.runSync () afterDefectRelease = Exit.Success "released" @>

    [<Fact>]
    let ``Semaphore: make rejects non-positive permit counts`` () =
        let result : Exit<FlowSemaphore, string> =
            Flow.runSync () (Semaphore.make 0)

        match result with
        | Exit.Failure(Cause.Die(:? ArgumentOutOfRangeException as error)) ->
            test <@ error.ParamName = "permits" @>
        | other ->
            failwithf "Expected permit count defect, got %A" other

    [<Fact>]
    let ``Fiber: fork and join success`` () =
        let workflow : Flow<unit, string, int> =
            flow {
                let! (fiber: Fiber<string, int>) = Flow.ok 42 |> Flow.fork
                let! result = fiber |> Fiber.join
                return result
            }

        test <@ Flow.runSync () workflow = Exit.Success 42 @>

    [<Fact>]
    let ``Fiber: fork and join failure`` () =
        let workflow : Flow<unit, string, int> =
            flow {
                let! (fiber: Fiber<string, int>) = Flow.fail "boom" |> Flow.fork
                let! result = fiber |> Fiber.join
                return result
            }

        test <@ Flow.runSync () workflow = Exit.Failure (Cause.Fail "boom") @>

    [<Fact>]
    let ``Fiber: interrupt stops execution`` () =
        let mutable executed = false
        let workflow =
            flow {
                let! entered = Deferred.make ()
                let! (fiber: Fiber<string, int>) =
                    flow {
                        let! _ = Deferred.succeed () entered
                        do! Flow.never
                        executed <- true
                        return 42
                    }
                    |> Flow.fork

                do! Deferred.await entered
                let! exit = fiber |> Fiber.interrupt
                return exit
            }

        let outcome = Flow.runSync () workflow
        
        match outcome with
        | Exit.Success (Exit.Failure Cause.Interrupt) -> 
            test <@ executed = false @>
        | _ -> failwithf "Expected interrupted exit, got %A" outcome

    [<Fact>]
    let ``Semaphore: an interrupted waiter does not lose the permit`` () =
        let waitingCount (FlowSemaphore queue) () =
            Platform.lock queue.Gate (fun () -> queue.Waiters.Count)

        let attempt () : Flow<unit, string, bool> =
            flow {
                let! semaphore = Semaphore.make 1
                let! release = Deferred.make<unit, string, unit, _> ()
                let! held = Deferred.make<unit, string, unit, _> ()
                let holding = Deferred.succeed () held |> Flow.bind (fun _ -> Deferred.await release)
                let! holder = Semaphore.withPermit semaphore holding |> Flow.fork
                // Without this the waiter may be first, and then it never waits.
                do! Deferred.await held
                let! waiter = Semaphore.withPermit semaphore (Flow.succeed ()) |> Flow.fork

                let rec untilQueued remaining =
                    flow {
                        if waitingCount semaphore () = 0 && remaining > 0 then
                            do! Flow.sleep (TimeSpan.FromMilliseconds 1.0)
                            return! untilQueued (remaining - 1)
                    }

                do! untilQueued 5000
                // Race the interruption against the release that would grant the waiter its permit.
                let! _ = Flow.zipPar (Fiber.interrupt waiter) (Deferred.succeed () release)
                do! Fiber.join holder
                // The permit must be available again whichever side of the race won.
                return! Semaphore.withPermit semaphore (Flow.succeed true) |> Flow.timeoutToOk (TimeSpan.FromSeconds 5.0) false
            }

        let workflow = List.init 200 (fun _ -> attempt ()) |> Flow.sequence
        test <@ Flow.runSync () workflow |> Exit.map (List.forall id) = Exit.Success true @>

    [<Fact>]
    let ``Deferred: each run of make creates a new deferred`` () =
        let make = Deferred.make<unit, string, int, _> ()

        let workflow : Flow<unit, string, bool * bool> =
            flow {
                let! first = make
                let! second = make
                let! completedFirst = Deferred.succeed 1 first
                let! completedSecond = Deferred.succeed 2 second
                return completedFirst, completedSecond
            }

        test <@ Flow.runSync () workflow = Exit.Success(true, true) @>

    [<Fact>]
    let ``Fiber.awaitExit returns the exit without failing`` () =
        let workflow : Flow<unit, string, Exit<int, string> * Exit<int, string>> =
            flow {
                let! failing = Flow.fork (Flow.fail "boom")
                let! succeeding = Flow.fork (Flow.ok 7)
                let! failed = Fiber.awaitExit failing
                let! succeeded = Fiber.awaitExit succeeding
                return failed, succeeded
            }

        test <@ Flow.runSync () workflow = Exit.Success(Exit.Failure(Cause.Fail "boom"), Exit.Success 7) @>

    // Runs a flow with a limit kept outside Flow, so a wait that ignores interruption fails the test instead of hanging it.
    let private within (flow: Flow<unit, string, 'value>) : Exit<'value, string> option =
        let running = flow.StartAsTask((), CancellationToken.None)
        if running.Wait(TimeSpan.FromSeconds 10.0) then Some running.Result else None

    // Found by the T23 law scenario: a timeout around a scoped fork could not stop a flow waiting in Fiber.join. A
    // fiber forked inside the timeout follows the token outside it, so only the scope's close would interrupt the
    // child, and the scope could not close while the join ignored the timeout's interruption.
    [<Fact>]
    let ``A timeout stops a flow waiting in Fiber.join, and the fork's scope then interrupts the child`` () =
        let childInterrupted = ref false
        let workflow : Flow<unit, string, int option * bool> =
            flow {
                let! timedOut =
                    flow {
                        let! child =
                            (Flow.never : Flow<unit, string, int>)
                            |> Flow.onInterrupt (Flow.delay (fun () -> childInterrupted.Value <- true; Flow.ok ()))
                            |> Flow.fork
                        return! Fiber.join child
                    }
                    |> Flow.scoped
                    |> Flow.timeoutOption (TimeSpan.FromMilliseconds 20.0)
                return timedOut, childInterrupted.Value
            }

        test <@ within workflow = Some(Exit.Success(None, true)) @>

    [<Fact>]
    let ``Interrupting Fiber.awaitExit stops the wait, not the fiber`` () =
        let workflow : Flow<unit, string, int option * Exit<int, string>> =
            flow {
                let! release = Deferred.make<unit, string, unit, _> ()
                let! child =
                    flow {
                        do! Deferred.await release
                        return 7
                    }
                    |> Flow.fork
                let! gaveUp = Fiber.awaitExit child |> Flow.map (fun _ -> 0) |> Flow.timeoutOption (TimeSpan.FromMilliseconds 20.0)
                let! _ = Deferred.succeed () release
                let! later = Fiber.awaitExit child
                return gaveUp, later
            }

        test <@ within workflow = Some(Exit.Success(None, Exit.Success 7)) @>

    [<Fact>]
    let ``Fiber.poll reports None until the fiber settles`` () =
        let workflow : Flow<unit, string, Exit<unit, string> option * Exit<unit, string> option> =
            flow {
                let! gate = Deferred.make<unit, string, unit, _> ()
                let! fiber = Flow.fork (Deferred.await gate)
                let! before = Fiber.poll fiber
                let! _ = Deferred.succeed () gate
                let! _ = Fiber.awaitExit fiber
                let! after = Fiber.poll fiber
                return before, after
            }

        test <@ Flow.runSync () workflow = Exit.Success(None, Some(Exit.Success())) @>

    [<Fact>]
    let ``Fiber requestInterrupt returns before a blocking cancellation callback`` () =
        use callbackRelease = new ManualResetEventSlim(false)
        let callbackEntered = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let registered = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let requested = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let finish = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let work =
            Flow.fromTask (fun token -> task {
                use _registration = token.Register(fun () ->
                    callbackEntered.TrySetResult() |> ignore
                    callbackRelease.Wait())
                registered.TrySetResult() |> ignore
                // A delay on the same token can end first, and leaving this block then takes the callback back.
                do! callbackEntered.Task
                token.ThrowIfCancellationRequested()
            })

        let running =
            flow {
                let! fiber = Flow.fork work
                do! Flow.fromTask (fun _ -> registered.Task)
                do! Fiber.requestInterrupt fiber
                requested.TrySetResult() |> ignore
                do! Flow.fromTask (fun _ -> finish.Task)
                return! Fiber.awaitExit fiber
            }
            |> Flow.startTask ()

        // The callback blocks until it is released below, so these limits only end a hang, however busy the computer is.
        requested.Task.WaitAsync(TimeSpan.FromSeconds 30.0).Wait()
        callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds 30.0).Wait()
        test <@ not callbackRelease.IsSet @>
        callbackRelease.Set()
        finish.TrySetResult() |> ignore
        match running.WaitAsync(TimeSpan.FromSeconds 30.0).Result with
        | Exit.Success(Exit.Failure cause) -> test <@ Cause.isInterrupted cause @>
        | other -> failwithf "Expected interrupted fiber, got %A" other

    [<Fact>]
    let ``Fiber requestInterrupt reports throwing cancellation callbacks`` () =
        let observed = TaskCompletionSource<exn>(TaskCreationOptions.RunContinuationsAsynchronously)
        let registered = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let observer =
            { FiberObserver.none with
                OnUnobservedDefect = fun _ error -> observed.TrySetResult error |> ignore }
        let work =
            Flow.fromTask (fun token -> task {
                use _registration = token.Register(fun () -> raise (InvalidOperationException "callback failed"))
                registered.TrySetResult() |> ignore
                do! Task.Delay(Timeout.InfiniteTimeSpan, token)
            })
        let running =
            flow {
                let! fiber = Flow.fork work
                do! Flow.fromTask (fun _ -> registered.Task)
                do! Fiber.requestInterrupt fiber
                let! _ = Fiber.awaitExit fiber
                return ()
            }
            |> Flow.withFiberObserver observer
            |> Flow.startTask ()
        running.WaitAsync(TimeSpan.FromSeconds 3.0).Wait()
        let error = observed.Task.WaitAsync(TimeSpan.FromSeconds 3.0).Result
        test <@ error.Message = "callback failed" @>

    [<Fact>]
    let ``Fiber.interrupt returns the interrupted exit`` () =
        let workflow : Flow<unit, string, Exit<unit, string>> =
            flow {
                let! fiber = Flow.fork (Flow.sleep (TimeSpan.FromMinutes 1.0))
                return! Fiber.interrupt fiber
            }

        test <@ Flow.runSync () workflow = Exit.Success(Exit.Failure Cause.Interrupt) @>

    [<Fact>]
    let ``catchCancellation converts only cancellation the runtime did not request`` () =
        let selfCanceled : Exit<unit, string> =
            Flow.fromTask (fun _ -> Task.FromCanceled<unit>(CancellationToken(true)))
            |> Flow.catchCancellation (fun _ -> "library timeout")
            |> Flow.runSync ()

        use cts = new CancellationTokenSource(TimeSpan.FromMilliseconds 20.0)

        let requested : Exit<unit, string> =
            Flow.fromTask (fun token -> task { do! Task.Delay(Timeout.Infinite, token) })
            |> Flow.catchCancellation (fun _ -> "library timeout")
            |> Flow.runSyncWithToken () cts.Token

        test <@ selfCanceled = Exit.Failure(Cause.Fail "library timeout") @>
        test <@ requested = Exit.Failure Cause.Interrupt @>

    [<Fact>]
    let ``Blocking constructors run off the calling thread and classify failures`` () =
        let callerThread = Thread.CurrentThread.ManagedThreadId
        let blockingThread = ref callerThread

        let value =
            Flow.fromBlocking (fun _ ->
                blockingThread.Value <- Thread.CurrentThread.ManagedThreadId
                42)
            |> Flow.runSync ()

        let result : Exit<int, string> = Flow.fromBlockingResult (fun _ -> Error "rejected") |> Flow.runSync ()
        let defect : Exit<int, string> = Flow.fromBlocking (fun _ -> failwith "boom") |> Flow.runSync ()
        let attempted = Flow.attemptBlocking (fun _ -> failwith "boom") |> Flow.runSync ()

        test <@ value = Exit.Success 42 @>
        test <@ blockingThread.Value <> callerThread @>
        test <@ result = Exit.Failure(Cause.Fail "rejected") @>
        test <@ match defect with Exit.Failure(Cause.Die _) -> true | _ -> false @>
        test <@ match attempted with Exit.Failure(Cause.Fail _) -> true | _ -> false @>

    [<Fact>]
    let ``Blocking work runs to completion when interrupted and reports the interruption`` () =
        use cts = new CancellationTokenSource()
        use started = new ManualResetEventSlim(false)
        let finished = ref false

        let running =
            Task.Run(fun () ->
                Flow.fromBlocking (fun token ->
                    started.Set()

                    token.WaitHandle.WaitOne() |> ignore

                    finished.Value <- true
                    token.ThrowIfCancellationRequested())
                |> Flow.runSyncWithToken () cts.Token)

        test <@ started.Wait(TimeSpan.FromSeconds 10.0) @>
        cts.Cancel()
        let exit : Exit<unit, string> = running.GetAwaiter().GetResult()

        test <@ exit = Exit.Failure Cause.Interrupt @>
        test <@ finished.Value @>

    [<Fact>]
    let ``Parallelism.ofProcessors is never below one`` () =
        test <@ Parallelism.value (Parallelism.ofProcessors (fun _ -> 0)) = 1 @>
        test <@ Parallelism.value (Parallelism.ofProcessors id) = Environment.ProcessorCount @>

    [<Fact>]
    let ``forkReplacing interrupts the previous fiber and keeps the latest`` () =
        let workflow : Flow<unit, string, Exit<string, string> * Exit<string, string>> =
            flow {
                let! slot = FiberSlot.make ()
                let! first = Flow.sleep (TimeSpan.FromSeconds 30.0) |> Flow.map (fun () -> "first") |> Flow.forkReplacing slot
                let! second = Flow.ok "second" |> Flow.forkReplacing slot
                let! firstExit = Fiber.awaitExit first
                let! secondExit = Fiber.awaitExit second
                return firstExit, secondExit
            }

        test <@ Flow.runSync () workflow = Exit.Success(Exit.Failure Cause.Interrupt, Exit.Success "second") @>

    [<Fact>]
    let ``forkReplacingKey replaces per key and forgets settled keys`` () =
        let workflow : Flow<unit, string, Exit<int, string> * Exit<int, string> * int * int> =
            flow {
                let! slots = FiberSlot.makeKeyed ()
                let slowly value = Flow.sleep (TimeSpan.FromMilliseconds 50.0) |> Flow.map (fun () -> value)
                let! a1 = Flow.sleep (TimeSpan.FromSeconds 30.0) |> Flow.map (fun () -> 1) |> Flow.forkReplacingKey "a" slots
                let! a2 = slowly 2 |> Flow.forkReplacingKey "a" slots
                let! b = slowly 3 |> Flow.forkReplacingKey "b" slots
                let! running = FiberSlot.count slots
                let! a1Exit = Fiber.awaitExit a1
                let! a2Exit = Fiber.awaitExit a2
                let! _ = Fiber.awaitExit b
                let! remaining = FiberSlot.count slots
                return a1Exit, a2Exit, running, remaining
            }

        test <@ Flow.runSync () workflow = Exit.Success(Exit.Failure Cause.Interrupt, Exit.Success 2, 2, 0) @>

    [<Fact>]
    let ``forkReplacingKey forgets fibers that settle before the fork returns`` () =
        // A fiber can settle before the slot records it; that fiber must still leave the slot.
        let rec settledCount slots attempts : Flow<unit, string, int> =
            flow {
                let! count = FiberSlot.count slots

                if count = 0 || attempts = 0 then
                    return count
                else
                    do! Flow.sleep (TimeSpan.FromMilliseconds 10.0)
                    return! settledCount slots (attempts - 1)
            }

        let workflow : Flow<unit, string, int> =
            flow {
                let! slots = FiberSlot.makeKeyed ()

                let! fibers =
                    [ 1..5000 ]
                    |> Flow.traverse (fun key ->
                        let work = if key % 2 = 0 then Flow.ok key else Flow.delay (fun () -> failwith "thrown")
                        work |> Flow.forkReplacingKey key slots)

                let! _ = fibers |> Flow.traverse Fiber.awaitExit
                return! settledCount slots 100
            }

        test <@ Flow.runSync () workflow = Exit.Success 0 @>

    [<Fact>]
    let ``FiberSlot.interrupt stops the current fiber and waits for its cleanup`` () =
        let cleaned = ref false

        let workflow : Flow<unit, string, bool> =
            flow {
                let! slot = FiberSlot.make ()
                let! entered = Deferred.make ()

                let! _ =
                    Deferred.succeed () entered
                    |> Flow.bind (fun _ -> Flow.sleep (TimeSpan.FromSeconds 30.0))
                    |> Flow.foldCauseFlow Flow.ok (fun cause ->
                        cleaned.Value <- true
                        Flow.ofExit (Exit.Failure cause))
                    |> Flow.forkReplacing slot

                do! Deferred.await entered
                do! FiberSlot.interrupt slot
                return cleaned.Value
            }

        test <@ Flow.runSync () workflow = Exit.Success true @>

    let private defectsReportedTo (reported: Collections.Concurrent.ConcurrentQueue<exn>) =
        { FiberObserver.none with OnUnobservedDefect = fun _ error -> reported.Enqueue error }

    [<Fact>]
    let ``forkReplacing starts the replacement only after the replaced fiber's cleanup`` () =
        let events = Collections.Concurrent.ConcurrentQueue<string>()

        let workflow : Flow<unit, string, string list> =
            flow {
                let! slot = FiberSlot.make ()
                let! entered = Deferred.make ()
                let! releaseCleanup = Deferred.make<unit, Never, unit, _> () |> Flow.widenError

                let! _ =
                    flow {
                        let! _ = Deferred.succeed () entered
                        do! Flow.never
                        return "first"
                    }
                    |> Flow.ensuring (Deferred.await releaseCleanup |> Flow.map (fun () -> events.Enqueue "first cleaned"))
                    |> Flow.forkReplacing slot

                do! Deferred.await entered
                let! second = Flow.delay (fun () -> events.Enqueue "second started"; Flow.ok "second") |> Flow.forkReplacing slot
                events.Enqueue "replacement forked"
                let! _ = Deferred.succeed () releaseCleanup
                let! _ = Fiber.join second
                return List.ofSeq events
            }

        test <@ Flow.runSync () workflow = Exit.Success [ "replacement forked"; "first cleaned"; "second started" ] @>

    [<Fact>]
    let ``forkReplacing reports a replaced fiber's defect exactly once`` () =
        let reported = Collections.Concurrent.ConcurrentQueue<exn>()
        let defect = InvalidOperationException "replaced fiber cleanup defect"

        let workflow : Flow<unit, string, string> =
            flow {
                let! slot = FiberSlot.make ()
                let! entered = Deferred.make ()

                let! _ =
                    flow {
                        let! _ = Deferred.succeed () entered
                        do! Flow.never
                        return "first"
                    }
                    |> Flow.ensuring (Flow.die defect)
                    |> Flow.forkReplacing slot

                do! Deferred.await entered
                let! second = Flow.ok "second" |> Flow.forkReplacing slot
                return! Fiber.join second
            }
            |> Flow.withFiberObserver (defectsReportedTo reported)

        test <@ Flow.runSync () workflow = Exit.Success "second" @>
        test <@ List.ofSeq reported |> List.map (fun error -> obj.ReferenceEquals(error, defect)) = [ true ] @>

    [<Fact>]
    let ``FiberSlot.interrupt reports the interrupted fiber's defect exactly once`` () =
        let reported = Collections.Concurrent.ConcurrentQueue<exn>()
        let defect = InvalidOperationException "slot fiber cleanup defect"

        let workflow : Flow<unit, string, unit> =
            flow {
                let! slot = FiberSlot.make ()
                let! entered = Deferred.make ()

                let! _ =
                    flow {
                        let! _ = Deferred.succeed () entered
                        do! Flow.never
                    }
                    |> Flow.ensuring (Flow.die defect)
                    |> Flow.forkReplacing slot

                do! Deferred.await entered
                do! FiberSlot.interrupt slot
            }
            |> Flow.withFiberObserver (defectsReportedTo reported)

        test <@ Flow.runSync () workflow = Exit.Success () @>
        test <@ List.ofSeq reported |> List.map (fun error -> obj.ReferenceEquals(error, defect)) = [ true ] @>

    [<Fact>]
    let ``mergePar keeps a defect from a stream stopped by another stream's failure`` () =
        let reported = Collections.Concurrent.ConcurrentQueue<exn>()
        let defect = InvalidOperationException "sibling cleanup defect"

        let workflow : Flow<unit, string, int list> =
            flow {
                let! entered = Deferred.make ()

                let stopped =
                    flow {
                        let! _ = Deferred.succeed () entered
                        do! Flow.never
                        return 0
                    }
                    |> Flow.ensuring (Flow.die defect)
                    |> FlowStream.fromFlow

                let failing = Deferred.await entered |> Flow.bind (fun () -> Flow.fail "boom") |> FlowStream.fromFlow
                return! [ stopped; failing ] |> FlowStream.mergePar |> FlowStream.runCollect
            }
            |> Flow.withFiberObserver (defectsReportedTo reported)

        let outcome = Flow.runSync () workflow

        let defectSeen =
            match outcome with
            | Exit.Failure cause -> Cause.defects cause |> List.exists (fun error -> obj.ReferenceEquals(error, defect))
            | Exit.Success _ -> false

        test <@ Cause.failures (match outcome with Exit.Failure cause -> cause | _ -> Cause.Interrupt) = [ "boom" ] @>
        // Delivered with the failure when it settled first, otherwise reported; never lost, never twice.
        test <@ (if defectSeen then 1 else 0) + (reported |> Seq.filter (fun error -> obj.ReferenceEquals(error, defect)) |> Seq.length) = 1 @>

    [<Theory>]
    [<InlineData(false)>]
    [<InlineData(true)>]
    let ``zipPar: a branch that throws after an await interrupts and joins its sibling, and keeps its exception`` (onLeft: bool) =
        let boom = InvalidOperationException "boom"
        let released = ref 0
        let started = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let throwing : Flow<unit, string, int> =
            Flow.fromTask (fun _ -> started.Task) |> Flow.bind (fun () -> raise boom)

        let waiting : Flow<unit, string, int> =
            flow {
                try
                    started.SetResult ()
                    return! Flow.never
                finally
                    Interlocked.Increment released |> ignore
            }

        let caught : Flow<unit, string, int * int> =
            flow {
                try
                    return! (if onLeft then Flow.zipPar throwing waiting else Flow.zipPar waiting throwing)
                with error ->
                    // The sibling was interrupted and its cleanup ran before zipPar handed back the exception.
                    return (if obj.ReferenceEquals(error, boom) then released.Value else -1), 0
            }

        let running = caught.StartAsTask(())
        test <@ running.Wait(TimeSpan.FromSeconds 10.0) @>
        test <@ running.Result = Exit.Success(1, 0) @>

    [<Fact>]
    let ``Deferred.poll returns None until the deferred completes, then its outcome`` () =
        let workflow =
            flow {
                let! deferred = Deferred.make<unit, string, int, _> ()
                let! before = Deferred.poll deferred
                let! _ = Deferred.succeed 3 deferred
                let! after = Deferred.poll deferred
                return before, after
            }

        test <@ Flow.runSync () workflow = Exit.Success(None, Some(Exit.Success 3)) @>
