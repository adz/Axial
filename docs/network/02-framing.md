---
title: Frames and messages
linkTitle: Frames and messages
description: Choose where a message ends, and read or write lines, bytes and framed messages.
---

# Frames and messages

TCP carries bytes and does not keep the borders between sends. Choose where a message ends with a `Framing`, then
read and write messages.

## Send one message

```fsharp prepare
let shouldEqual expected actual =
    if actual <> expected then failwith $"Expected {expected}, got {actual}"
```

With a length prefix, each message is sent with its length in front. Both sides use the same framing:

```fsharp
open Axial.Network

/// Two bytes of length, then a message of at most 1,024 bytes.
let lengthPrefixed = Framing.lengthPrefixed LengthPrefix.TwoBytesBigEndian 1024

let ask (question: byte array) (connection: Connection) : Flow<unit, NetworkError, byte array option> =
    flow {
        do! connection |> Network.writeFrame lengthPrefixed question
        return! connection |> Network.readFrame lengthPrefixed
    }
```

`Framing.encode` and `Framing.decode` do the same work without a connection. The third argument of `decode` is how many
of the bytes an earlier `decode` has examined:

```fsharp run
let encoded = Framing.encode lengthPrefixed "ping"B
match encoded with
| Ok bytes ->
    match Framing.decode lengthPrefixed bytes 0 with
    | FrameResult.Message(message, used) ->
        shouldEqual "ping"B message
        shouldEqual 6 used
    | _ -> failwith "the framed bytes did not decode to one message"
| Error error -> failwith (string error)
```

`Framing.encode` refuses a message that does not fit. `Framing.decode` refuses a message longer than the limit as
soon as that is known, before its bytes are kept.

## Framing

A `Framing` value holds the rule for where a message ends. It does not depend on a connection: `Network.writeFrame`
and `Network.readFrame` apply it on a connection, and `Framing.encode` and `Framing.decode` do the same work for
bytes from any other source.

| Framing | How the end is found | Use for |
| --- | --- | --- |
| `Framing.exactly n` | exactly n bytes | fixed-size records |
| `Framing.line maxBytes` | a line feed, dropping a CR before it | text lines |
| `Framing.until stop maxBytes` | the stop bytes, which are not in the message | a byte or sequence that ends each message |
| `Framing.lengthPrefixed prefix maxBytes` | the length in the prefix, then that many bytes | binary protocols with a length before the body |
| `Framing.header size restOf maxBytes` | the length read from the header | Modbus TCP and protocols whose length is inside a header |

`maxBytes` limits the message itself, without a stop or length prefix; for `Framing.header` it counts the header too.

## Read the length from a header

`Framing.header` reads a fixed-size header and asks a function how many bytes follow it. The function can also refuse
a header it does not recognize. This example reads a Modbus TCP header:

```fsharp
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
```

## Read and write functions

| Function | What it does |
| --- | --- |
| `Network.writeLine line connection` | Sends a line of UTF-8 text with its line end. |
| `Network.readLine maxBytes connection` | Receives a line, without its line end; `None` when the other side closed. |
| `Network.send bytes connection` | Sends bytes. |
| `Network.receive connection` | Receives the bytes that are there; `None` when the other side closed. |
| `Network.writeFrame framing message connection` | Sends one message in the framing, adding its stop or length prefix. |
| `Network.readFrame framing connection` | Receives one message in the framing, without its stop or prefix. |
| `Network.receiveExactly count connection` | Receives exactly this many bytes. |

Each read returns `None` when the other side has closed the connection between messages. A connection that closes in
the middle of one fails with `ConnectionLost`. An interrupted read keeps the bytes that arrived for the next read.

Several fibers can send on one connection, and their messages do not mix. Only one can read at a time; a second
reader is a defect, because each would get a part of the other's message.

## Streams

For a sensor, a log or another program that keeps sending, read the connection as a `FlowStream`:

```fsharp
let largest (connection: Connection) : Flow<unit, NetworkError, float> =
    connection
    |> Network.lines 100
    |> FlowStream.map float
    |> FlowStream.runFold max 0.
```

`Network.lines` streams the lines, `Network.frames` the framed messages, and `Network.chunks` the bytes as they
arrive. Each reads when the next value is asked for, so a slow program makes the sender wait and memory does not fill
up. A stream that stops early leaves the rest for the next read.
