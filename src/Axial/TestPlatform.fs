namespace Axial

open System
open System.Threading
open Axial

#if !FABLE_COMPILER
/// A recorded read identifies the runtime service member and the fiber which read it.
type TestPlatform private () =
    let mutable nextGuid = 0
    let guidGate = obj()
    let reads = ResizeArray<string * int64>()
    member val Clock = ManualClock(DateTimeOffset.UnixEpoch) with get, set
    member val Log = TestLog()
    member val Random: IRandom = Random.seeded 0 with get, set
    member val Guid: IGuid =
        { new IGuid with
            member _.NewGuid() = lock guidGate (fun () -> nextGuid <- nextGuid + 1; System.Guid(nextGuid, 0s, 0s, Array.zeroCreate 8)) } with get, set
    /// The culture returned by <c>Culture.system</c> under this test run; invariant by default.
    member val Culture = Axial.Culture.invariant with get, set
    /// The time zone returned by <c>TimeZone.local</c> under this test run; UTC by default.
    member val TimeZone = Axial.TimeZone.utc with get, set
    /// Enable recording before running the test. Reads are available in call order.
    member val Trace = false with get, set
    /// A stable snapshot; later reads never mutate a previously captured snapshot.
    member _.Reads : System.Collections.Generic.IReadOnlyList<string * int64> =
        lock reads (fun () -> reads.ToArray() :> System.Collections.Generic.IReadOnlyList<string * int64>)
    member internal _.Record(name, id) = lock reads (fun () -> reads.Add(name, id))
    static member create () = TestPlatform()
    /// <summary>Creates a test platform whose manual clock starts at the supplied wall time.</summary>
    static member createAt (start: DateTimeOffset) =
        let platform = TestPlatform()
        platform.Clock <- ManualClock start
        platform

type private TracedClock(clock: ManualClock, record: string -> unit) =
    member _.Clock = clock
    interface IClock with
        member _.UtcNow() = record "Clock.UtcNow"; (clock :> IClock).UtcNow()
        member _.Elapsed() = record "Clock.Elapsed"; (clock :> IClock).Elapsed()
        member _.Sleep(delay, token) = record "Clock.Sleep"; (clock :> IClock).Sleep(delay, token)

[<AutoOpen>]
module TestPlatformExtensions =
    module Flow =
        /// <summary>Runs a flow to its <c>Exit</c> with a supplied test platform, never advancing time automatically.</summary>
        /// <remarks>It installs the platform's clock, random, GUID, log sink, culture, and time zone. Time moves only when
        /// the test moves it with <c>TestClock.advance</c> or <c>TestClock.advanceAll</c>. The result is an <c>Exit</c>,
        /// so typed failures, defects, and interruption are values, not exceptions.</remarks>
        /// <param name="platform">The test platform that supplies the clock, log, random, and GUID.</param>
        /// <param name="environment">The application environment record.</param>
        /// <param name="source">The flow to run.</param>
        /// <returns>The flow's outcome as an <c>Exit</c>.</returns>
        /// <example>
        /// <code>
        /// let hour : Flow&lt;unit, string, TimeSpan&gt; = flow {
        ///     let! before = Clock.now
        ///     do! TestClock.advance (TimeSpan.FromHours 1.0)
        ///     let! after = Clock.now
        ///     return after - before
        /// }
        ///
        /// let platform = TestPlatform.create ()
        /// let exit = hour |&gt; Flow.runTestWith platform () // Success 01:00:00
        /// </code>
        /// </example>
        let runTestWith (platform: TestPlatform) (environment: 'env) (source: Flow<'env, 'error, 'value>) : Exit<'value, 'error> =
            let record name =
                if platform.Trace then
                    let id = RuntimePlatform.current().FiberId.Value
                    platform.Record(name, id)
            let random = platform.Random
            let guid = platform.Guid
            let tracedRandom =
                { new IRandom with
                    member _.Next() = record "Random.Next"; random.Next()
                    member _.NextMax maximum = record "Random.NextMax"; random.NextMax maximum
                    member _.NextInt minimum maximum = record "Random.NextInt"; random.NextInt minimum maximum
                    member _.NextDouble() = record "Random.NextDouble"; random.NextDouble()
                    member _.NextBytes buffer = record "Random.NextBytes"; random.NextBytes buffer }
            let tracedGuid = { new IGuid with member _.NewGuid() = record "Guid.NewGuid"; guid.NewGuid() }
            let installed =
                source
                |> Flow.withClock (if platform.Trace then TracedClock(platform.Clock, record) :> IClock else platform.Clock :> IClock)
                |> Flow.withRandom (if platform.Trace then tracedRandom else random)
                |> Flow.withGuid (if platform.Trace then tracedGuid else guid)
                |> Flow.withLogSink platform.Log
                |> Flow.withMachineDefaults platform.Culture platform.TimeZone
            installed.RunSynchronously environment

        /// <summary>Runs a flow to its <c>Exit</c> under a fresh test platform.</summary>
        /// <remarks>Each call creates a new platform: a manual clock at the Unix epoch, a seeded random, sequential
        /// GUIDs, a recording log sink, invariant culture, and UTC. It is a convenience for <c>runTestWith
        /// (TestPlatform.create ())</c>; use <c>runTestWith</c> to keep the platform and inspect its log or clock.</remarks>
        /// <param name="environment">The application environment record.</param>
        /// <param name="source">The flow to run.</param>
        /// <returns>The flow's outcome as an <c>Exit</c>.</returns>
        /// <example>
        /// <code>
        /// let exit : Exit&lt;int, string&gt; = Flow.succeed 42 |&gt; Flow.runTest ()
        /// </code>
        /// </example>
        let runTest (environment: 'env) (source: Flow<'env, 'error, 'value>) : Exit<'value, 'error> =
            runTestWith (TestPlatform.create ()) environment source

