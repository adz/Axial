---
title: Network
linkTitle: Network
description: Connections between programs on one computer, over TCP and over a serial line, with typed errors and a network for tests.
project: src/Axial.Network/Axial.Network.fsproj
---

# Network

`Axial.Network` connects programs: two on one computer, over TCP, or over a serial line. Install it and open `Axial.Network`:

```bash
dotnet add package Axial.Network
```

A connection and a listener belong to the scope that opened them and close with it. `TestNetwork` connects the clients
and servers of one test in memory. The package needs .NET 8 or later. It does not offer UDP, TLS or name
lookup.

## Guides

1. [Send lines](/network/network.html): a server and a client that exchange lines.
2. [Frames and messages](/network/framing.html): choose where a message ends, and read or write messages.
3. [Handle failures](/network/problems.html): limits, lost connections, retries, and tests without a port.

## Reference

The [Network API](/network/api/Axial.Network.Network.html) lists the operations by task.
