namespace Axial.Network

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.IO.Pipes
open System.IO.Ports
open System.Net
open System.Net.Sockets
open System.Runtime.ExceptionServices
open System.Text
open System.Threading
open System.Threading.Tasks
open Axial

/// <summary>The bit that a serial line adds to each byte, with which the other side can find a mistake.</summary>
[<RequireQualifiedAccess>]
type SerialParity =
    | None
    | Even
    | Odd

/// <summary>How many stop bits follow each byte on a serial line.</summary>
[<RequireQualifiedAccess>]
type SerialStopBits =
    | One
    | Two

/// <summary>A serial port and its settings, which have to be those of the device at the other end.</summary>
/// <example>
/// <code>
/// Network.serial { SerialLine.at "/dev/ttyUSB0" 19200 with Parity = SerialParity.Even }
/// </code>
/// </example>
type SerialLine =
    { /// The name that the system gives the port: <c>/dev/ttyUSB0</c>, <c>COM3</c>.
      Port: string
      /// Bits per second.
      BaudRate: int
      /// 5 to 8.
      DataBits: int
      Parity: SerialParity
      StopBits: SerialStopBits }

    /// <summary>A port with 8 data bits, no parity and one stop bit.</summary>
    static member at (port: string) (baudRate: int) =
        { Port = port
          BaudRate = baudRate
          DataBits = 8
          Parity = SerialParity.None
          StopBits = SerialStopBits.One }

/// <summary>
/// Where a program listens, or what it connects to. Create one with <c>Network.local</c>, <c>Network.tcp</c> or
/// <c>Network.serial</c>.
/// </summary>
[<RequireQualifiedAccess>]
type Endpoint =
    /// A connection that stays on this computer and is open to the same user only: a named pipe, which is a Unix socket
    /// on Linux and macOS.
    | Local of name: string
    /// A TCP host and port. To listen on every address of this computer, use the host <c>*</c>.
    | Tcp of host: string * port: int
    /// A serial port of this computer. Both sides connect: nobody listens on a serial line.
    | Serial of SerialLine

    override this.ToString() =
        match this with
        | Local name -> name
        // An IPv6 address has colons of its own.
        | Tcp(host, port) when host.Contains ':' -> "[" + host + "]:" + string port
        | Tcp(host, port) -> host + ":" + string port
        | Serial line -> line.Port

/// <summary>Why a network operation failed.</summary>
[<RequireQualifiedAccess>]
type NetworkError =
    /// Nothing answered, or the connection was refused.
    | ConnectFailed of endpoint: Endpoint * reason: string
    /// The program could not start listening, for example because the port is taken.
    | ListenFailed of endpoint: Endpoint * reason: string
    /// An open connection broke, was closed on this side, or was closed by the other side in the middle of a message.
    | ConnectionLost of reason: string
    /// A message is longer than the framing allows.
    | MessageTooLong of maxBytes: int
    /// A message does not fit its framing, or a header refused it.
    | BadMessage of reason: string
    /// The other side sent a line that is not UTF-8.
    | NotText

    override this.ToString() =
        match this with
        | ConnectFailed(endpoint, reason) -> $"Cannot connect to {string endpoint}: {reason}"
        | ListenFailed(endpoint, reason) -> $"Cannot listen on {string endpoint}: {reason}"
        | ConnectionLost reason -> $"The connection was lost: {reason}"
        | MessageTooLong maxBytes -> $"The message is longer than {string maxBytes} bytes"
        | BadMessage reason -> $"The message is not valid: {reason}"
        | NotText -> "The other side sent a line that is not UTF-8 text"

/// Bytes that arrived and were not asked for yet. What is added stays until it is taken, so an interrupted read loses
/// nothing.
type internal Inbox() =
    /// What a quiet connection keeps, and the most that is kept once everything has been taken.
    static let smallest, largest = 4096, 65536
    let mutable bytes = Array.zeroCreate<byte> 0
    let mutable first = 0
    let mutable count = 0
    /// Twice as much after each read that filled the room, so that a long transfer does not come in small pieces.
    let mutable wanted = smallest

    let makeRoom length =
        if first + count + length > bytes.Length then
            let target =
                if count + length <= bytes.Length && count <= bytes.Length / 2 then
                    bytes
                else
                    Array.zeroCreate (max smallest (max (count + length) (2 * bytes.Length)))

            Array.blit bytes first target 0 count
            bytes <- target
            first <- 0

    member _.Count = count

    /// Free room after what is there, for a read to write into. It grows when reads fill it.
    member _.Room() : Memory<byte> =
        if count = 0 && bytes.Length < wanted then bytes <- Array.zeroCreate wanted
        elif first + count = bytes.Length then makeRoom 1

        Memory<byte>(bytes, first + count, bytes.Length - first - count)

    /// The read has written this many bytes into the room.
    member _.Arrived(length: int) =
        count <- count + length
        if first + count = bytes.Length then wanted <- min largest (2 * bytes.Length)

    member this.Add(added: byte array) =
        makeRoom added.Length
        Array.blit added 0 bytes (first + count) added.Length
        this.Arrived added.Length

    member _.View = ReadOnlySpan<byte>(bytes, first, count)

    member _.Discard(length: int) =
        first <- first + length
        count <- count - length

        if count = 0 then
            first <- 0
            if bytes.Length > largest then bytes <- Array.zeroCreate 0

    member this.Take(length: int) =
        let taken = Array.sub bytes first length
        this.Discard length
        taken

