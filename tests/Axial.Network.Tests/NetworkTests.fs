namespace Axial.Tests

open System
open System.Text
open Axial
open Axial.Network
open Xunit

module NetworkTests =
    type Env =
        { Network: INetwork }

        interface IHasNetwork with
            member this.Network = this.Network

    /// Every kind of network that a program can use, so that the one for tests behaves as the real ones do.
    let private setting kind =
        match kind with
        | "local" -> { Network = Network.live }, Network.local ("axial-test-" + Guid.NewGuid().ToString "N")
        | "tcp" -> { Network = Network.live }, Network.tcp "127.0.0.1" 0
        | "tcp by name" -> { Network = Network.live }, Network.tcp "localhost" 0
        | _ -> { Network = TestNetwork() }, Network.tcp "server" 0

    let private run env (workflow: Flow<Env, NetworkError, 'value>) =
        workflow |> Flow.timeout (TimeSpan.FromSeconds 20.) (NetworkError.ConnectionLost "the test took too long") |> Flow.scoped |> Flow.run env

    let private answer connection = Network.readLine 1000 connection

    let private echo connection : Flow<Env, Never, unit> =
        flow {
            let mutable isOpen = true

            while isOpen do
                match! answer connection with
                | Some line -> do! Network.writeLine ("you said " + line) connection
                | None -> isOpen <- false
        }
        |> Flow.recover (fun _ -> Flow.succeed ())

    let private expect expected (exit: Exit<'value, NetworkError>) = Assert.Equal<Exit<'value, NetworkError>>(expected, exit)

    [<Theory; InlineData "local"; InlineData "tcp"; InlineData "tcp by name"; InlineData "test">]
    let ``many clients talk to one server at once`` kind =
        let env, place = setting kind

        flow {
            let! listener = Network.listen place
            let! server = listener |> Network.serve 50 echo |> Flow.fork

            let client number =
                flow {
                    let! connection = Network.connect listener.Endpoint
                    do! connection |> Network.writeLine $"{number} é"
                    let! first = answer connection
                    do! connection |> Network.writeLine "again"
                    let! second = answer connection
                    return first, second
                }
                |> Flow.scoped

            let! answers = [ 1..20 ] |> List.map client |> Flow.sequencePar
            do! Fiber.interrupt server |> Flow.ignore
            return answers
        }
        |> run env
        |> expect (Exit.Success [ for number in 1..20 -> Some $"you said {number} é", Some "you said again" ])

    [<Theory; InlineData "local"; InlineData "tcp"; InlineData "test">]
    let ``bytes arrive whole, whatever the pieces they were sent in`` kind =
        let env, place = setting kind

        flow {
            let! listener = Network.listen place
            let! client = Network.connect listener.Endpoint
            let! server = Network.accept listener
            for piece in [ "ab"; "c\r"; "\nde"; "f"; "last\n" ] do
                do! client |> Network.send (Encoding.UTF8.GetBytes piece)
            let! line = answer server
            let! bytes = Network.receiveExactly 3 server
            let! rest = answer server
            do! Network.close client
            let! ending = answer server
            let! none = Network.receiveExactly 1 server
            return line, bytes, rest, ending, none
        }
        |> run env
        |> expect (Exit.Success(Some "abc", Some "def"B, Some "last", None, None))

    [<Theory; InlineData "local"; InlineData "tcp"; InlineData "test">]
    let ``a line that is too long, cut off or not text is an error`` kind =
        let sending (bytes: byte array) =
            let env, place = setting kind

            flow {
                let! listener = Network.listen place
                let! client = Network.connect listener.Endpoint
                let! server = Network.accept listener
                do! client |> Network.send bytes
                do! Network.close client
                return! Network.readLine 5 server
            }
            |> run env

        sending "12345\n"B |> expect (Exit.Success(Some "12345"))
        sending "123456\n"B |> expect (Exit.Failure(Cause.Fail(NetworkError.MessageTooLong 5)))
        sending "1234567890"B |> expect (Exit.Failure(Cause.Fail(NetworkError.MessageTooLong 5)))
        sending [| 0xFFuy; 10uy |] |> expect (Exit.Failure(Cause.Fail NetworkError.NotText))

        // The other side keeps the connection open and never ends its line.
        let env, place = setting kind

        flow {
            let! listener = Network.listen place
            let! client = Network.connect listener.Endpoint
            let! server = Network.accept listener
            do! client |> Network.send "1234567890"B
            return! Network.readLine 5 server
        }
        |> Flow.timeout (TimeSpan.FromSeconds 5.) NetworkError.NotText
        |> run env
        |> expect (Exit.Failure(Cause.Fail(NetworkError.MessageTooLong 5)))

        match sending "123"B with
        | Exit.Failure(Cause.Fail(NetworkError.ConnectionLost _)) -> ()
        | other -> Assert.Fail $"Expected a lost connection: {string other}"

    [<Theory; InlineData "local"; InlineData "tcp"; InlineData "test">]
    let ``receiveExactly zero is an empty message without reading`` kind =
        let env, place = setting kind

        flow {
            let! listener = Network.listen place
            let! client = Network.connect listener.Endpoint
            let! server = Network.accept listener
            let! whileOpen = Network.receiveExactly 0 server
            do! Network.close client
            let! afterClose = Network.receiveExactly 0 server
            return whileOpen, afterClose
        }
        |> run env
        |> expect (Exit.Success(Some [||], Some [||]))

    [<Fact>]
    let ``writeLine refuses a carriage return at its end with a typed error`` () =
        let env, place = setting "test"

        flow {
            let! listener = Network.listen place
            let! _client = Network.connect listener.Endpoint
            let! server = Network.accept listener
            return! server |> Network.writeLine "hello\r"
        }
        |> run env
        |> function
            | Exit.Failure(Cause.Fail(NetworkError.BadMessage reason)) when reason.Contains("carriage return", StringComparison.OrdinalIgnoreCase) -> ()
            | other -> Assert.Fail $"Expected a bad message about a carriage return: {string other}"

    [<Fact>]
    let ``a line stream drops a CR LF split between two sends`` () =
        let env, place = setting "test"

        flow {
            let! listener = Network.listen place
            let! client = Network.connect listener.Endpoint
            let! server = Network.accept listener
            do! client |> Network.send "first\r"B
            do! client |> Network.send "\nsecond\n"B
            do! Network.close client
            let! lines = server |> Network.lines 100 |> FlowStream.runCollect
            return lines
        }
        |> run env
        |> expect (Exit.Success [ "first"; "second" ])

    [<Theory; InlineData "local"; InlineData "tcp"; InlineData "test">]
    let ``connecting to nobody is an error, and so it is after the listener has gone`` kind =
        let env, place = setting kind

        flow {
            let! gone = Network.listen place |> Flow.map _.Endpoint |> Flow.scoped
            return! Network.connect gone |> Flow.ignore
        }
        |> run env
        |> function
            | Exit.Failure(Cause.Fail(NetworkError.ConnectFailed _)) -> ()
            | other -> Assert.Fail $"Expected a refused connection: {string other}"

    [<Theory; InlineData "local"; InlineData "tcp"; InlineData "test">]
    let ``an interrupted read loses nothing`` kind =
        let env, place = setting kind

        flow {
            let! listener = Network.listen place
            let! client = Network.connect listener.Endpoint
            let! server = Network.accept listener
            do! client |> Network.send "first ha"B
            // Reads the first half, waits for the rest, and is stopped while it waits.
            let! stopped = answer server |> Flow.timeoutOption (TimeSpan.FromMilliseconds 200.) |> Flow.map Option.flatten
            do! client |> Network.send "lf\n"B
            let! line = answer server
            return stopped, line
        }
        |> run env
        |> expect (Exit.Success(None, Some "first half"))

    [<Theory; InlineData "local"; InlineData "tcp"; InlineData "test">]
    let ``stopping a server stops its clients' handlers and closes their connections`` kind =
        let env, place = setting kind
        let cleaned = ref 0

        flow {
            let! listener = Network.listen place
            let! arrived = Queue.unbounded ()

            let handle connection : Flow<Env, Never, unit> =
                flow {
                    let! _ = Queue.offer () arrived
                    do! answer connection |> Flow.ignore |> Flow.recover (fun _ -> Flow.succeed ())
                }
                |> Flow.ensuring (Flow.sync (fun () -> Threading.Interlocked.Increment cleaned |> ignore))

            let! server = listener |> Network.serve 10 handle |> Flow.fork
            let! first = Network.connect listener.Endpoint
            let! second = Network.connect listener.Endpoint
            do! Dequeue.take arrived
            do! Dequeue.take arrived
            do! Fiber.interrupt server |> Flow.ignore
            let! firstEnd = answer first
            let! secondEnd = answer second
            return cleaned.Value, firstEnd, secondEnd
        }
        |> run env
        |> expect (Exit.Success(2, None, None))

    [<Theory; InlineData "local"; InlineData "tcp"; InlineData "test">]
    let ``a full server lets the next client in when one leaves`` kind =
        let env, place = setting kind

        flow {
            let! listener = Network.listen place
            let! _ = listener |> Network.serve 1 echo |> Flow.fork
            let! first = Network.connect listener.Endpoint
            do! first |> Network.writeLine "one"
            let! one = answer first
            let! second = Network.connect listener.Endpoint
            do! second |> Network.writeLine "two"
            let! early = answer second |> Flow.timeoutOption (TimeSpan.FromMilliseconds 200.) |> Flow.map Option.flatten
            do! Network.close first
            let! two = answer second
            return one, early, two
        }
        |> run env
        |> expect (Exit.Success(Some "you said one", None, Some "you said two"))

    [<Theory; InlineData "tcp"; InlineData "test">]
    let ``a taken port is an error`` kind =
        let env, place = setting kind

        flow {
            let! listener = Network.listen place
            return! Network.listen listener.Endpoint |> Flow.ignore
        }
        |> run env
        |> function
            | Exit.Failure(Cause.Fail(NetworkError.ListenFailed _)) -> ()
            | other -> Assert.Fail $"Expected a taken port: {string other}"

    [<Theory; InlineData "local"; InlineData "tcp"; InlineData "test">]
    let ``using a closed connection is an error`` kind =
        let env, place = setting kind

        flow {
            let! listener = Network.listen place
            let! client = Network.connect listener.Endpoint
            do! Network.close client
            do! Network.close client
            return! client |> Network.writeLine "hello"
        }
        |> run env
        |> function
            | Exit.Failure(Cause.Fail(NetworkError.ConnectionLost _)) -> ()
            | other -> Assert.Fail $"Expected a lost connection: {string other}"

    [<Fact>]
    let ``connecting to a computer that does not answer can be stopped`` () =
        // An address kept for documentation: nothing answers there.
        let env, _ = setting "tcp"

        Network.connect (Network.tcp "192.0.2.1" 502)
        |> Flow.ignore
        |> Flow.timeout (TimeSpan.FromMilliseconds 300.) (NetworkError.ConnectionLost "gave up")
        |> run env
        |> function
            // A computer without a network refuses at once.
            | Exit.Failure(Cause.Fail(NetworkError.ConnectionLost "gave up" | NetworkError.ConnectFailed _)) -> ()
            | other -> Assert.Fail $"Expected to give up: {string other}"

    [<Theory; InlineData "local"; InlineData "tcp"; InlineData "test">]
    let ``clients that leave at once do not end the service`` kind =
        let env, place = setting kind

        flow {
            let! listener = Network.listen place

            for _ in 1..5 do
                do! Network.connect listener.Endpoint |> Flow.ignore |> Flow.scoped

            let! _ = listener |> Network.serve 2 echo |> Flow.fork
            let! client = Network.connect listener.Endpoint
            do! client |> Network.writeLine "still there?"
            return! answer client
        }
        |> run env
        |> expect (Exit.Success(Some "you said still there?"))

    [<Theory; InlineData "local"; InlineData "tcp"; InlineData "test">]
    let ``lines sent by several fibers at once do not mix`` kind =
        let env, place = setting kind
        let long = 300_000

        flow {
            let! listener = Network.listen place
            let! client = Network.connect listener.Endpoint
            let! server = Network.accept listener
            let! sending =
                [ 'a' .. 'h' ]
                |> List.map (fun letter -> client |> Network.writeLine (String(letter, long)))
                |> Flow.sequencePar
                |> Flow.fork
            let! lines = Flow.sequence [ for _ in 'a' .. 'h' -> Network.readLine long server ]
            do! Fiber.join sending |> Flow.ignore
            return lines |> List.choose id |> List.sort
        }
        |> run env
        |> function
            | Exit.Success lines ->
                Assert.True((lines = [ for letter in 'a' .. 'h' -> String(letter, long) ]), "The lines were mixed")
            | other -> Assert.Fail(string other)

    [<Theory; InlineData "local"; InlineData "tcp"; InlineData "test">]
    let ``a server that can accept nobody any more says so`` kind =
        let env, place = setting kind

        flow {
            let! closed = Network.listen place |> Flow.scoped
            do! closed |> Network.serve 10 echo
        }
        |> Flow.timeout (TimeSpan.FromSeconds 5.) (NetworkError.MessageTooLong 0)
        |> run env
        |> function
            | Exit.Failure(Cause.Fail(NetworkError.ConnectionLost _)) -> ()
            | other -> Assert.Fail $"Expected serve to end with its error: {string other}"

    [<Theory; InlineData "local"; InlineData "tcp"; InlineData "test">]
    let ``a second reader is refused, and the first goes on`` kind =
        let env, place = setting kind

        flow {
            let! listener = Network.listen place
            let! client = Network.connect listener.Endpoint
            let! server = Network.accept listener
            let! first = answer server |> Flow.fork
            do! Flow.sleep (TimeSpan.FromMilliseconds 100.)
            let! second = Network.receive server |> Flow.map ignore |> Flow.timeoutOption (TimeSpan.FromSeconds 1.) |> Flow.fork
            let! refused = Fiber.awaitExit second
            do! client |> Network.writeLine "for the first"
            let! line = Fiber.join first
            // Reading is free again when the first is done.
            do! client |> Network.writeLine "for the next"
            let! next = answer server
            return (match refused with Exit.Failure(Cause.Die _) -> "refused" | other -> string other), line, next
        }
        |> run env
        |> expect (Exit.Success("refused", Some "for the first", Some "for the next"))

    [<Theory; InlineData "local"; InlineData "tcp"; InlineData "test">]
    let ``a stream gives the lines until the other side closes, and leaves the rest when it stops early`` kind =
        let env, place = setting kind

        flow {
            let! listener = Network.listen place
            let! client = Network.connect listener.Endpoint
            let! server = Network.accept listener
            do! client |> Network.send "one\ntwo\nthree\nfour\n"B
            let! early = server |> Network.lines 100 |> FlowStream.take 2 |> FlowStream.runCollect
            let! next = answer server
            do! Network.close client
            let! rest = server |> Network.lines 100 |> FlowStream.runCollect
            return early, next, rest
        }
        |> run env
        |> expect (Exit.Success([ "one"; "two" ], Some "three", [ "four" ]))

    [<Theory; InlineData "local"; InlineData "tcp"; InlineData "test">]
    let ``frames go both ways, and a close between messages differs from one in the middle`` kind =
        let env, place = setting kind
        let framing = Framing.lengthPrefixed LengthPrefix.TwoBytesBigEndian 100

        flow {
            let! listener = Network.listen place
            let! client = Network.connect listener.Endpoint
            let! server = Network.accept listener
            do! client |> Network.writeFrame framing "one"B
            do! server |> Network.writeFrame framing "two"B
            let! fromClient = server |> Network.readFrame framing
            let! fromServer = client |> Network.readFrame framing
            do! client |> Network.writeFrame framing "three"B
            let! streamed = server |> Network.frames framing |> FlowStream.take 1 |> FlowStream.runCollect
            do! Network.close client
            let! between = server |> Network.readFrame framing
            let! client2 = Network.connect listener.Endpoint
            let! server2 = Network.accept listener
            do! client2 |> Network.send [| 0uy; 5uy; byte 'a' |]
            do! Network.close client2
            let! middle = server2 |> Network.readFrame framing |> Flow.map string |> Flow.recover (string >> Flow.succeed)
            let! client3 = Network.connect listener.Endpoint
            let! server3 = Network.accept listener
            do! client3 |> Network.send [| 0uy; 200uy |]
            do! Network.close client3
            let! tooLong = server3 |> Network.readFrame framing |> Flow.map (fun _ -> "ok") |> Flow.recover (string >> Flow.succeed)
            return fromClient, fromServer, streamed, between, middle.Contains "in the middle of a message", tooLong.Contains "longer than 100 bytes"
        }
        |> run env
        |> expect (Exit.Success(Some "one"B, Some "two"B, [ "three"B ], None, true, true))

    [<Theory; InlineData "local"; InlineData "tcp">]
    let ``a long transfer arrives in large pieces`` kind =
        let env, place = setting kind
        let length = 2_000_000

        flow {
            let! listener = Network.listen place
            let! client = Network.connect listener.Endpoint
            let! server = Network.accept listener
            let! _ = client |> Network.send (Array.replicate length 7uy) |> Flow.fork
            let mutable received = 0
            let mutable largest = 0

            while received < length do
                let! piece = Network.receive server
                let size = piece |> Option.map Array.length |> Option.defaultValue length
                received <- received + size
                largest <- max largest size

            return received, largest > 32_768
        }
        |> run env
        |> expect (Exit.Success(length, true))

    [<Theory; InlineData "local"; InlineData "tcp"; InlineData "test">]
    let ``a stream of chunks has every byte, and one of lines fails on a cut-off line`` kind =
        let env, place = setting kind

        flow {
            let! listener = Network.listen place

            let sent (bytes: byte array) =
                flow {
                    let! client = Network.connect listener.Endpoint
                    do! client |> Network.send bytes
                }
                |> Flow.scoped
                |> Flow.fork

            let! _ = sent (Array.replicate 200_000 7uy)
            let! server = Network.accept listener
            let! chunks = server |> Network.chunks |> FlowStream.runCollect
            let! _ = sent "whole\nhalf"B
            let! server = Network.accept listener
            let! cutOff = server |> Network.lines 100 |> FlowStream.runCollect |> Flow.map string |> Flow.recover (string >> Flow.succeed)
            return chunks |> Seq.sumBy Array.length, cutOff.Contains "in the middle of a message"
        }
        |> run env
        |> expect (Exit.Success(200_000, true))

    [<Fact>]
    let ``a server knows who is connected`` () =
        let remotes kind =
            let env, place = setting kind

            flow {
                let! listener = Network.listen place
                let! client = Network.connect listener.Endpoint
                let! server = Network.accept listener
                return listener.Endpoint, client.Remote, server.Remote
            }
            |> run env
            |> function
                | Exit.Success found -> found
                | other -> failwith (string other)

        let listener, ofClient, ofServer = remotes "tcp"
        Assert.Equal(listener, ofClient)

        match ofServer with
        | Endpoint.Tcp("127.0.0.1", port) when Endpoint.Tcp("127.0.0.1", port) <> listener -> ()
        | other -> Assert.Fail $"Expected the client's own address: {string other}"

        let listener, ofClient, ofServer = remotes "local"
        Assert.Equal<Endpoint list>([ listener; listener ], [ ofClient; ofServer ])
        let listener, ofClient, ofServer = remotes "test"
        Assert.Equal(listener, ofClient)
        Assert.NotEqual(listener, ofServer)
        Assert.Equal("[::1]:502", string (Network.tcp "::1" 502))

    /// The system's own list says which connections it will ask: the timer of kind 2.
    let private isWatched endpoint =
        let port = match endpoint with Endpoint.Tcp(_, port) -> port | _ -> 0

        IO.File.ReadAllLines "/proc/net/tcp"
        |> Array.exists (fun line ->
            let parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            parts[1].EndsWith(":" + port.ToString "X4") && parts[3] = "01" && parts[5].StartsWith "02:")

    [<Fact>]
    let ``keep-alive makes the system ask a quiet connection`` () =
        if OperatingSystem.IsLinux() then
            let env, place = setting "tcp"

            flow {
                let! listener = Network.listen place
                let! _ = Network.connect listener.Endpoint
                let! server = Network.accept listener
                let before = isWatched listener.Endpoint
                do! server |> Network.keepAlive (TimeSpan.FromSeconds 30.)
                return before, isWatched listener.Endpoint
            }
            |> run env
            |> expect (Exit.Success(false, true))

    [<Theory; InlineData "local"; InlineData "test">]
    let ``keep-alive does nothing where a connection cannot get lost`` kind =
        let env, place = setting kind

        flow {
            let! listener = Network.listen place
            let! client = Network.connect listener.Endpoint
            do! client |> Network.keepAlive (TimeSpan.FromSeconds 30.)
        }
        |> run env
        |> expect (Exit.Success())
