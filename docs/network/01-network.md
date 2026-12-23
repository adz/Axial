---
title: Network
linkTitle: Connections
description: Serve clients, send lines and bytes, handle errors, and test without a port.
---

# Connections

A program needs `IHasNetwork` in its environment. Supply `Network.live` in the program and `TestNetwork()` in tests.

## A server and a client

```fsharp
open Axial.Network

type App =
    { Network: INetwork }
    interface IHasNetwork with
        member this.Network = this.Network

let greet connection : Flow<App, Never, unit> =
    flow {
        match! Network.readLine 1024 connection with
        | Some name -> do! connection |> Network.writeLine $"Hello {name}"
        | None -> ()
    }
    |> Flow.recover (fun _ -> Flow.succeed ())

let conversation =
    flow {
        let! listener = Network.listen (Network.tcp "127.0.0.1" 0)
        let! _ = listener |> Network.serve 100 greet |> Flow.fork
        let! connection = Network.connect listener.Endpoint
        do! connection |> Network.writeLine "Ada"
        return! Network.readLine 1024 connection
    }
    |> Flow.scoped
```

The same program runs in memory and over real TCP:

```fsharp run
conversation |> Flow.run { Network = TestNetwork() } |> shouldEqual (Exit.Success(Some "Hello Ada"))
conversation |> Flow.run { Network = Network.live } |> shouldEqual (Exit.Success(Some "Hello Ada"))
```

- `Network.tcp host port` is a TCP address. Port 0 lets the system choose one; `listener.Endpoint` holds the choice. The
  host `*` listens on every address of the computer. TCP is not encrypted, and anybody who can reach the port can
  connect.
- `Network.local name` stays on this computer and is open to the same user only. It is a named pipe, which is a Unix
  socket on Linux and macOS.

`Network.serve` runs one fiber per client, up to the number you give, and closes the connection when its handler ends. The
handler has no error type, so it decides what happens to an error. Interrupting `serve` interrupts every handler and waits
for its cleanup. For one client at a time, use `Network.accept`.

## Lines and bytes

TCP carries bytes and does not keep the borders between sends. Choose how a message ends:

| Function | Receives |
| --- | --- |
| `readLine maxBytes` | A line of UTF-8 text, without its line end |
| `receiveExactly count` | That many bytes, for a protocol that says a length first |
| `receive` | The bytes that are there |

Each returns `None` when the other side has closed the connection between messages. A connection that closes in the middle
of one is `NetworkError.ConnectionLost`. An interrupted read, such as one under `Flow.timeout`, keeps the bytes that
arrived for the next read.

`readLine` needs a limit, so that a client cannot fill the memory with a line that never ends. After `LineTooLong` or
`NotText`, close the connection.

## Waiting and trying again

`Network.connect` tries once. For TCP the system decides how long that takes, which can be minutes when a computer does not
answer, so set a limit:

```fsharp
let meter =
    Network.connect (Network.tcp "meter.example" 502)
    |> Flow.timeout (TimeSpan.FromSeconds 3.) (NetworkError.ConnectionLost "The meter does not answer")
```
