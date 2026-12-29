open System
open System.Text
open Axial
open Axial.FileSystem
open Axial.FileSystem
open Axial

type ProbeEnvironment =
    { FileSystem: IFileSystem }
    interface IHasFileSystem with member this.FileSystem = this.FileSystem

let env =
    { FileSystem = FileSystem.live }
let run operation =
    match Flow.run env operation with
    | Exit.Success value -> value
    | _ -> failwith "Probe operation failed"

[<EntryPoint>]
let main args =
    match args with
    | [| "atomic"; path |] ->
        let mutable i = 0
        printfn "ready"
        while true do
            let length = 1000 + int ((int64 i * 7919L) % 50000L)
            let payload = Encoding.ASCII.GetBytes(string length + "\n" + String(char (int 'a' + i % 26), length))
            Files.writeAtomic path payload |> run
            printfn "wrote"
            i <- i + 1
        0
    | [| "log"; path |] ->
        let operation = flow {
            let! log = AppendLog.openLog path 256L |> Flow.scopeResource
            let! existing = AppendLog.readAll log |> FlowStream.runCollect
            let mutable next = if existing.IsEmpty then 0 else (existing |> List.last |> Encoding.ASCII.GetString |> int) + 1
            printfn "ready"
            while true do
                do! AppendLog.append (Encoding.ASCII.GetBytes(string next)) log
                printfn "wrote"
                next <- next + 1
        }
        run operation
        0
    | [| "lock"; path |] ->
        // Collects once the work only waits: a holder that waits for nothing must still keep its lock.
        let collectAndReport _ =
            for _ in 1 .. 3 do
                GC.Collect()
                GC.WaitForPendingFinalizers()
            printfn "ready"
        flow {
            use _ = new System.Threading.Timer(collectAndReport, null, 200, System.Threading.Timeout.Infinite)
            return! Flow.never
        }
        |> Files.exclusively TimeSpan.Zero path string
        |> run
        0
    | _ -> invalidArg (nameof args) "Expected atomic|log|lock <path>"
