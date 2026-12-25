---
title: Send lines
linkTitle: Send lines
description: Serve clients over TCP or a local connection, and send lines between a client and a server.
---

# Send lines

`Axial.Network` connects two programs and sends data between them. Use `Network.live` in a program and `TestNetwork`
in tests, both behind the `INetwork` service.

```fsharp
open Axial.Network

type App =
    { Network: INetwork }
    interface IHasNetwork with
        member this.Network = this.Network

let greet (connection: Connection) : Flow<App, Never, unit> =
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

Build an address with one of these functions:

| Address | Listens or connects to |
| --- | --- |
| `Network.tcp host port` | A TCP address. Port 0 lets the system choose one to listen on; `listener.Endpoint` holds the choice. |
| `Network.tcp "*" port` | Every address of the computer. TCP is not encrypted, so anyone who can reach the port can connect. |
| `Network.local name` | This computer only, open to the same user. It is a named pipe, a Unix socket on Linux and macOS. |
| `Network.serial line` | A serial port. Both sides connect, as nobody listens on a serial line. |

`Network.serve` runs one fiber per client, up to the number you give, and closes the connection when its handler
ends. Interrupting `serve` interrupts every handler and waits for its cleanup.

## Use a serial line

`SerialLine.at` takes the name of the port and its speed, with 8 data bits, no parity and one stop bit. Change the other
fields to what the device uses:

```fsharp
let meter =
    Network.serial { SerialLine.at "/dev/ttyUSB0" 19200 with Parity = SerialParity.Even }

let askMeter (question: byte array) : Flow<App, NetworkError, byte array option> =
    flow {
        let! connection = Network.connect meter
        do! connection |> Network.send question
        return! connection |> Network.receiveExactly 8
    }
    |> Flow.scoped
```

Only one program can have a port open. A serial line does not say whether a device is there or where a message ends, so give
each answer a time limit and use a [framing](framing.html). In a test, `Network.listen` on the same port of a
`TestNetwork` plays the device:

```fsharp run
let answer =
    flow {
        let! line = Network.listen meter
        let! program = askMeter [| 1uy |] |> Flow.fork
        let! device = Network.accept line
        let! _ = device |> Network.receiveExactly 1
        do! device |> Network.send [| 1uy .. 8uy |]
        return! Fiber.join program
    }
    |> Flow.scoped
    |> Flow.run { Network = TestNetwork() }

if answer <> Exit.Success(Some [| 1uy .. 8uy |]) then failwith (string answer)
```

## When a connection closes

A connection and a listener close with the scope that opened them. See [Frames and messages](framing.html) for the
other read and write functions, and [Handle failures](problems.html) for limits, lost connections, and retries.
