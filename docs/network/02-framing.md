---
title: Frames and messages
linkTitle: Frames and messages
description: Choose where a message ends, and read or write lines, bytes and framed messages.
---

# Frames and messages

TCP carries bytes and does not keep the borders between sends. Choose how a message ends, then read and write
messages.

| Function | What it does |
| --- | --- |
| `Network.writeLine line connection` | Sends a line of UTF-8 text with its line end. |
| `Network.readLine maxBytes connection` | Receives a line, without its line end; `None` when the other side closed. |
| `Network.send bytes connection` | Sends bytes. |
| `Network.receive connection` | Receives the bytes that are there; `None` when the other side closed. |
| `Network.writeFrame framing message connection` | Sends one message in the framing, adding its stop or length prefix. |
| `Network.readFrame framing connection` | Receives one message in the framing, without its stop or prefix. |
| `Network.receiveExactly count connection` | Receives exactly this many bytes. |
| `Network.lines maxBytes connection` | Streams the lines as they arrive. |
| `Network.frames framing connection` | Streams the framed messages as they arrive. |
| `Network.chunks connection` | Streams the bytes as they arrive; the pieces are not messages. |

Each read returns `None` when the other side has closed the connection between messages. A connection that closes in
the middle of one fails with `ConnectionLost`. An interrupted read keeps the bytes that arrived for the next read.

Several fibers may send on one connection, and their messages do not mix. Only one may read at a time; a second
reader is a defect, because each would get a part of the other's message.

## Framing

A `Framing` value holds the rule for where a message ends. It knows nothing of connections. `Network.readFrame`,
`Network.frames` and `Network.writeFrame` use it on a connection; `Framing.encode` and `Framing.decode` do the same
work for bytes from any other source.

| Framing | The message ends at | Use for |
| --- | --- | --- |
| `Framing.exactly n` | exactly n bytes | fixed-size records |
| `Framing.line maxBytes` | LF, dropping a CR before it | text lines |
| `Framing.until stop maxBytes` | `stop`, which is not in the message | a byte or sequence that ends each message |
| `Framing.lengthPrefixed prefix maxBytes` | the length first, in the prefix's width and byte order | binary protocols with a length before the body |
| `Framing.header size restOf maxBytes` | a header of `size` bytes says how many follow it | Modbus TCP and protocols whose length is inside a header |

`maxBytes` limits the message itself, without a stop or length prefix; for `Framing.header` it counts the header too.
`Framing.encode` adds the stop or prefix and refuses a message that does not fit. A message longer than the limit is
refused as soon as that is known, before its bytes are kept.

```fsharp
open Axial.Network

type App =
    { Network: INetwork }
    interface IHasNetwork with
        member this.Network = this.Network

let echoedWith (framing: Framing) (message: byte array) : Flow<App, NetworkError, byte array option> =
    flow {
        let! listener = Network.listen (Network.tcp "127.0.0.1" 0)

        let handle (connection: Connection) : Flow<App, Never, unit> =
            flow {
                match! Network.readFrame framing connection with
                | Some received -> do! Network.writeFrame framing received connection
                | None -> ()
            }
            |> Flow.recover (fun _ -> Flow.succeed ())

        let! server = listener |> Network.serve 1 handle |> Flow.fork
        let! connection = Network.connect listener.Endpoint
        do! connection |> Network.writeFrame framing message
        let! answer = Network.readFrame framing connection
        do! Fiber.interrupt server |> Flow.ignore
        return answer
    }
    |> Flow.scoped

let lengthPrefixed = Framing.lengthPrefixed LengthPrefix.TwoBytesBigEndian 1024

let modbus =
    Framing.header
        7
        (fun header ->
            if header[2] <> 0uy || header[3] <> 0uy then
                Error "not Modbus/TCP"
            else
                let length = (int header[4] <<< 8) ||| int header[5]
                if length < 1 then Error "the length counts at least the unit id" else Ok(length - 1))
        260

// Transaction 1, protocol 0, five bytes after the length: unit 1 and four bytes of request.
let request = Array.append [| 0uy; 1uy; 0uy; 0uy; 0uy; 5uy; 1uy |] [| 3uy; 0uy; 0uy; 1uy |]
```

```fsharp run
for framing, message in [ lengthPrefixed, "ping"B; modbus, request ] do
    match echoedWith framing message |> Flow.run { Network = TestNetwork() } with
    | Exit.Success(Some answer) when answer = message -> ()
    | other -> failwith $"The framed answer did not come back: {string other}"
```

For a stream of lines or messages, use `Network.lines`, `Network.frames` or `Network.chunks`. Each reads when the
next value is asked for, so a slow program makes the sender wait and memory does not fill up. A stream that stops
early leaves the rest for the next read.
