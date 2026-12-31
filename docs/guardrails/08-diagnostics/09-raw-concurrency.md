---
title: "raw-concurrency (AXG009): let Flow own concurrent work"
linkTitle: raw-concurrency
description: Reports Task.Run, TaskCompletionSource, threads and other raw concurrency outside files that claim it.
---

# raw-concurrency (AXG009)

## The problem

Work started with `Task.Run` belongs to nobody. When the flow that started it is interrupted, the task keeps going.
Nothing waits for its cleanup, and if it crashes, nobody hears. A forked fiber is owned by its scope: interrupting the
parent interrupts it, the scope waits for it to finish, and its defects are reported.

```fsharp
/// Reported: nothing interrupts, awaits or reports this work.
let refreshInBackground (refresh: unit -> unit) =
    System.Threading.Tasks.Task.Run(fun () -> refresh ())

/// Fixed: the fiber belongs to the caller's scope.
let refreshOwned (refresh: Flow<unit, Never, unit>) =
    flow {
        let! fiber = Flow.fork refresh
        return fiber
    }
```

## What to use instead

The finding names the function for the call it found:

| You want | Raw .NET | Use |
| --- | --- | --- |
| A time limit | `new CancellationTokenSource(delay)`, `CancelAfter`, `Task.WaitAsync` | `Flow.timeout`, or `Flow.timeoutToOk` when running out of time is no error |
| The first of two things | `TaskCompletionSource` with `Task.WhenAny` | `Flow.race`, which stops the other one and waits for its cleanup |
| A value from a callback | `TaskCompletionSource` | `Deferred.await`, filled with `Deferred.succeedNow` |
| To stop work | `new CancellationTokenSource()` | `Flow.fork` with `Fiber.interrupt`, or the end of the scope |
| To stop work when .NET cancels a token | `token.Register`, `CreateLinkedTokenSource` | `work.StartAsTask(env, cancellationToken = token)` |
| To act when a task ends | `ContinueWith` | `let!` with `Flow.fromTask` |
| Work beside this work | `Task.Run`, `StartNew`, `ThreadPool` | `Flow.fork`; `Flow.attemptBlocking` for a call that blocks |
| A thread of its own | `Thread` | `Flow.runOn RunOn.DedicatedThread` |
| One caller at a time, or a few | `SemaphoreSlim` | `Semaphore.withPermit` |

A server from a .NET library needs several of these. Its release has a time limit for each step, and a request that the
visitor gives up stops the work for it:

```fsharp
open System
open System.Threading
open System.Threading.Tasks

type IServer =
    abstract StopAsync: CancellationToken -> Task
    abstract DisposeAsync: unit -> ValueTask

/// A release: each step has five seconds, and a step that fails does not keep the next one from running.
let close (report: exn -> Flow<unit, Never, unit>) (server: IServer) : Flow<unit, Never, unit> =
    let step work =
        work |> Flow.timeoutToOk (TimeSpan.FromSeconds 5.0) () |> Flow.recover report

    flow {
        do! step (Flow.attemptUnitTask (fun stop -> server.StopAsync stop))
        do! step (Flow.attemptUnitValueTask (fun _ -> server.DisposeAsync()))
    }

/// What the library calls for each request. `aborted` is cancelled when the visitor leaves.
let onRequest (answer: string -> Flow<unit, Never, string>) (request: string) (aborted: CancellationToken) =
    (answer request).StartAsTask((), cancellationToken = aborted)
```

## What it reports

Constructing a `Task`, `TaskCompletionSource`, `CancellationTokenSource` or `Thread`; `Task.Run`,
`Task.Factory.StartNew`, `ContinueWith`; and `ThreadPool` calls.

`Task.WhenAny`, `Task.WaitAsync` and `CancellationTokenSource.CreateLinkedTokenSource` are not reported, although they are
often signs of the same needs.

`lock`, `Monitor.Enter`/`Exit`, `Interlocked` and `Volatile` are not reported: they guard state and start nothing.
Blocking waits such as `SemaphoreSlim.Wait` or `Thread.Join` are reported by [`raw-effect`](raw-effect.html).

Test projects are exempt, unless `AxialGuardrailsInTests=all`.

## Where raw concurrency belongs

Some code has to use raw tasks, such as an adapter for an OS callback. Two ways to allow it:

- **A claim**, for a file whose job is raw concurrency:
  `<Compile Include="Bridge.fs" AxialCapability="concurrency" />`. `raw-concurrency`, `dropped-work` and
  `task-surface` skip that file.
- **An allowance**, for one call anywhere else:
  `// axial-allow-raw-concurrency: (why: the OS callback completes it on its own thread)`, or `(gap: name)` for a
  missing Axial feature.

A `host` project can also be listed under [`[exemptions] raw-concurrency`](../policy-file.html#exempt-a-host-project-from-a-concurrency-rule).
