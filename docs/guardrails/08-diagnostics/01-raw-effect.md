---
title: "raw-effect (AXG001): use explicit effect services"
linkTitle: raw-effect
description: Reports direct calls to the clock, files, randomness and other effects that a test cannot replace.
---

# raw-effect (AXG001)

## The problem

A function that calls `File.ReadAllText` reads the disk in every test, and its signature does not say so. A function
that calls `Random()` gives different answers each run, so a failing test might not fail again. Axial gives each of
these effects a service that travels in the flow. Tests swap the service; the signature shows the dependency.

```fsharp
open System.IO

/// Reported: reads the real disk; a test cannot supply the file.
let loadSettings (path: string) = File.ReadAllText path
```

```fsharp
open Axial.FileSystem

/// Fixed: the file system comes from the environment; a test passes an in-memory one.
let loadSettingsFromService (path: string) = FileSystem.readAllText path
```

The finding names the service, the environment field to add, the live implementation and the test fake.
`dotnet axial capabilities` lists every service and the APIs it replaces.

## What it reports

| Category | Reports | Use instead |
| --- | --- | --- |
| `random` | `new System.Random` | `Axial.IRandom` (`Random.nextDouble`) |
| `secure-random` | `RandomNumberGenerator` members such as `Create` and `GetBytes` | `System.Security.Cryptography` in a file that claims the `secure-random` capability |
| `guid` | `Guid.NewGuid()` | `Axial.IGuid` (`Guid.newGuid`) |
| `clock` | `DateTime` and `DateTimeOffset` date and time properties, `Stopwatch`, `Environment.TickCount`, `Task.Delay` | `Axial.IClock` (`Clock.now`, `Clock.timed`, `Clock.elapsed`), `Flow.sleep`, `Schedule` |
| `timezone` | `TimeZoneInfo.Local` | `TimeZone.local`, or `TimeZone.toLocal` with an explicit `TimeZone` value |
| `environment` | Environment variables, `MachineName`, `UserName`, `OSVersion`, `CurrentDirectory` | `ConfigSource.environment` / `Config.required` from `Axial.Configuration`, or an explicit config value passed through `'env` |
| `processors` | `Environment.ProcessorCount` | `Parallelism.ofProcessors`, and `Parallelism.count` when the code needs the number |
| `console` | Any `System.Console` member | `Axial.Console.IConsole` |
| `printf` | `printf`, `printfn`, `eprintf`, `eprintfn` | `Axial.Console` (`Console.writeLine` / `Console.writeErrorLine`) |
| `console-streams` | `stdin`, `stdout`, `stderr` | `Axial.Console.IConsole` |
| `filesystem` | Any `System.IO.File` or `System.IO.Directory` member | `Axial.FileSystem.IFileSystem` |
| `file-watcher` | `new System.IO.FileSystemWatcher` | `Axial.FileSystem.IFileSystem.Watch` |
| `process` | `Process.Start` | `Axial.Process.IProcess` |
| `http` | `new HttpClient` | `Axial.HttpClient.IHttp` with `Http.live` over one shared client |
| `websocket` | `new ClientWebSocket` | `Axial.WebSocket.IWebSocket` |
| `network` | `TcpClient`, `TcpListener`, `Socket`, `NamedPipeClientStream`, `NamedPipeServerStream`, `UdpClient` | `Axial.Network.INetwork`; for UDP, a file that claims the `network` capability |
| `sleep` | `Thread.Sleep` | `Flow.sleep`, `Schedule` |
| `blocking` | `Async.RunSynchronously`, `Task.Wait()`, `.Result`, `.GetAwaiter().GetResult()`, and blocking waits such as `Monitor.Wait`, `WaitHandle`, `SemaphoreSlim.Wait`, `Thread.Join`, `CountdownEvent.Wait`, `Barrier.SignalAndWait`, `ManualResetEventSlim.Wait` | `let!`/`do!` inside a flow; `Deferred.await`; `Flow.fork` with `Fiber.join`; `Semaphore.withPermit`; `Flow.forEachPar`, `Flow.traversePar` or `Flow.zipPar` |

It matches resolved `System.*` symbols, not text: your own type named `Random` is not reported.

Two cases are allowed:

- Reading `.Result` when the code just checked the task is complete, in the enclosing `if` or `when`, or inside a
  `ContinueWith` callback.
- `TimeZoneInfo.ConvertTimeFromUtc(utc, zone)` with a zone you pass in. Reading `TimeZoneInfo.Local` to get that zone
  is reported.

## Where raw calls belong

A file that implements a service, or tests it against the real thing, claims the capability on its `Compile` item and
can then call that capability's API:

```xml
<Compile Include="Live/Stripe.fs" AxialCapability="payments" />
```

Host files may make any raw call. Elsewhere, when no service fits yet, one call can carry an allowance:

```fsharp
let client = new System.Net.Sockets.UdpClient() // axial-allow-raw-effect: Axial.Network does not offer UDP (gap: network-udp)
```

See [the policy file](../policy-file.html), [Capabilities](../capabilities.html) and
[Fix or allow a finding](../fix-or-allow.html).
