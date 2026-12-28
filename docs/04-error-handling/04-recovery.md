---
title: Recovery and compound causes
linkTitle: Recovery and compound causes
description: Choose the recovery function, and understand what happens when error types change or a handler throws.
---

# Recovery and compound causes

Use [`Flow.recover`](/api/Axial.Flow.html#Axial.Flow.recover) when a typed failure needs a fallback with a different
error type. Like [`Flow.orElseWith`](/api/Axial.Flow.html#Axial.Flow.orElseWith), it handles a single typed failure
(including a traced one), not defects or interruption; `orElseWith` keeps the original error type.
[`Flow.fold`](/api/Axial.Flow.html#Axial.Flow.fold) maps success or a typed failure to a plain value, and
[`Flow.foldFlow`](/api/Axial.Flow.html#Axial.Flow.foldFlow) does the same with handlers that return flows. Defects and
interruption pass through both unchanged. Use [`Flow.foldCauseFlow`](/api/Axial.Flow.html#Axial.Flow.foldCauseFlow) only
when the handler must inspect the full cause, including defects and interruption, and
[`Flow.exit`](/api/Axial.Flow.html#Axial.Flow.exit) to get that cause as an `Exit` value.

## When two branches fail at once

Steps that run at the same time stop each other: the first failure interrupts the rest. Two can still fail at the same
moment. The handler then gets the first one as written, and `Flow.exit` shows both, as `Cause.Both`. A failure that a
handler or `and!` leaves out goes to the [fiber observer](/concurrency-and-state/supervision.html)'s `OnDroppedFailure`,
which `Axial.Hosting` logs as a warning.

To report *every* failure, let each step finish. [`Flow.result`](/api/Axial.Flow.html#Axial.Flow.result) turns the
failure of a step into a value. `Never` in the type says that no typed failure is left:

```fsharp transcript
> let loadCount (name: string) : Flow<string, int> = if name = "" then Flow.fail "no name" else Flow.ok name.Length;;
> let counts : Flow<Never, Result<int, string> * Result<int, string>> =
-     flow {
-         let! first = loadCount "" |> Flow.result
-         and! second = loadCount "" |> Flow.result
-         return first, second
-     };;
> counts |> Flow.run ();;
val it: Exit<(Result<int,string> * Result<int,string>),Never> = Success (Error "no name", Error "no name")
```

## When error types change

A typed failure beside a defect or an interruption is not recovered. When changing error types, it becomes a `Cause.Die`
containing an `UnrecoveredFailureException`. Its `Value` retains the original failure as `obj`; the wrapper's message
renders it AOT-safely. The compound structure, existing defects, and interruptions remain.

## When a handler throws

A throwing recovery handler produces a defect, except cancellation with the flow's cancelled token, which interrupts.
