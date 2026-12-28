namespace Axial.Tests

open System
open System.Threading
open System.Threading.Tasks
open Axial
open Swensen.Unquote
open Xunit

/// How `zipPar` and `race` settle for every mix of branches that finish synchronously and branches that suspend.
/// On .NET, branches that have already settled are combined without a task, so these pin that path to the same
/// outcomes as the asynchronous one.
module ParallelSettlementTests =
    let private later (value: Flow<unit, string, 'value>) : Flow<unit, string, 'value> =
        Flow.sleep (TimeSpan.FromMilliseconds 20.0) |> Flow.bind (fun () -> value)

    let private run (workflow: Flow<unit, string, 'value>) =
        Flow.runSync () workflow

    let private throwing () : Flow<unit, string, int> =
        Flow(fun _ _ -> raise (InvalidOperationException "thrown while starting"))

    let private isDefect (exit: Exit<'value, string>) =
        match exit with
        | Exit.Failure(Cause.Die _) -> true
        | _ -> false

    [<Fact>]
    let ``zipPar of two synchronous successes pairs their values`` () =
        test <@ run (Flow.zipPar (Flow.ok 1) (Flow.ok 2)) = Exit.Success(1, 2) @>

    [<Fact>]
    let ``zipPar reports a synchronous failure on either side`` () =
        test <@ run (Flow.zipPar (Flow.fail "left") (Flow.ok 2)) = Exit.Failure(Cause.Fail "left") @>
        test <@ run (Flow.zipPar (Flow.ok 1) (Flow.fail "right")) = Exit.Failure(Cause.Fail "right") @>

    [<Fact>]
    let ``zipPar combines two synchronous failures`` () =
        test
            <@
                run (Flow.zipPar (Flow.fail "left") (Flow.fail "right")) = Exit.Failure(
                    Cause.Both(Cause.Fail "left", Cause.Fail "right")
                )
            @>

    [<Fact>]
    let ``zipPar mixes synchronous and suspended branches`` () =
        test <@ run (Flow.zipPar (Flow.ok 1) (later (Flow.ok 2))) = Exit.Success(1, 2) @>
        test <@ run (Flow.zipPar (later (Flow.ok 1)) (Flow.ok 2)) = Exit.Success(1, 2) @>
        test <@ run (Flow.zipPar (later (Flow.ok 1)) (later (Flow.ok 2))) = Exit.Success(1, 2) @>
        test <@ run (Flow.zipPar (Flow.ok 1) (later (Flow.fail "right"))) = Exit.Failure(Cause.Fail "right") @>

    [<Fact>]
    let ``zipPar interrupts a suspended sibling of a synchronous failure`` () =
        let siblingFinished = ref false
        // Long enough that it can only finish if the failure does not interrupt it; 20 ms raced the interrupt under
        // a loaded full-suite run.
        let sibling =
            Flow.sleep (TimeSpan.FromSeconds 10.0)
            |> Flow.bind (fun () -> Flow.delay (fun () -> siblingFinished.Value <- true; Flow.ok 2))

        test <@ run (Flow.zipPar (Flow.fail "left") sibling) = Exit.Failure(Cause.Fail "left") @>
        test <@ not siblingFinished.Value @>
        test <@ run (Flow.zipPar sibling (Flow.fail "right")) = Exit.Failure(Cause.Fail "right") @>
        test <@ not siblingFinished.Value @>

    [<Fact>]
    let ``zipPar fails with a defect when a branch throws while starting`` () =
        let rightStarted = ref false
        let right = Flow.delay (fun () -> rightStarted.Value <- true; Flow.ok 2)

        test <@ isDefect (run (Flow.zipPar (throwing ()) right)) @>
        test <@ not rightStarted.Value @>
        test <@ isDefect (run (Flow.zipPar (Flow.ok 1) (throwing ()))) @>

    // T30 review fix: the right branch throws while starting, after the left one has started and holds a resource.
    let private holdingLeft (release: TaskCompletionSource<unit>) (released: bool ref) (defect: exn option) : Flow<unit, string, unit> =
        // Ignores cancellation until the test releases it, as a branch in the middle of a release would.
        Flow(fun _ _ ->
            ValueTask<Exit<unit, string>>(
                task {
                    do! release.Task
                    released.Value <- true

                    return
                        match defect with
                        | Some error -> Exit.Failure(Cause.Die error)
                        | None -> Exit.Success()
                }))

    let private throwingUnit (started: TaskCompletionSource<unit>) : Flow<unit, string, unit> =
        Flow(fun _ _ ->
            started.SetResult()
            raise (InvalidOperationException "thrown while starting"))

    let private rec' (cause: Cause<string>) =
        let rec dies c =
            match c with
            | Cause.Die e -> [ e ]
            | Cause.Both(a, b) -> dies a @ dies b
            | _ -> []
        dies cause

    let private settledAfterRelease
        (combinator: Flow<unit, string, unit> -> Flow<unit, string, unit> -> Flow<unit, string, unit>)
        (defect: exn option)
        : bool * Exit<unit, string>
        =
        let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let rightStarted = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let released = ref false
        let running = (combinator (holdingLeft release released defect) (throwingUnit rightStarted)).StartAsTask(())
        Assert.True(rightStarted.Task.Wait(TimeSpan.FromSeconds 10.0))

        release.SetResult()
        let outcome = running.WaitAsync(TimeSpan.FromSeconds 10.0).GetAwaiter().GetResult()
        released.Value, outcome

    [<Fact>]
    let ``a synchronously throwing right branch settles the started left branch before the outcome`` () =
        for combinator in
            [ (fun l r -> Flow.zipPar l r |> Flow.map ignore)
              (fun l r -> Flow.sequencePar [ l; r ] |> Flow.map ignore) ] do
            let released, outcome = settledAfterRelease combinator None
            test <@ released @>
            test <@ (match outcome with Exit.Failure(Cause.Die _) -> true | _ -> false) @>

    [<Fact>]
    let ``a synchronously throwing right branch combines the started left branch defect`` () =
        for combinator in
            [ (fun l r -> Flow.zipPar l r |> Flow.map ignore)
              (fun l r -> Flow.sequencePar [ l; r ] |> Flow.map ignore) ] do
            let leftBoom = InvalidOperationException "left finalizer"
            let released, outcome = settledAfterRelease combinator (Some leftBoom)
            test <@ released @>
            match outcome with
            | Exit.Failure cause -> test <@ rec' cause |> List.exists (fun e -> obj.ReferenceEquals(e, leftBoom)) @>
            | _ -> failwith "expected failure"

    [<Fact>]
    let ``race returns the left exit when both settle synchronously`` () =
        test <@ run (Flow.race (Flow.ok 1) (Flow.ok 2)) = Exit.Success 1 @>
        test <@ run (Flow.race (Flow.fail "left") (Flow.ok 2)) = Exit.Failure(Cause.Fail "left") @>

    [<Fact>]
    let ``race returns a synchronous right exit while the left one is suspended`` () =
        test <@ run (Flow.race (later (Flow.ok 1)) (Flow.ok 2)) = Exit.Success 2 @>
        test <@ run (Flow.race (later (Flow.ok 1)) (Flow.fail "right")) = Exit.Failure(Cause.Fail "right") @>
        test <@ run (Flow.race Flow.never (Flow.ok 2)) = Exit.Success 2 @>

    [<Fact>]
    let ``race returns the first suspended branch to settle`` () =
        let slower = Flow.sleep (TimeSpan.FromSeconds 5.0) |> Flow.map (fun () -> 2)

        test <@ run (Flow.race (Flow.ok 1) Flow.never) = Exit.Success 1 @>
        test <@ run (Flow.race (later (Flow.ok 1)) slower) = Exit.Success 1 @>
        test <@ run (Flow.race slower (later (Flow.ok 2))) = Exit.Success 2 @>

    [<Fact>]
    let ``race fails with a defect when a branch throws while starting`` () =
        test <@ isDefect (run (Flow.race (throwing ()) (Flow.ok 2))) @>
        test <@ isDefect (run (Flow.race (Flow.ok 1) (throwing ()))) @>

    /// Two flows that fail at the same moment: each waits until both have started, and neither can be called off.
    let private pairFailingTogether () =
        let started = new CountdownEvent(2)

        let failing (error: string) : Flow<unit, string, int> =
            Flow.fromTaskResult (fun _ ->
                task {
                    started.Signal() |> ignore
                    do! Task.Run(fun () -> started.Wait())
                    return Error error
                })

        failing "left", failing "right"

    let private failingTogether () =
        pairFailingTogether () ||> Flow.zipPar |> Flow.map (fun (left, right) -> left + right)

    [<Fact>]
    let ``typed failures of both branches reach the handler as the first one`` () =
        let handled: (string * Flow<unit, string, string>) list =
            [ "recover", failingTogether () |> Flow.map string |> Flow.recover Flow.ok
              "orElseWith", failingTogether () |> Flow.map string |> Flow.orElseWith Flow.ok
              "fold", failingTogether () |> Flow.fold string id
              "foldFlow", failingTogether () |> Flow.foldFlow (string >> Flow.ok) Flow.ok ]

        for name, source in handled do
            Assert.Equal((name, Exit.Success "left"), (name, source |> Flow.run ()))

    [<Fact>]
    let ``a retry and a tap see the first of two typed failures`` () =
        let mutable tapped = []
        let mutable attempts = 0

        let source =
            Flow.delay (fun () ->
                attempts <- attempts + 1
                if attempts = 1 then failingTogether () else Flow.ok 3)
            |> Flow.tapError (fun error -> flow { tapped <- error :: tapped })
            |> Flow.retry (Schedule.recurs 1)

        Assert.Equal(Exit.Success 3, source |> Flow.run ())
        Assert.Equal<string list>([ "left" ], tapped)

    [<Fact>]
    let ``Flow.exit still shows both typed failures`` () =
        match failingTogether () |> Flow.run () with
        | Exit.Failure cause -> Assert.Equal<string list>([ "left"; "right" ], Cause.failures cause)
        | Exit.Success value -> Assert.Fail $"succeeded with {value}"

    [<Fact>]
    let ``a defect beside a typed failure is not recovered`` () =
        let started = new CountdownEvent(2)

        let together finish : Flow<unit, string, int> =
            Flow.fromTaskResult (fun _ ->
                task {
                    started.Signal() |> ignore
                    do! Task.Run(fun () -> started.Wait())
                    return finish ()
                })

        let source =
            Flow.zipPar (together (fun () -> Error "typed")) (together (fun () -> invalidOp "defect"))
            |> Flow.map fst
            |> Flow.recover (fun (_: string) -> Flow.ok 0 : Flow<unit, string, int>)

        match source |> Flow.run () with
        | Exit.Failure cause -> Assert.Contains(Cause.defects cause, fun error -> error.Message = "defect")
        | Exit.Success _ -> Assert.Fail "the defect was swallowed"

    let private withDropped (source: Flow<unit, 'error, 'value>) =
        let dropped = ResizeArray<obj>()
        let observer = { FiberObserver.none with OnDroppedFailure = fun failure -> dropped.Add failure.Value }
        let outcome = source |> Flow.withFiberObserver observer |> Flow.run ()
        outcome, List.ofSeq dropped

    [<Fact>]
    let ``the observer hears of the failure that recover leaves out`` () =
        let handled : Flow<unit, Never, int> = failingTogether () |> Flow.recover (fun _ -> Flow.ok 0)
        Assert.Equal((Exit.Success 0, [ box "right" ]), withDropped handled)

    [<Fact>]
    let ``the observer hears of the failure that and! leaves out`` () =
        let left, right = pairFailingTogether ()

        let outcome, dropped =
            withDropped (flow {
                let! first = left
                and! second = right
                return first + second
            })

        match outcome, dropped with
        | Exit.Failure(Cause.Fail first), [ other ] ->
            Assert.Equal<string list>([ "left"; "right" ], List.sort [ first; string other ])
        | other -> Assert.Fail $"{other}"

    [<Fact>]
    let ``a defect in the report of a left-out failure is reported itself, also from combined observers`` () =
        let defects = ResizeArray<string>()

        let broken name =
            { FiberObserver.none with
                OnDroppedFailure = fun _ -> invalidOp name
                OnUnobservedDefect = fun _ defect -> defects.Add $"{name}: {defect.Message}" }

        let handled () : Flow<unit, Never, int> = failingTogether () |> Flow.recover (fun _ -> Flow.ok 0)
        let alone = handled () |> Flow.withFiberObserver (broken "alone") |> Flow.run ()
        let both = handled () |> Flow.withFiberObserver (FiberObserver.compose (broken "one") (broken "two")) |> Flow.run ()

        Assert.Equal((Exit.Success 0, Exit.Success 0), (alone, both))
        Assert.Equal<string list>([ "alone: alone"; "one: one"; "two: two" ], List.ofSeq defects)

    [<Fact>]
    let ``nothing is reported while every failure is still there`` () =
        let _, afterExit = withDropped (failingTogether () |> Flow.exit : Flow<unit, Never, _>)
        let _, afterTap = withDropped (failingTogether () |> Flow.tapError (fun _ -> Flow.ok ()))
        let _, afterOne = withDropped (Flow.fail "only" |> Flow.recover (fun (_: string) -> Flow.ok 0) : Flow<unit, Never, int>)
        Assert.Equal<obj list>([], afterExit @ afterTap @ afterOne)

    [<Fact>]
    let ``Flow.result lets every parallel step finish`` () =
        let left, right = pairFailingTogether ()

        let both : Flow<unit, Never, Result<int, string> * Result<int, string> * Result<int, string>> =
            flow {
                let! first = Flow.result left
                and! second = Flow.result right
                and! third = Flow.result (Flow.ok 3)
                return first, second, third
            }

        Assert.Equal((Exit.Success(Error "left", Error "right", Ok 3), []), withDropped both)

    [<Fact>]
    let ``the observer hears of a failure beside a branch that throws while starting`` () =
        let failing : Flow<unit, string, int> = Flow.fail "left"
        let throwing : Flow<unit, string, int> = Flow(fun _ _ -> raise (InvalidOperationException "broken"))
        let outcome, dropped = withDropped (Flow.zipParFirst failing throwing)

        match outcome with
        | Exit.Failure cause -> Assert.Equal("broken", (Assert.Single(Cause.defects cause)).Message)
        | other -> Assert.Fail $"{other}"

        Assert.Equal<obj list>([ box "left" ], dropped)