/// <summary>
/// An open connection. It closes when the scope that opened it closes, or earlier with <c>Network.close</c>.
/// </summary>
/// <remarks>
/// Sends from several fibers are done one after the other. Only one fiber at a time may read: a second one is a defect,
/// because each would get a part of the other's message.
/// </remarks>
type Connection internal
    (remote: Endpoint,
     keepAlive: TimeSpan -> unit,
     receive: Inbox -> Flow<unit, NetworkError, bool>,
     send: byte array -> Flow<unit, NetworkError, unit>,
     close: unit -> unit,
     turn: FlowSemaphore) =
    let inbox = Inbox()
    let more = receive inbox
    let mutable reading = 0

    /// <summary>
    /// The other side: for TCP its address and port, for a local connection the name that both use.
    /// </summary>
    member _.Remote = remote
    member internal _.KeepAlive(quiet: TimeSpan) = keepAlive quiet
    member internal _.StartReading() = Interlocked.CompareExchange(&reading, 1, 0) = 0
    member internal _.StopReading() = Volatile.Write(&reading, 0)
    member internal _.Inbox = inbox
    /// Adds what comes next to the inbox. False when the other side has closed.
    member internal _.More = more
    member internal _.Send(bytes: byte array) = Semaphore.withPermit turn (send bytes)
    member internal _.Close() = close ()

/// <summary>A place where a program accepts connections. It stops listening when the scope that opened it closes.</summary>
type Listener internal (endpoint: Endpoint, accept: Flow<unit, NetworkError, Connection>, close: unit -> unit) =
    /// <summary>Where it listens. After listening on TCP port 0 this holds the port that the system chose.</summary>
    member _.Endpoint = endpoint
    member internal _.Accept = accept
    member internal _.Close() = close ()

/// <summary>The network. Use <c>Network.live</c> in a program and <c>TestNetwork</c> in tests.</summary>
type INetwork =
    /// <summary>Opens a connection that the current scope closes.</summary>
    abstract Connect: endpoint: Endpoint -> Flow<unit, NetworkError, Connection>
    /// <summary>Starts listening until the current scope closes.</summary>
    abstract Listen: endpoint: Endpoint -> Flow<unit, NetworkError, Listener>

/// <summary>An environment that holds the network service.</summary>
type IHasNetwork =
    abstract Network: INetwork

