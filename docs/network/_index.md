---
title: Network
linkTitle: Network
description: Connections between programs on one computer and over TCP, with typed errors and a network for tests.
project: src/Axial.Network/Axial.Network.fsproj
---

# Network

`Axial.Network` connects programs: two on one computer, or over TCP. Install it and open `Axial.Network`:

```bash
dotnet add package Axial.Network
```

A connection and a listener belong to the scope that opened them and close with it. `TestNetwork` connects the clients
and servers of one test in memory. The package needs .NET 8 or later. It does not offer UDP, TLS, name
lookup or serial lines.

## Guides

1. [Connections](/network/network.html): serve clients, send and stream lines and bytes, notice lost connections, and
   test without a port.

## Reference

The generated [Network API](xref:M:Axial.Network.Network.connect) lists connections, listeners and error types.
