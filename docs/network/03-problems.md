---
title: Handle failures
linkTitle: Handle failures
description: Limit messages, detect lost connections, retry, and test without a port.
---

# Handle failures

Network operations fail. This page lists the errors and what to do, and how to limit messages, detect a lost
connection, retry, and test without a port.

| Error | When | What to do |
| --- | --- | --- |
| `ConnectFailed endpoint reason` | Nothing answered, or the connection was refused. | Try again, or report to the caller. |
| `ListenFailed endpoint reason` | The program could not start listening, for example the port is taken. | Choose another port, or report. |
| `ConnectionLost reason` | An open connection broke, was closed, or closed in the middle of a message. | Close and reopen the connection. |
| `MessageTooLong maxBytes` | A message is longer than the framing allows. | Close the connection; raise the limit only if that is right. |
| `BadMessage reason` | A message does not fit its framing, or a header refused it. | Close the connection. |
| `NotText` | The other side sent a line that is not UTF-8. | Close the connection. |

## Limit a message

`readLine` needs a limit, so that a client cannot fill memory with a line that never ends. After `MessageTooLong`,
`BadMessage` or `NotText`, close the connection: its place in the bytes is lost.

## Detect a lost connection

When the other computer loses power or a cable is pulled, no message arrives to say so, and a program that only waits
for data waits indefinitely. Ask the system to check a quiet connection:

```fsharp
open Axial.Network

type App =
    { Network: INetwork }
    interface IHasNetwork with
        member this.Network = this.Network

let watched : Flow<App, NetworkError, unit> =
    flow {
        let! connection = Network.connect (Network.tcp "meter.example" 502)
        do! connection |> Network.keepAlive (TimeSpan.FromSeconds 10.)
        do! connection |> Network.lines 100 |> FlowStream.runForEach ignore
    }
    |> Flow.scoped
```

After 10 seconds without data the system asks whether the other computer is there, and reading fails with
`ConnectionLost` after 20 seconds at most. The computer answers these questions, not the program on it, so give every
request a time limit as well.

A serial line says nothing when a device is switched off. When the port itself goes, as with a USB adapter that is pulled
out, reading and sending fail with `ConnectionLost`. Connect again: `ConnectFailed` says that the port is not back yet.

## Try again

`Network.connect` tries once. For TCP the system decides how long that takes, which can be minutes when a computer
does not answer, so set a limit:

```fsharp
let meter : Flow<App, NetworkError, Connection> =
    Network.connect (Network.tcp "meter.example" 502)
    |> Flow.timeout (TimeSpan.FromSeconds 3.) (NetworkError.ConnectionLost "The meter does not answer")
```

To go on after `serve` itself fails, listen and serve again with `Flow.retry`.

## Test without a port

`Network.tcp host 0` lets the system choose a port to listen on, and `listener.Endpoint` holds the choice.
`TestNetwork` connects the clients and servers of one test in memory, so a test needs no port at all.
