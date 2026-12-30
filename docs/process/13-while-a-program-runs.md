# Work while a program runs

Some work needs another program beside it: a camera server, a database for a test, a tunnel. `Process.whileRunning`
starts the program, runs your flow, and stops the program when the flow is done.

```fsharp prepare
open System
open Axial
open Axial.Process

let shouldEqual expected actual =
    if actual <> expected then failwithf "Expected %A but got %A" expected actual
```

```fsharp
type PhotoError =
    | ServerFailed of ProcessError
    | TooDark

let takePhotographs : Flow<ProcessHostEnvironment, PhotoError, int> = Flow.succeed 12

let photographs =
    Process.commandArgs "camera-server" [ "--port"; "9000" ]
    |> Process.whileRunning takePhotographs ServerFailed
```

`ServerFailed` turns the program's `ProcessError` into your own error type. An error of the work passes unchanged.

| What happens first | Result |
| --- | --- |
| The work gives a value | That value; the program is stopped |
| The work fails | Its own error; the program is stopped |
| The program cannot start | `ServerFailed (StartFailed …)`; the work never starts |
| The program ends, even with exit code 0 | `ServerFailed (StageFailed …)`; the work is interrupted |
| The caller interrupts the flow | `Cause.Interrupt`; both are stopped |

In every case the flow ends only when the program is gone and the work has cleaned up.

## Wait until the program is ready

The work starts when the program has started, and a server needs a moment longer before it answers. Begin the work by
asking until it does:

```fsharp
let whenReady (isReady: Flow<'env, PhotoError, bool>) (work: Flow<'env, PhotoError, 'value>) =
    let rec wait () =
        flow {
            let! ready = isReady

            if not ready then
                do! Flow.sleep (TimeSpan.FromMilliseconds 100.)
                return! wait ()
        }

    flow {
        do! wait ()
        return! work
    }
```

If the program ends during the wait, the wait ends too. Add `Flow.timeout` for a program that runs but never answers.

## Stop the program gently

Without a policy the program is killed. `Process.stopGracefully` asks first:

```fsharp
let gentle (command: ProcessCommand) =
    command
    |> Process.stopGracefully [ StopRequest.Terminate, TimeSpan.FromSeconds 5. ]
    |> Process.whileRunning takePhotographs ServerFailed
```

## Time and output

- No time limit applies unless you set one with `Process.timeout` or `Process.overallTimeout`.
- Only the last 64 KiB of stdout is kept, so a program that writes for days does not fill the memory. Send the output to
  a file with `Process.stdoutToFile` when you need all of it.

## Test it without the program

Set `StaysRunning` on the test process, and it runs until it is stopped:

```fsharp run
let host = ProcessHostEnvironment.test ()
host.Process.StaysRunning <- true

photographs |> Flow.run host.Environment |> shouldEqual (Exit.Success 12)
```

Leave it out, and the program ends at once with what `RunHandler` returns:

```fsharp run
let ending = ProcessHostEnvironment.test ()
ending.Process.RunHandler <- fun _ -> TestProcess.Result(0, "")

let waiting : Flow<ProcessHostEnvironment, PhotoError, int> = Flow.never

match
    Process.commandArgs "camera-server" []
    |> Process.whileRunning waiting ServerFailed
    |> Flow.run ending.Environment
with
| Exit.Failure(Cause.Fail(ServerFailed(ProcessError.StageFailed failure))) ->
    failure.Stage.ExitCode |> shouldEqual 0
| _ -> failwith "expected StageFailed"
```

To let two flows race without a program, use `Flow.race`.
