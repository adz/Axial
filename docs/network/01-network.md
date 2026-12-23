---
title: Network
linkTitle: Connections
description: Serve clients, send and stream lines and bytes, notice lost connections, and test without a port.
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
for network in [ TestNetwork() :> INetwork; Network.live ] do
    let answer = conversation |> Flow.run { Network = network }
    if answer <> Exit.Success(Some "Hello Ada") then failwith (string answer)
```

- `Network.tcp host port` is a TCP address. Port 0 lets the system choose one; `listener.Endpoint` holds the choice. The
  host `*` listens on every address of the computer. TCP is not encrypted, and anybody who can reach the port can
  connect.
- `Network.local name` stays on this computer and is open to the same user only. It is a named pipe, which is a Unix
  socket on Linux and macOS.

`Network.serve` runs one fiber per client, up to the number you give, and closes the connection when its handler ends. The
handler has no error type, so it decides what happens to an error. Interrupting `serve` interrupts every handler and waits
for its cleanup. For one client at a time, use `Network.accept`.

A client that leaves early does not end `serve`. When accepting itself fails, for example because the listener is closed,
`serve` interrupts its handlers and fails with the error. A fiber started with `Flow.fork` keeps that error until it is
joined, so let the program's main flow be the one that serves.

`connection.Remote` says who is on the other side: for TCP the address and port, for a local connection its name.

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

Several fibers may send on one connection, and their messages do not mix. Only one may read at a time. A second reader is
a defect, because each would get a part of the other's message.

## A stream of what arrives

For a sensor, a log or another program that keeps sending, read the connection as a `FlowStream`:

```fsharp
let largest (connection: Connection) : Flow<App, NetworkError, float> =
    connection
    |> Network.lines 100
    |> FlowStream.map float
    |> FlowStream.runFold max 0.
```

`Network.lines` gives the lines and `Network.chunks` the bytes as they arrive. The stream ends when the other side closes
the connection, and fails when the connection breaks. It reads when the next value is asked for, so a slow program makes
the sender wait and memory does not fill up. A stream that stops early, as with `FlowStream.take`, leaves the rest for the
next read.

## A connection that is gone

When the other computer loses power or a cable is pulled, nothing arrives that says so, and a program that only waits for
data waits for ever. Ask the system to check a quiet connection:

```fsharp
let watched : Flow<App, NetworkError, unit> =
    flow {
        let! connection = Network.connect (Network.tcp "meter.example" 502)
        do! connection |> Network.keepAlive (TimeSpan.FromSeconds 10.)
        do! connection |> Network.lines 100 |> FlowStream.runForEach ignore
    }
    |> Flow.scoped
```

After 10 seconds without data the system asks whether the other computer is there, and reading fails with
`ConnectionLost` after 20 seconds at most. The computer answers these questions, not the program on it. A program that hangs
still looks alive, so give every request a time limit as well.

## Waiting and trying again

`Network.connect` tries once. For TCP the system decides how long that takes, which can be minutes when a computer does not
answer, so set a limit:

```fsharp
let meter : Flow<App, NetworkError, Connection> =
    Network.connect (Network.tcp "meter.example" 502)
    |> Flow.timeout (TimeSpan.FromSeconds 3.) (NetworkError.ConnectionLost "The meter does not answer")
```
