namespace Axial.Network

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.IO.Pipes
open System.Net
open System.Net.Sockets
open System.Text
open System.Threading
open System.Threading.Tasks
open Axial

/// <summary>Where a program listens, or what it connects to. Create one with <c>Network.local</c> or <c>Network.tcp</c>.</summary>
[<RequireQualifiedAccess>]
type Endpoint =
    /// A connection that stays on this computer and is open to the same user only: a named pipe, which is a Unix socket
    /// on Linux and macOS.
    | Local of name: string
    /// A TCP host and port. To listen on every address of this computer, use the host <c>*</c>.
    | Tcp of host: string * port: int

    override this.ToString() =
        match this with
        | Local name -> name
        | Tcp(host, port) -> host + ":" + string port

/// <summary>Why a network operation failed.</summary>
[<RequireQualifiedAccess>]
type NetworkError =
    /// Nothing answered, or the connection was refused.
    | ConnectFailed of endpoint: Endpoint * reason: string
    /// The program could not start listening, for example because the port is taken.
    | ListenFailed of endpoint: Endpoint * reason: string
    /// An open connection broke, was closed on this side, or was closed by the other side in the middle of a message.
    | ConnectionLost of reason: string
    /// The other side sent a longer line than <c>Network.readLine</c> allows.
    | LineTooLong of maxBytes: int
    /// The other side sent a line that is not UTF-8.
    | NotText

    override this.ToString() =
        match this with
        | ConnectFailed(endpoint, reason) -> $"Cannot connect to {string endpoint}: {reason}"
        | ListenFailed(endpoint, reason) -> $"Cannot listen on {string endpoint}: {reason}"
        | ConnectionLost reason -> $"The connection was lost: {reason}"
        | LineTooLong maxBytes -> $"The other side sent a line of more than {string maxBytes} bytes"
        | NotText -> "The other side sent a line that is not UTF-8 text"

/// Bytes that arrived and were not asked for yet. What is added stays until it is taken, so an interrupted read loses
/// nothing.
type internal Inbox() =
    let mutable bytes = Array.zeroCreate<byte> 0
    let mutable first = 0
    let mutable count = 0

    member _.Count = count

    member _.Add(added: byte array) =
        if first + count + added.Length > bytes.Length then
            let larger = Array.zeroCreate (max (count + added.Length) (2 * count))
            Array.blit bytes first larger 0 count
            bytes <- larger
            first <- 0

        Array.blit added 0 bytes (first + count) added.Length
        count <- count + added.Length

    /// The place of a byte, looking from one that was not looked at before. -1 when it is not there.
    member _.IndexOf(value: byte, from: int) =
        match Array.IndexOf(bytes, value, first + from, count - from) with
        | -1 -> -1
        | at -> at - first

    member _.Take(length: int) =
        let taken = Array.sub bytes first length
        first <- first + length
        count <- count - length
        taken