[<RequireQualifiedAccess>]
module TestClock =
    let private current () =
        match RuntimePlatform.current().Platform.Clock with
        | :? ManualClock as clock -> clock
        | :? TracedClock as clock -> clock.Clock
        | _ -> invalidOp "TestClock requires a ManualClock; install one with Flow.withClock or Flow.runTest."

    /// Releases due continuations before returning; never infers idleness from wall time.
    let advance (duration: TimeSpan) : Flow<'env, 'error, unit> =
        Flow.delay (fun () -> (current ()).AdvanceBy duration; Flow.ok ())

    /// Advances no later than the latest deadline registered at entry; periodic re-registration cannot extend this horizon.
    let advanceAll<'env, 'error> : Flow<'env, 'error, unit> =
        Flow.delay (fun () ->
            let clock = current ()
            let horizon = clock.LastDeadline
            let mutable draining = true
            while draining do
                match clock.NextDeadline, horizon with
                | Some next, Some last when next <= last -> clock.AdvanceToNextDeadline() |> ignore
                | _ -> draining <- false
            Flow.ok ())

    let sleepers<'env, 'error> : Flow<'env, 'error, int> =
        Flow.delay (fun () -> Flow.ok (current ()).Sleepers)

    /// <summary>Waits until at least <paramref name="count" /> sleeps are registered, without spin-waiting.</summary>
    let awaitSleepers (count: int) : Flow<'env, 'error, unit> =
        Flow(fun _ cancellationToken ->
            let clock = current ()

            Execution.loop () (fun () ->
                let sleeping, changed = clock.SleepersAndChanged

                if sleeping >= count then
                    Execution.ofValue (Platform.Break())
                else
                    Platform.awaitSignal changed cancellationToken |> Execution.map Platform.Continue))

    /// <summary>Advances the clock until the supplied fiber settles, then returns its exit.</summary>
    let driveUntilDone (fiber: Fiber<'error, 'value>) : Flow<'env, 'error, Exit<'value, 'error>> =
        let rec loop () =
            flow {
                match! Fiber.poll fiber with
                | Some exit -> return exit
                | None ->
                    let sleeping, changed = (current ()).SleepersAndChanged

                    // With nothing asleep, wait for a new sleep or for the fiber to settle without one.
                    if sleeping = 0 then
                        let! _ = Flow.awaitStartedTask (Tasks.Task.WhenAny(fiber.ExitTask :> Tasks.Task, changed.Task :> Tasks.Task))
                        ()

                    do! advanceAll
                    return! loop ()
            }

        loop ()
#endif