module internal Live =
    let private lost (error: exn) =
        match error with
        | :? IOException
        | :? SocketException
        | :? ObjectDisposedException
        | :? InvalidOperationException -> Some(NetworkError.ConnectionLost error.Message)
        | _ -> None

    /// Runs a task and turns the failures that a network can have into errors. Any other exception is a defect.
    let private attempt (known: exn -> NetworkError option) (operation: CancellationToken -> Task<'value>) =
        Flow.attemptTask operation
        |> Flow.recover (fun error ->
            match known error with
            | Some known -> Flow.fail known
            | None -> Flow.die error)

    /// The same for reading and writing, which are often done at once. Then no task is made. `finish` runs as soon as the
    /// operation has ended, so an interruption cannot come between them.
    let private transfer
        (known: exn -> NetworkError option)
        (finish: 'value -> 'result)
        (operation: CancellationToken -> ValueTask<'value>)
        : Flow<unit, NetworkError, 'result> =
        Flow.fromValueTaskResult (fun stop ->
            let failed (error: exn) : Result<'result, NetworkError> =
                match known error with
                | Some known -> Error known
                | None ->
                    ExceptionDispatchInfo.Throw error
                    Unchecked.defaultof<_>

            try
                let started = operation stop

                if started.IsCompletedSuccessfully then
                    ValueTask<Result<'result, NetworkError>>(Ok(finish started.Result))
                else
                    ValueTask<Result<'result, NetworkError>>(task {
                        try
                            let! value = started
                            return Ok(finish value)
                        with error ->
                            return failed error
                    })
            with error ->
                ValueTask<Result<'result, NetworkError>>(failed error))

    let private dispose (it: IDisposable) = Flow.sync it.Dispose

    /// A stream with what is known of its other side. Only TCP has a socket.
    type private Opened =
        { Stream: Stream
          Remote: Endpoint
          Socket: Socket option }

        member this.IsSerial =
            match this.Remote with
            | Endpoint.Serial _ -> true
            | _ -> false

    let private overPipe endpoint (pipe: Stream) = { Stream = pipe; Remote = endpoint; Socket = None }

    let private overTcp (client: TcpClient) =
        let remote = client.Client.RemoteEndPoint :?> IPEndPoint
        // A listener on every address gives an IPv4 client in the form of IPv6.
        let address = if remote.Address.IsIPv4MappedToIPv6 then remote.Address.MapToIPv4() else remote.Address

        { Stream = client.GetStream()
          Remote = Endpoint.Tcp(address.ToString(), remote.Port)
          Socket = Some client.Client }

    let private keepAlive (socket: Socket) (quiet: TimeSpan) =
        let seconds = quiet.TotalSeconds |> ceil |> int
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, seconds)
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, max 1 (seconds / 3))
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3)
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true)

    let private connectionOf (opened: Opened) : Flow<unit, NetworkError, Connection> =
        flow {
            let stream = opened.Stream
            let! turn = Semaphore.make 1
            let! gone = Deferred.make ()

            let portGone = NetworkError.ConnectionLost "the port is gone"

            /// .NET stops working on a serial port as soon as it finds it gone, and whatever is read or written after
            /// that waits for good. So the first failure ends everything that waits and all that comes later.
            let whileThere (operation: Flow<unit, NetworkError, 'value>) =
                let ended = Deferred.await gone |> Flow.bind (fun () -> Flow.fail portGone)

                if opened.IsSerial then
                    Flow.race ended operation
                    |> Flow.tapError (fun error -> Flow.sync (fun () -> Deferred.failNow error gone |> ignore))
                else
                    operation

            let receive (inbox: Inbox) =
                let read =
                    (fun stop -> stream.ReadAsync(inbox.Room(), stop))
                    |> transfer lost (fun length ->
                        inbox.Arrived length
                        length > 0)

                if opened.IsSerial then
                    // Nobody closes a serial line in good order.
                    read |> Flow.bind (fun some -> if some then Flow.succeed true else Flow.fail portGone) |> whileThere
                else
                    read

            // A flush of a serial port waits for the wire and cannot be stopped. The write has ended when the system has
            // the bytes.
            let send (bytes: byte array) =
                let write (stop: CancellationToken) =
                    let written = stream.WriteAsync(bytes.AsMemory(), stop)

                    if written.IsCompletedSuccessfully then
                        ValueTask<unit>(())
                    else
                        ValueTask<unit>(task { do! written })

                // A pipe and a socket have nothing to flush: the system has the bytes when the write has ended.
                write |> transfer lost id |> whileThere

            let keepAlive = opened.Socket |> Option.map keepAlive |> Option.defaultValue ignore
            return Connection(opened.Remote, keepAlive, receive, send, stream.Dispose, turn)
        }

    /// Opens something that is disposed at once when opening it fails or is interrupted.
    let private opening (create: unit -> 'resource :> IDisposable) (start: 'resource -> CancellationToken -> Task) stop =
        task {
            let resource = create ()

            try
                do! start resource stop
                return resource
            with error ->
                resource.Dispose()
                return raise error
        }

    let private localName name =
        if String.IsNullOrWhiteSpace name then invalidArg (nameof name) "A local connection needs a name."
        name

    let private connect endpoint : Flow<unit, NetworkError, Connection> =
        let refused (error: exn) =
            match error with
            | :? TimeoutException -> Some(NetworkError.ConnectFailed(endpoint, "nothing is listening there"))
            | :? IOException
            | :? SocketException
            | :? UnauthorizedAccessException -> Some(NetworkError.ConnectFailed(endpoint, error.Message))
            | _ -> None

        let opened =
            match endpoint with
            | Endpoint.Local name ->
                let create () =
                    let options = PipeOptions.Asynchronous ||| PipeOptions.CurrentUserOnly
                    new NamedPipeClientStream(".", localName name, PipeDirection.InOut, options)

                // On Windows a listener has no free pipe for a moment after it accepted a client.
                attempt refused (opening create (fun pipe stop -> pipe.ConnectAsync(1000, stop)))
                |> Flow.map (overPipe endpoint)
            | Endpoint.Tcp(host, port) ->
                let start (client: TcpClient) (stop: CancellationToken) = client.ConnectAsync(host, port, stop).AsTask()

                attempt refused (opening (fun () -> new TcpClient(NoDelay = true)) start)
                |> Flow.map overTcp
            | Endpoint.Serial line ->
                let create () =
                    let parity =
                        match line.Parity with
                        | SerialParity.None -> Parity.None
                        | SerialParity.Even -> Parity.Even
                        | SerialParity.Odd -> Parity.Odd

                    let stopBits =
                        match line.StopBits with
                        | SerialStopBits.One -> StopBits.One
                        | SerialStopBits.Two -> StopBits.Two

                    new SerialPort(line.Port, line.BaudRate, parity, line.DataBits, stopBits)

                // The library says "denied" for a port that is not there too.
                let refused (error: exn) =
                    match error with
                    | :? UnauthorizedAccessException ->
                        let reason = "the port is not there, another program has it open, or this user may not open it"
                        Some(NetworkError.ConnectFailed(endpoint, reason))
                    | :? ArgumentException -> Some(NetworkError.ConnectFailed(endpoint, error.Message))
                    | error -> refused error

                attempt refused (opening create (fun port _ -> port.Open(); Task.CompletedTask))
                |> Flow.map (fun port -> { Stream = port.BaseStream; Remote = endpoint; Socket = None })

        Flow.scopeAcquireRelease opened (fun opened -> dispose opened.Stream) |> Flow.bind connectionOf

    /// Accepts again when a client had left before it was accepted.
    let rec private untilSome (accept: Flow<unit, NetworkError, Opened option>) : Flow<unit, NetworkError, Opened> =
        accept
        |> Flow.bind (function
            | Some opened -> Flow.succeed opened
            | None -> untilSome accept)

    let private listenLocal endpoint name =
        let create () =
            new NamedPipeServerStream(
                localName name,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous ||| PipeOptions.CurrentUserOnly,
                65536,
                65536
            )

        let waiting = ref (create ())

        /// The next pipe is there before the client is answered, so that another client always finds one.
        let next () =
            let current = waiting.Value
            waiting.Value <- create ()
            current

        let accept =
            attempt lost (fun stop -> task {
                try
                    do! waiting.Value.WaitForConnectionAsync stop
                    return Some(overPipe endpoint (next ()))
                with :? IOException ->
                    // The client left before it was accepted. Its pipe cannot be used again.
                    next().Dispose()
                    return None
            })
            |> untilSome
            |> Flow.bind connectionOf

        Listener(endpoint, accept, (fun () -> waiting.Value.Dispose()))

    /// The client went away between asking and being accepted, which says nothing about the listener.
    let private hasLeft (error: SocketException) =
        match error.SocketErrorCode with
        | SocketError.ConnectionAborted
        | SocketError.ConnectionReset
        | SocketError.NotConnected -> true
        | _ -> false

    let private listenTcp host port =
        let address =
            match host with
            | "*" -> IPAddress.IPv6Any
            | host ->
                match IPAddress.TryParse host with
                | true, address -> address
                | false, _ -> (Dns.GetHostAddresses host)[0]

        let server = new TcpListener(address, port)

        try
            if host = "*" then server.Server.DualMode <- true
            server.Start()
        with _ ->
            server.Dispose()
            reraise ()

        let accept =
            attempt lost (fun stop -> task {
                let mutable client: TcpClient = null

                try
                    let! next = server.AcceptTcpClientAsync stop
                    client <- next
                    client.NoDelay <- true
                    return Some(overTcp client)
                with :? SocketException as error when hasLeft error ->
                    if not (isNull client) then client.Dispose()
                    return None
            })
            |> untilSome
            |> Flow.bind connectionOf

        let endpoint = Endpoint.Tcp(host, (server.LocalEndpoint :?> IPEndPoint).Port)
        Listener(endpoint, accept, server.Dispose)

    let private listen endpoint =
        let failed (error: exn) =
            match error with
            | :? IOException
            | :? SocketException
            | :? UnauthorizedAccessException -> Flow.fail (NetworkError.ListenFailed(endpoint, error.Message))
            | error -> Flow.die error

        let start =
            Flow.attemptBlocking (fun _ ->
                match endpoint with
                | Endpoint.Local name -> listenLocal endpoint name
                | Endpoint.Tcp(host, port) -> listenTcp host port
                | Endpoint.Serial _ -> raise (IOException "nobody listens on a serial line; connect to it on both sides"))
            |> Flow.recover failed

        Flow.scopeAcquireRelease start (fun listener -> Flow.sync listener.Close)

    let service =
        { new INetwork with
            member _.Connect endpoint = connect endpoint
            member _.Listen endpoint = listen endpoint }

/// <summary>Connections between programs: on one computer, or over TCP.</summary>
[<RequireQualifiedAccess>]
module Network =
    /// <summary>The network of this computer.</summary>
    let live: INetwork = Live.service

    /// <summary>The network service of the environment.</summary>
    let service<'env, 'error when 'env :> IHasNetwork> : Flow<'env, 'error, INetwork> = Flow.envWith _.Network

    /// <summary>A name on this computer, open to the same user only.</summary>
    let local (name: string) : Endpoint =
        if String.IsNullOrWhiteSpace name then invalidArg (nameof name) "A local connection needs a name."
        Endpoint.Local name

    /// <summary>A TCP host and port. Port 0 lets the system choose one to listen on.</summary>
    let tcp (host: string) (port: int) : Endpoint =
        if String.IsNullOrWhiteSpace host then invalidArg (nameof host) "A TCP endpoint needs a host."

        if port < IPEndPoint.MinPort || port > IPEndPoint.MaxPort then
            invalidArg (nameof port) "A TCP port is a number from 0 to 65535."

        Endpoint.Tcp(host, port)

    /// <summary>A serial port. Start from <c>SerialLine.at</c>, which has the usual settings.</summary>
    let serial (line: SerialLine) : Endpoint =
        if String.IsNullOrWhiteSpace line.Port then invalidArg (nameof line) "A serial line needs the name of a port."
        Endpoint.Serial line

    /// <summary>Connects. The connection closes when the current scope closes.</summary>
    /// <remarks>
    /// It tries once. For a local endpoint that takes up to a second. TCP waits as long as the system does, which can be
    /// minutes when a computer does not answer, so limit it with <c>Flow.timeout</c>.
    /// </remarks>
    let connect<'env when 'env :> IHasNetwork> (endpoint: Endpoint) : Flow<'env, NetworkError, Connection> =
        service |> Flow.bind (fun network -> network.Connect endpoint |> Flow.localEnv ignore)

    /// <summary>Starts to listen. It stops when the current scope closes. Clients can connect as soon as this returns.</summary>
    let listen<'env when 'env :> IHasNetwork> (endpoint: Endpoint) : Flow<'env, NetworkError, Listener> =
        service |> Flow.bind (fun network -> network.Listen endpoint |> Flow.localEnv ignore)

    let private closing (connection: Connection) : Flow<'env, Never, unit> = Flow.sync connection.Close

    /// <summary>Waits for the next client. Its connection closes when the current scope closes.</summary>
    let accept (listener: Listener) : Flow<'env, NetworkError, Connection> =
        Flow.scopeAcquireRelease (listener.Accept |> Flow.localEnv ignore) closing

    /// <summary>
    /// Accepts clients until it is interrupted or can accept no more, and handles each one in a fiber of its own.
    /// </summary>
    /// <remarks>
    /// A client's connection closes when its handler ends. Interrupting <c>serve</c> interrupts every handler and waits
    /// for its cleanup. When <c>maxClients</c> are connected, the next one waits until another leaves. A client that
    /// leaves early does not end the service. When accepting itself fails, for example because the computer is out of
    /// connections or the listener is closed, <c>serve</c> interrupts the handlers and fails with that error; to go on,
    /// listen and serve again with <c>Flow.retry</c>.
    /// </remarks>
    /// <example>
    /// <code>
    /// let echo (connection: Connection) : Flow&lt;'env, Never, unit&gt; when 'env :&gt; IHasNetwork =
    ///     flow {
    ///         match! Network.readLine 1024 connection with
    ///         | Some line -&gt; do! Network.writeLine ("you said " + line) connection
    ///         | None -&gt; ()
    ///     }
    ///     |&gt; Flow.recover (fun _ -&gt; Flow.succeed ())
    ///
    /// let served =
    ///     flow {
    ///         let! listener = Network.listen (Network.tcp "127.0.0.1" 0)
    ///         let! server = listener |&gt; Network.serve 50 echo |&gt; Flow.fork
    ///         let! connection = Network.connect listener.Endpoint
    ///         do! Network.writeLine "hello" connection
    ///         let! reply = Network.readLine 1024 connection
    ///         do! Fiber.interrupt server |&gt; Flow.ignore
    ///         return reply
    ///     }
    ///     |&gt; Flow.scoped
    /// </code>
    /// </example>
    let serve
        (maxClients: int)
        (handle: Connection -> Flow<'env, Never, unit>)
        (listener: Listener)
        : Flow<'env, NetworkError, unit> =
        if maxClients < 1 then invalidArg (nameof maxClients) "A server needs room for at least one client."

        flow {
            let places = new SemaphoreSlim(maxClients)
            let leave = Flow.sync (fun () -> places.Release() |> ignore)

            // Clients that are connected, so that also one whose fiber never gets to start is closed at the end.
            let clients = ConcurrentDictionary<Connection, unit>()

            let close (client: Connection) : Flow<'env, Never, unit> =
                Flow.sync (fun () ->
                    client.Close()
                    let mutable known = ()
                    clients.TryRemove(client, &known) |> ignore)

            do! Flow.scopeFinalizer (Flow.sync (fun () -> for client in clients.Keys do client.Close()))

            let accepted =
                listener.Accept
                |> Flow.localEnv ignore
                |> Flow.map (fun client ->
                    clients[client] <- ()
                    client)

            while true do
                do! SemaphoreSlim.acquire places

                let! client = accepted
                let! _ = handle client |> Flow.ensuring (close client) |> Flow.ensuring leave |> Flow.fork
                ()
        }
        |> Flow.scoped

    /// <summary>Closes a connection before its scope does. Closing twice does nothing.</summary>
    let close (connection: Connection) : Flow<'env, 'error, unit> = Flow.sync connection.Close

    /// <summary>
    /// Finds out when the other computer has gone without closing the connection, as when it loses power or a cable is
    /// pulled. When nothing arrived for this long the system asks whether it is still there, and without an answer to
    /// three questions the connection is lost, after twice this time at most.
    /// </summary>
    /// <remarks>
    /// It works in whole seconds, and does nothing on a local connection. It says that the other computer answers, not
    /// that its program does, so a request still needs a time limit, such as <c>Flow.timeout</c>.
    /// </remarks>
    let keepAlive (quiet: TimeSpan) (connection: Connection) : Flow<'env, NetworkError, unit> =
        if quiet < TimeSpan.FromSeconds 1. || quiet > TimeSpan.FromHours 9. then
            invalidArg (nameof quiet) "The quiet time is from one second to nine hours."

        Flow.attemptBlocking (fun _ -> connection.KeepAlive quiet)
        |> Flow.recover (fun error -> Flow.fail (NetworkError.ConnectionLost error.Message))

    /// <summary>Sends bytes. Interrupting it can leave the other side with a part of them.</summary>
    let send (bytes: byte array) (connection: Connection) : Flow<'env, NetworkError, unit> =
        connection.Send bytes |> Flow.localEnv ignore

    /// Refuses a second reader. The flag is set inside what is ensured, so an interruption cannot leave it behind.
    let private reading (connection: Connection) (work: Flow<'env, NetworkError, 'value>) =
        let guarded = work |> Flow.ensuring (Flow.sync connection.StopReading)

        Flow.delay (fun () ->
            if connection.StartReading() then
                guarded
            else
                Flow.die (InvalidOperationException "Another fiber is reading from this connection. Only one can."))

    /// Waits for more bytes. False when the other side has closed the connection.
    let private more (connection: Connection) =
        connection.More |> Flow.localEnv ignore

    let private cutOff = NetworkError.ConnectionLost "the other side closed it in the middle of a message"

    let private messageError (error: FrameError) =
        match error with
        | FrameError.TooLong maxBytes -> NetworkError.MessageTooLong maxBytes
        | FrameError.Bad reason -> NetworkError.BadMessage reason

    /// <summary>
    /// Receives the bytes that are there, and waits when there are none. <c>None</c> when the other side has closed the
    /// connection. TCP does not keep the borders between sends, so one receive can hold a part of a message or several.
    /// </summary>
    let receive (connection: Connection) : Flow<'env, NetworkError, byte array option> =
        flow {
            let inbox = connection.Inbox
            let! some = if inbox.Count > 0 then Flow.succeed true else more connection
            return if some then Some(inbox.Take inbox.Count) else None
        }
        |> reading connection

    let private readFrameResult (framing: Framing) (connection: Connection) : Flow<'env, NetworkError, byte array option> =
        flow {
            let inbox = connection.Inbox
            let mutable lookedAt = 0
            let mutable isOpen = true
            let mutable outcome : Result<byte array option, NetworkError> option = None

            while outcome.IsNone do
                match Framing.decodeSpan framing inbox.View lookedAt with
                | FrameResult.NeedMore seen ->
                    lookedAt <- seen

                    if isOpen then
                        let! some = more connection
                        isOpen <- some
                    elif inbox.Count = 0 then
                        outcome <- Some(Ok None)
                    else
                        outcome <- Some(Error cutOff)
                | FrameResult.Message(message, used) ->
                    inbox.Discard used
                    outcome <- Some(Ok(Some message))
                | FrameResult.Wrong error -> outcome <- Some(Error(messageError error))

            match outcome.Value with
            | Ok message -> return message
            | Error error -> return! Flow.fail error
        }

    /// <summary>
    /// Receives one message in the framing, without its stop or length prefix. <c>None</c> when the other side has
    /// closed the connection between messages.
    /// </summary>
    /// <remarks>A message longer than the framing allows is an error as soon as that is known, before its bytes are
    /// kept. Close the connection after an error: its place in the bytes is lost.</remarks>
    /// <example>
    /// <code>
    /// // One 4-byte big-endian length, then that many message bytes.
    /// let framing = Framing.lengthPrefixed LengthPrefix.FourBytesBigEndian 1024
    ///
    /// let received =
    ///     flow {
    ///         let! listener = Network.listen (Network.tcp "127.0.0.1" 0)
    ///         let! client = Network.connect listener.Endpoint
    ///         let! server = Network.accept listener
    ///         do! Network.writeFrame framing "hello"B client
    ///         return! Network.readFrame framing server
    ///     }
    ///     |&gt; Flow.scoped
    /// </code>
    /// </example>
    let readFrame (framing: Framing) (connection: Connection) : Flow<'env, NetworkError, byte array option> =
        readFrameResult framing connection |> reading connection

    /// <summary>
    /// Receives exactly this many bytes. <c>None</c> when the other side closed the connection before the first of them.
    /// </summary>
    let receiveExactly (count: int) (connection: Connection) : Flow<'env, NetworkError, byte array option> =
        if count < 0 then invalidArg (nameof count) "The number of bytes cannot be negative."

        if count = 0 then
            reading connection (Flow.succeed (Some [||]))
        else
            readFrame (Framing.exactly count) connection

    let private utf8 = UTF8Encoding(false, true)

    /// <summary>Sends one message in the framing, adding its stop or length prefix.</summary>
    /// <remarks>A message that does not fit the framing fails with the same typed error that <c>readFrame</c> reports,
    /// and nothing is sent. Interrupting the send can leave the other side with part of the message.</remarks>
    /// <example>
    /// <code>
    /// let framing = Framing.lengthPrefixed LengthPrefix.FourBytesBigEndian 1024
    ///
    /// let sent =
    ///     flow {
    ///         let! listener = Network.listen (Network.tcp "127.0.0.1" 0)
    ///         let! client = Network.connect listener.Endpoint
    ///         let! server = Network.accept listener
    ///         do! Network.writeFrame framing "hello"B client
    ///         let! message = Network.readFrame framing server
    ///         do! Network.close client
    ///         return message
    ///     }
    ///     |&gt; Flow.scoped
    /// </code>
    /// </example>
    let writeFrame (framing: Framing) (message: byte array) (connection: Connection) : Flow<'env, NetworkError, unit> =
        match Framing.encode framing message with
        | Ok bytes -> send bytes connection
        | Error error -> Flow.fail (messageError error)

    /// <summary>Sends a line of UTF-8 text and its line end.</summary>
    let writeLine (line: string) (connection: Connection) : Flow<'env, NetworkError, unit> =
        if line.Contains '\n' then invalidArg (nameof line) "A line cannot contain a line break."
        writeFrame (Framing.line Int32.MaxValue) (utf8.GetBytes line) connection

    /// <summary>
    /// Receives a line of UTF-8 text, without its line end. <c>None</c> when the other side has closed the connection.
    /// </summary>
    /// <remarks>A longer line than <c>maxBytes</c> is an error, so that nobody can fill the memory. Close the connection
    /// after an error: its place in the bytes is lost.</remarks>
    let readLine (maxBytes: int) (connection: Connection) : Flow<'env, NetworkError, string option> =
        if maxBytes < 1 then invalidArg (nameof maxBytes) "The limit must be at least one byte."

        flow {
            match! readFrame (Framing.line maxBytes) connection with
            | None -> return None
            | Some bytes ->
                match (try Some(utf8.GetString bytes) with :? DecoderFallbackException -> None) with
                | Some line -> return Some line
                | None -> return! Flow.fail NetworkError.NotText
        }

    let private stream receive (connection: Connection) : FlowStream<'env, NetworkError, 'value> =
        FlowStream.unfoldFlow (fun () -> receive connection |> Flow.map (Option.map (fun value -> value, ()))) ()

    /// <summary>
    /// The bytes as they arrive, until the other side closes the connection. The pieces are not messages.
    /// </summary>
    /// <remarks>It reads when the next piece is asked for, so a slow program makes the sender wait.</remarks>
    let chunks (connection: Connection) : FlowStream<'env, NetworkError, byte array> = stream receive connection

    /// <summary>
    /// The messages in the framing, until the other side closes the connection between messages.
    /// </summary>
    /// <remarks>
    /// It reads when the next message is asked for, so a slow program makes the sender wait. A stream that stops early
    /// leaves the messages after it for the next read.
    /// </remarks>
    let frames (framing: Framing) (connection: Connection) : FlowStream<'env, NetworkError, byte array> =
        stream (readFrame framing) connection

    /// <summary>
    /// The lines that arrive, each of at most <c>maxBytes</c>, until the other side closes the connection.
    /// </summary>
    /// <remarks>
    /// It reads when the next line is asked for, so a slow program makes the sender wait. A stream that stops early
    /// leaves the lines after it for the next read.
    /// </remarks>
    let lines (maxBytes: int) (connection: Connection) : FlowStream<'env, NetworkError, string> =
        stream (readLine maxBytes) connection

/// <summary>A network inside one test: connections go to the listeners of the same <c>TestNetwork</c>.</summary>
/// <remarks>Use it in place of <c>Network.live</c> so a test needs no real port, no other process, and no wait for the
/// operating system. Connections, listeners, errors, and lost connections behave as on the live network.</remarks>
/// <example>
/// <code>
/// type App =
///     { Network: INetwork }
///     interface IHasNetwork with
///         member this.Network = this.Network
///
/// let answer = conversation |&gt; Flow.run { Network = TestNetwork() }
/// </code>
/// </example>
type TestNetwork() =
    let listeners = Dictionary<Endpoint, Queue<Connection option>>()
    let mutable clients = 0

    /// Two ends of one connection. What one sends, the other receives.
    let pair endpoint : Flow<unit, NetworkError, Connection * Connection> =
        flow {
            let! forward = Queue.unbounded ()
            let! back = Queue.unbounded ()
            let! turn = Semaphore.make 1
            let! otherTurn = Semaphore.make 1
            let gone = NetworkError.ConnectionLost "the connection is closed"

            let client = Endpoint.Tcp("client", 49152 + Interlocked.Increment &clients)

            let remoteOfClient =
                match endpoint with
                | Endpoint.Local _
                | Endpoint.Serial _ -> endpoint
                | Endpoint.Tcp _ -> client

            let ending remote (inward: Queue<byte array option>) (outward: Queue<byte array option>) turn (mine: bool ref) (theirs: bool ref) =
                let ended = ref false

                let receive (inbox: Inbox) =
                    flow {
                        if mine.Value then return! Flow.fail gone
                        elif ended.Value then return false
                        else
                            let! received = Dequeue.take inward
                            received |> Option.iter inbox.Add
                            if received.IsNone then ended.Value <- true
                            if mine.Value then return! Flow.fail gone else return received.IsSome
                    }

                let send bytes =
                    flow {
                        if mine.Value || theirs.Value then return! Flow.fail gone
                        else
                            let! _ = Queue.offer (Some(Array.copy bytes)) outward
                            return ()
                    }

                let close () =
                    if not mine.Value then
                        mine.Value <- true
                        Queue.tryOffer None outward |> ignore
                        Queue.tryOffer None inward |> ignore

                Connection(remote, ignore, receive, send, close, turn)

            let left, right = ref false, ref false
            return ending endpoint back forward turn left right, ending remoteOfClient forward back otherTurn right left
        }

    let connect endpoint =
        flow {
            match lock listeners (fun () -> listeners.TryGetValue endpoint) with
            | true, waiting ->
                let! mine, theirs = pair endpoint
                let! _ = Queue.offer (Some theirs) waiting
                return mine
            | false, _ -> return! Flow.fail (NetworkError.ConnectFailed(endpoint, "nothing is listening there"))
        }

    let listen endpoint =
        flow {
            let! waiting = Queue.unbounded ()

            let chosen =
                lock listeners (fun () ->
                    let chosen =
                        match endpoint with
                        | Endpoint.Tcp(host, 0) ->
                            Seq.initInfinite (fun index -> Endpoint.Tcp(host, 49152 + index))
                            |> Seq.find (listeners.ContainsKey >> not)
                        | endpoint -> endpoint

                    if listeners.TryAdd(chosen, waiting) then Some chosen else None)

            match chosen with
            | Some chosen ->
                let close () =
                    lock listeners (fun () -> listeners.Remove chosen |> ignore)
                    Queue.tryOffer None waiting |> ignore

                let accept =
                    flow {
                        match! Dequeue.take waiting with
                        | Some connection -> return connection
                        | None ->
                            // Whoever accepts next is told too.
                            Queue.tryOffer None waiting |> ignore
                            return! Flow.fail (NetworkError.ConnectionLost "the listener is closed")
                    }

                return Listener(chosen, accept, close)
            | None -> return! Flow.fail (NetworkError.ListenFailed(endpoint, "something is listening there already"))
        }

    interface INetwork with
        member _.Connect endpoint =
            Flow.scopeAcquireRelease (connect endpoint) (fun connection -> Flow.sync connection.Close)

        member _.Listen endpoint =
            Flow.scopeAcquireRelease (listen endpoint) (fun listener -> Flow.sync listener.Close)
