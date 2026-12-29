/// Contenders for one lock file that succeed, fail, die, or are interrupted while they wait or hold it.
module Axial.TortureTest.FileLocks

// Files is .NET only, so this file is empty on JavaScript.
#if !FABLE_COMPILER
open System
open System.IO
open Axial
open Axial.FileSystem
open Axial.TortureTest.Scenario

type private Environment =
    { FileSystem: IFileSystem }
    interface IHasFileSystem with member this.FileSystem = this.FileSystem

// <snippet:torture-file-locks>
let run (round: Round) : Flow<unit, Never, Check list> =
    flow {
        let! folder = Files.temporaryDirectory "axial-torture-" |> Flow.orDie
        // The folder "locks" does not exist yet: the first contenders create it at the same time.
        let path = Path.Combine(folder, "locks", "state.lock")
        let inside = ref 0
        let overlaps = ref 0
        let entered = ref 0
        let left = ref 0

        // Enters, notes whether another contender is inside, and leaves by one of four outcomes.
        let work : Flow<Environment, string, unit> =
            let pause = TimeSpan.FromMilliseconds(float (round.Next 3))
            let outcome = round.Next 10
            flow {
                increment entered |> ignore
                if increment inside > 1 then increment overlaps |> ignore
                do! Flow.sleep pause
                if outcome = 0 then return! Flow.fail "failed"
                elif outcome = 1 then return! Flow.die (InvalidOperationException "broken")
            }
            |> Flow.ensuring (finalizer (fun () ->
                decrement inside |> ignore
                increment left |> ignore))

        let contend patience work = work |> Files.exclusively patience path string |> Flow.exit

        // A third are interrupted after a short delay, whether they wait, open the file, or hold the lock.
        let! exits =
            [ for _ in 1 .. round.Size 30 ->
                  let stopAfter = if round.Chance 33 then Some(TimeSpan.FromMilliseconds(float (round.Next 40))) else None
                  flow {
                      let! contender = contend (TimeSpan.FromSeconds 40.0) work |> Flow.fork
                      match stopAfter with
                      | Some delay ->
                          do! Flow.sleep delay
                          let! _ = Fiber.interrupt contender
                          return None
                      | None ->
                          let! exit = Fiber.join contender
                          return Some exit
                  } ]
            |> Flow.sequencePar

        let! afterwards = contend TimeSpan.Zero (Flow.succeed ())
        let! remains = FileSystem.fileExists path |> Flow.orDie

        let gotTurn =
            function
            | Some(Exit.Failure(Cause.Fail reason)) -> reason = "failed"
            | _ -> true

        return
            [ check "no two contenders were inside at once" (overlaps.Value = 0)
              check "everyone who entered left" (entered.Value = left.Value)
              check "every contender that was not interrupted got its turn" (List.forall gotTurn exits)
              check "the lock is free once all have settled" (afterwards = Exit.Success ())
              check "the lock file remains" remains ]
    }
    |> Flow.scoped
    |> Flow.localEnv (fun () -> { FileSystem = FileSystem.live })
// </snippet:torture-file-locks>

let scenario : Scenario =
    { Name = "file-locks"
      Title = "Contenders for one lock file that succeed, fail, die, or are interrupted"
      Run = run }
#endif
