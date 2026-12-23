---
title: "guessed-wait (AXG013): wait for facts, not time"
linkTitle: guessed-wait
description: Reports tests that sleep and hope background work has finished, instead of waiting for it.
---

# guessed-wait (AXG013)

## The problem

A test starts background work, sleeps 10 ms, then checks the result. On your machine 10 ms is enough. On a loaded CI
runner it is not, and the test fails one run in fifty. Raising it to 100 ms makes the suite slower and still does not
prove the work finished.

```fsharp
open System.Threading.Tasks

/// Reported: guesses that 10 ms is long enough.
let guessedWait (assertReady: unit -> unit) = task {
    do! Task.Delay 10
    assertReady ()
}
```

Wait for the fact instead. The worker completes a `Deferred` at the point the test needs; the timeout only decides
when to give up:

```fsharp
open System
open Axial

/// Fixed: waits for the worker's signal, and gives up only at the deadline.
let waitForReady (ready: Deferred<string, unit>) : Flow<unit, string, unit> =
    Deferred.await ready
    |> Flow.timeout (TimeSpan.FromSeconds 30.) "worker never became ready"
```

For code that waits on a schedule, step the test clock instead of sleeping:

```fsharp
open System
open Axial

/// Fixed: moves the test clock, so the five seconds take no time.
let afterFiveSeconds (work: Flow<unit, Never, string>) : Flow<unit, Never, string> = flow {
    let! waiting = Flow.sleep (TimeSpan.FromSeconds 5.) |> Flow.bind (fun () -> work) |> Flow.fork
    do! TestClock.awaitSleepers 1
    do! TestClock.advance (TimeSpan.FromSeconds 5.)
    return! Fiber.join waiting
}
```

`Flow.runTest` installs the manual clock that `TestClock.advance` drives.

## What it reports

Only in `test`-role code:

- `Thread.Sleep`: a Block finding. No note or allowance accepts it, even an infinite one.
- `Task.Delay` or `Async.Sleep` awaited directly by `do!` or `let!`: a Guide finding. A sleep in a polling loop is
  reported too, because counting iterations is still a guessed time.

Allowed:

- A delay used as a deadline: `Task.WhenAny(work, Task.Delay timeout)`, `Wait(timeout)`, `WaitAsync(timeout)`,
  `SpinWait.SpinUntil(predicate, timeout)`.
- An infinite `Async.Sleep`, or an infinite `Task.Delay` that takes a cancellation token.
- `Flow.sleep`, `Clock.sleep` and test clock advances. Whether those wait in real time depends on the clock installed.

The rule checks direct calls, not delays hidden in helper functions.

## When it is deliberate

For an awaited delay that is really needed, such as generating load, add a note on the line or the line before:
`// axial-note guessed-wait: <reason>`. The finding stays visible as Info. Without a note it is an error at a
[checkpoint](../fix-or-allow.html#checkpoints).