/// <summary>
/// An open connection. It closes when the scope that opened it closes, or earlier with <c>Network.close</c>.
/// </summary>
/// <remarks>Sends from several fibers are done one after the other. Only one fiber at a time may read.</remarks>
type Connection internal
    (receive: Flow<unit, NetworkError, byte array option>,
     send: byte array -> Flow<unit, NetworkError, unit>,
     close: unit -> unit,
     turn: FlowSemaphore) =
    let inbox = Inbox()
    member internal _.Inbox = inbox
    member internal _.Receive = receive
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

    let private dispose (it: IDisposable) = Flow.sync it.Dispose

    let private connectionOf (stream: Stream) : Flow<unit, NetworkError, Connection> =
        flow {
            let! turn = Semaphore.make 1
            let chunk = Array.zeroCreate<byte> 65536

            let receive =
                attempt lost (fun stop -> task {
                    match! stream.ReadAsync(chunk.AsMemory(), stop) with
                    | 0 -> return None
                    | count -> return Some(Array.sub chunk 0 count)
                })

            let send (bytes: byte array) =
                attempt lost (fun stop -> task {
                    do! stream.WriteAsync(bytes.AsMemory(), stop)
                    do! stream.FlushAsync stop
                })

            return Connection(receive, send, stream.Dispose, turn)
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
                |> Flow.map (fun pipe -> pipe :> Stream)
            | Endpoint.Tcp(host, port) ->
                let start (client: TcpClient) (stop: CancellationToken) = client.ConnectAsync(host, port, stop).AsTask()

                attempt refused (opening (fun () -> new TcpClient(NoDelay = true)) start)
                |> Flow.map (fun client -> client.GetStream() :> Stream)

        Flow.scopeAcquireRelease opened (fun stream -> dispose stream) |> Flow.bind connectionOf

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
                    return next () :> Stream
                with :? IOException as error ->
                    // The client left before it was accepted. Its pipe cannot be used again.
                    next().Dispose()
                    return raise error
            })
            |> Flow.bind connectionOf

        Listener(endpoint, accept, (fun () -> waiting.Value.Dispose()))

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
                let! client = server.AcceptTcpClientAsync stop
                client.NoDelay <- true
                return client.GetStream() :> Stream
            })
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
                | Endpoint.Tcp(host, port) -> listenTcp host port)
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

    /// <summary>Accepts clients until it is interrupted, and handles each one in a fiber of its own.</summary>
    /// <remarks>
    /// A client's connection closes when its handler ends. Interrupting <c>serve</c> interrupts every handler and waits
    /// for its cleanup. When <c>maxClients</c> are connected, the next one waits until another leaves.
    /// </remarks>
    let serve
        (maxClients: int)
        (handle: Connection -> Flow<'env, Never, unit>)
        (listener: Listener)
        : Flow<'env, 'error, unit> =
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
                    Ok client)
                |> Flow.recover (Error >> Flow.succeed)

            while true do
                do! SemaphoreSlim.acquire places

                match! accepted with
                | Ok client ->
                    let! _ = handle client |> Flow.ensuring (close client) |> Flow.ensuring leave |> Flow.fork
                    ()
                | Error _ ->
                    // One client that failed does not end the service. The pause is for a computer out of connections.
                    do! leave |> Flow.orDie
                    do! Flow.sleep (TimeSpan.FromMilliseconds 100.)
        }
        |> Flow.scoped

    /// <summary>Closes a connection before its scope does. Closing twice does nothing.</summary>
    let close (connection: Connection) : Flow<'env, 'error, unit> = Flow.sync connection.Close

    /// <summary>Sends bytes. Interrupting it can leave the other side with a part of them.</summary>
    let send (bytes: byte array) (connection: Connection) : Flow<'env, NetworkError, unit> =
        connection.Send bytes |> Flow.localEnv ignore

    /// Waits for more bytes. False when the other side has closed the connection.
    let private more (connection: Connection) =
        connection.Receive
        |> Flow.localEnv ignore
        |> Flow.map (function
            | Some bytes ->
                connection.Inbox.Add bytes
                true
            | None -> false)

    let private cutOff = NetworkError.ConnectionLost "the other side closed it in the middle of a message"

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

    /// <summary>
    /// Receives exactly this many bytes. <c>None</c> when the other side closed the connection before the first of them.
    /// </summary>
    let receiveExactly (count: int) (connection: Connection) : Flow<'env, NetworkError, byte array option> =
        if count < 0 then invalidArg (nameof count) "The number of bytes cannot be negative."

        flow {
            let inbox = connection.Inbox
            let mutable isOpen = true

            while isOpen && inbox.Count < count do
                let! some = more connection
                isOpen <- some

            if inbox.Count >= count then return Some(inbox.Take count)
            elif inbox.Count = 0 then return None
            else return! Flow.fail cutOff
        }

    let private utf8 = UTF8Encoding(false, true)

    /// <summary>Sends a line of UTF-8 text and its line end.</summary>
    let writeLine (line: string) (connection: Connection) : Flow<'env, NetworkError, unit> =
        if line.Contains '\n' then invalidArg (nameof line) "A line cannot contain a line break."
        send (utf8.GetBytes(line + "\n")) connection

    /// <summary>
    /// Receives a line of UTF-8 text, without its line end. <c>None</c> when the other side has closed the connection.
    /// </summary>
    /// <remarks>A longer line than <c>maxBytes</c> is an error, so that nobody can fill the memory. Close the connection
    /// after an error: its place in the bytes is lost.</remarks>
    let readLine (maxBytes: int) (connection: Connection) : Flow<'env, NetworkError, string option> =
        if maxBytes < 1 then invalidArg (nameof maxBytes) "The limit must be at least one byte."

        flow {
            let inbox = connection.Inbox
            let mutable seen = 0
            let mutable ending = inbox.IndexOf(10uy, 0)
            let mutable isOpen = true

            while isOpen && ending < 0 && inbox.Count <= maxBytes do
                seen <- inbox.Count
                let! some = more connection
                isOpen <- some
                ending <- inbox.IndexOf(10uy, seen)

            if ending > maxBytes || (ending < 0 && inbox.Count > maxBytes) then
                return! Flow.fail (NetworkError.LineTooLong maxBytes)
            elif ending >= 0 then
                let bytes = inbox.Take(ending + 1)
                let length = if ending > 0 && bytes[ending - 1] = 13uy then ending - 1 else ending

                match (try Some(utf8.GetString(bytes, 0, length)) with :? DecoderFallbackException -> None) with
                | Some line -> return Some line
                | None -> return! Flow.fail NetworkError.NotText
            elif inbox.Count = 0 then
                return None
            else
                return! Flow.fail cutOff
        }

/// <summary>A network inside one test: connections go to the listeners of the same <c>TestNetwork</c>.</summary>
type TestNetwork() =
    let listeners = Dictionary<Endpoint, Queue<Connection>>()

    /// Two ends of one connection. What one sends, the other receives.
    let pair () : Flow<unit, NetworkError, Connection * Connection> =
        flow {
            let! forward = Queue.unbounded ()
            let! back = Queue.unbounded ()
            let! turn = Semaphore.make 1
            let! otherTurn = Semaphore.make 1
            let gone = NetworkError.ConnectionLost "the connection is closed"

            let ending (inward: Queue<byte array option>) (outward: Queue<byte array option>) turn (mine: bool ref) (theirs: bool ref) =
                let ended = ref false

                let receive =
                    flow {
                        if mine.Value then return! Flow.fail gone
                        elif ended.Value then return None
                        else
                            let! received = Dequeue.take inward
                            if received.IsNone then ended.Value <- true
                            if mine.Value then return! Flow.fail gone else return received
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

                Connection(receive, send, close, turn)

            let left, right = ref false, ref false
            return ending back forward turn left right, ending forward back otherTurn right left
        }

    let connect endpoint =
        flow {
            match lock listeners (fun () -> listeners.TryGetValue endpoint) with
            | true, waiting ->
                let! mine, theirs = pair ()
                let! _ = Queue.offer theirs waiting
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
                let close () = lock listeners (fun () -> listeners.Remove chosen |> ignore)
                return Listener(chosen, Dequeue.take waiting, close)
            | None -> return! Flow.fail (NetworkError.ListenFailed(endpoint, "something is listening there already"))
        }

    interface INetwork with
        member _.Connect endpoint =
            Flow.scopeAcquireRelease (connect endpoint) (fun connection -> Flow.sync connection.Close)

        member _.Listen endpoint =
            Flow.scopeAcquireRelease (listen endpoint) (fun listener -> Flow.sync listener.Close)
