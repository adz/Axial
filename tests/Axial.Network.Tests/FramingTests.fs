namespace Axial.Tests

open System
open System.Text
open Axial.Network
open Xunit

module FramingTests =
    let private decodeOnce framing (bytes: byte array) =
        match Framing.decode framing bytes 0 with
        | FrameResult.Message(message, used) -> message, used
        | other -> failwith $"Expected a message, got {other}"

    let private decodeInPieces framing (bytes: byte array) (pieces: int list) =
        let mutable lookedAt = 0
        let mutable position = 0
        let mutable result : (byte array * int) option = None

        for size in pieces do
            position <- position + size

            if result.IsNone then
                let available = Array.sub bytes 0 (min position bytes.Length)

                match Framing.decode framing available lookedAt with
                | FrameResult.NeedMore seen -> lookedAt <- seen
                | FrameResult.Message(message, used) -> result <- Some(message, used)
                | FrameResult.Wrong error -> failwith $"Expected a message but got {error}"

        match result with
        | Some found -> found
        | None -> failwith "No message was decoded"

    let private encoded framing message =
        match Framing.encode framing message with
        | Ok bytes -> bytes
        | Error error -> failwith $"Expected encoding to work, but got {error}"

    let private expectRoundTrip framing (message: byte array) =
        let bytes = encoded framing message
        let decoded, used = decodeOnce framing bytes
        Assert.Equal<byte array>(message, decoded)
        Assert.Equal(bytes.Length, used)

        for cut in 0 .. bytes.Length do
            let pieceDecoded, pieceUsed = decodeInPieces framing bytes [ cut; bytes.Length - cut ]
            Assert.Equal<byte array>(message, pieceDecoded)
            Assert.Equal(bytes.Length, pieceUsed)

        if bytes.Length > 0 then
            let byteByByte = decodeInPieces framing bytes (List.replicate bytes.Length 1)
            Assert.Equal<byte array>(message, byteByByte |> fst)
            Assert.Equal(bytes.Length, snd byteByByte)

    let private wrong framing (bytes: byte array) =
        match Framing.decode framing bytes 0 with
        | FrameResult.Wrong error -> error
        | other -> failwith $"Expected the framing to refuse the bytes, got {other}"

    [<Fact>]
    let ``every framing encodes and decodes a message back, however the bytes are cut`` () =
        expectRoundTrip (Framing.exactly 5) "abcde"B
        expectRoundTrip (Framing.until "\n"B 100) "hello"B
        expectRoundTrip (Framing.until "END"B 100) [||]
        expectRoundTrip (Framing.until [| 0uy; 1uy; 2uy |] 100) "hello"B
        expectRoundTrip (Framing.line 100) "hello"B
        expectRoundTrip (Framing.line 100) [||]

        for prefix in
            [ LengthPrefix.OneByte
              LengthPrefix.TwoBytesBigEndian
              LengthPrefix.TwoBytesLittleEndian
              LengthPrefix.FourBytesBigEndian
              LengthPrefix.FourBytesLittleEndian ] do
            let framing = Framing.lengthPrefixed prefix 1000

            for message in [ [||]; "a"B; "hello"B ] do
                expectRoundTrip framing message

        let modbusRest (header: byte array) =
            if header[2] <> 0uy || header[3] <> 0uy then
                Error "not Modbus/TCP"
            else
                let length = (int header[4] <<< 8) ||| int header[5]
                if length < 1 then Error "the length must count at least the unit id" else Ok(length - 1)

        let modbus = Framing.header 7 modbusRest 260
        let request = Array.append [| 0uy; 1uy; 0uy; 0uy; 0uy; 5uy; 1uy |] "abcd"B
        expectRoundTrip modbus request
        expectRoundTrip modbus (Array.append [| 0uy; 2uy; 0uy; 0uy; 0uy; 1uy; 9uy |] [||])

    [<Fact>]
    let ``a stop of several bytes finds the first stop even when it begins more than once`` () =
        let framing = Framing.until [| byte 'a'; byte 'a'; byte 'b' |] 100
        let decoded, used = decodeOnce framing [| byte 'a'; byte 'a'; byte 'a'; byte 'b' |]
        Assert.Equal<byte array>([| byte 'a' |], decoded)
        Assert.Equal(4, used)

        // A stop can cross the boundary between two pieces, including at the limit.
        let atLimit = Framing.until "END"B 5
        let bytes = "aaaaaEND"B
        let decoded, used = decodeInPieces atLimit bytes [ 6; 2 ]
        Assert.Equal<byte array>("aaaaa"B, decoded)
        Assert.Equal(8, used)

    [<Fact>]
    let ``several messages in one piece are decoded one after another`` () =
        let decodeMany framing (bytes: byte array) =
            let messages = ResizeArray<byte array>()
            let mutable rest = bytes
            let mutable guard = 0

            while rest.Length > 0 && guard < 100 do
                guard <- guard + 1

                match Framing.decode framing rest 0 with
                | FrameResult.Message(message, used) ->
                    messages.Add message
                    rest <- Array.sub rest used (rest.Length - used)
                | other -> failwith $"Expected a message but got {other}"

            messages |> Seq.toList

        let lineMessages = decodeMany (Framing.line 100) "one\ntwo\nthree\n"B
        Assert.Equal<byte array list>([ "one"B; "two"B; "three"B ], lineMessages)

        let prefix = Framing.lengthPrefixed LengthPrefix.TwoBytesBigEndian 100
        let several = Array.concat [ encoded prefix "one"B; encoded prefix "two"B; encoded prefix [||] ]
        Assert.Equal<byte array list>([ "one"B; "two"B; [||] ], decodeMany prefix several)

    [<Fact>]
    let ``at the limit is accepted and one above is refused as soon as it is known`` () =
        let until = Framing.until "END"B 5
        expectRoundTrip until "12345"B
        Assert.Equal(Error(FrameError.TooLong 5), Framing.encode until "123456"B)
        Assert.Equal(FrameError.TooLong 5, wrong until "123456"B)
        Assert.Equal(FrameError.TooLong 5, wrong until "123456"B)

        let line = Framing.line 5
        expectRoundTrip line "12345"B
        Assert.Equal(Error(FrameError.TooLong 5), Framing.encode line "123456"B)
        Assert.Equal(FrameError.TooLong 5, wrong line "123456"B)
        Assert.Equal<byte array>("12345"B, fst (decodeOnce line "12345\r\n"B))
        Assert.Equal(FrameError.TooLong 5, wrong line "123456\r\n"B)

        let prefixed = Framing.lengthPrefixed LengthPrefix.TwoBytesBigEndian 5
        expectRoundTrip prefixed "12345"B
        Assert.Equal(Error(FrameError.TooLong 5), Framing.encode prefixed "123456"B)
        Assert.Equal(FrameError.TooLong 5, wrong prefixed [| 0uy; 6uy |])
        Assert.Equal(FrameResult.NeedMore 2, Framing.decode prefixed [| 0uy; 5uy |] 0)

        let header = Framing.header 2 (fun _ -> Ok 8) 10
        expectRoundTrip header [| 0uy; 0uy; 1uy; 2uy; 3uy; 4uy; 5uy; 6uy; 7uy; 8uy |]
        Assert.Equal(Error(FrameError.TooLong 10), Framing.encode header (Array.zeroCreate 11))
        Assert.Equal(FrameError.TooLong 10, wrong (Framing.header 1 (fun _ -> Ok 10) 10) [| 0uy |])

    [<Fact>]
    let ``length prefixes count what follows in their own width and byte order`` () =
        let encodedWith prefix message = encoded (Framing.lengthPrefixed prefix 100) message
        Assert.Equal<byte array>([| 1uy; byte 'a' |], encodedWith LengthPrefix.OneByte "a"B)
        Assert.Equal<byte array>([| 0uy; 1uy; byte 'a' |], encodedWith LengthPrefix.TwoBytesBigEndian "a"B)
        Assert.Equal<byte array>([| 1uy; 0uy; byte 'a' |], encodedWith LengthPrefix.TwoBytesLittleEndian "a"B)

        Assert.Equal<byte array>(
            [| 0uy; 0uy; 0uy; 1uy; byte 'a' |],
            encodedWith LengthPrefix.FourBytesBigEndian "a"B
        )

        Assert.Equal<byte array>(
            [| 1uy; 0uy; 0uy; 0uy; byte 'a' |],
            encodedWith LengthPrefix.FourBytesLittleEndian "a"B
        )

        let big = Framing.lengthPrefixed LengthPrefix.FourBytesBigEndian Int32.MaxValue
        let little = Framing.lengthPrefixed LengthPrefix.FourBytesLittleEndian Int32.MaxValue
        Assert.Equal(Ok [| 0uy; 0uy; 0uy; 0uy |], Framing.encode big [||])
        Assert.Equal(FrameResult.NeedMore 4, Framing.decode big [| 0x7Fuy; 0xFFuy; 0xFFuy; 0xFFuy |] 0)
        Assert.Equal(FrameResult.NeedMore 4, Framing.decode little [| 0xFFuy; 0xFFuy; 0xFFuy; 0x7Fuy |] 0)
        Assert.Equal(FrameResult.Wrong(FrameError.TooLong Int32.MaxValue), Framing.decode big [| 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy |] 0)
        Assert.Equal(FrameResult.Wrong(FrameError.TooLong Int32.MaxValue), Framing.decode little [| 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy |] 0)
        Assert.Equal(Error(FrameError.TooLong 255), Framing.encode (Framing.lengthPrefixed LengthPrefix.OneByte 1000) (Array.zeroCreate 256))
        expectRoundTrip (Framing.lengthPrefixed LengthPrefix.OneByte 1000) (Array.zeroCreate 255)

    [<Fact>]
    let ``line encoding refuses line feeds and a carriage return at its end`` () =
        let line = Framing.line 100
        Assert.True(Framing.encode line "a\nb"B |> Result.isError)
        Assert.True(Framing.encode line "ab\r"B |> Result.isError)
        Assert.Equal<byte array>("a"B, fst (decodeOnce line "a\nb"B))
        Assert.Equal<byte array>("a"B, fst (decodeOnce line "a\r\n"B))

    [<Fact>]
    let ``until encoding refuses a message that holds the stop or makes it appear earlier`` () =
        let aa = Framing.until "aa"B 10
        Assert.True(Framing.encode aa "a"B |> Result.isError)
        Assert.True(Framing.encode aa "xaa"B |> Result.isError)
        Assert.Equal(Error(FrameError.Bad "The message contains the stop or ends with part of it."), Framing.encode aa "xaa"B)
        Assert.Equal(Error(FrameError.Bad "The message contains the stop or ends with part of it."), Framing.encode aa "a"B)

        let ab = Framing.until "ab"B 10
        let okBytes = encoded ab "a"B
        Assert.Equal<byte array>("aab"B, okBytes)
        Assert.Equal<byte array>("a"B, fst (decodeOnce ab okBytes))

    [<Fact>]
    let ``a header refuses with its own text and a declared length above the limit is too long`` () =
        let refusing = Framing.header 1 (fun header -> if header[0] = 1uy then Error "reserved header" else Ok 2) 10
        Assert.Equal(FrameResult.Wrong(FrameError.Bad "reserved header"), Framing.decode refusing [| 1uy |] 0)
        Assert.Equal(Error(FrameError.Bad "reserved header"), Framing.encode refusing [| 1uy; 2uy; 3uy |])
        Assert.True(Framing.encode refusing "ab"B |> Result.isError)
        Assert.Equal(FrameResult.NeedMore 2, Framing.decode refusing "ab"B 0)
        Assert.Equal(FrameResult.Message("abc"B, 3), Framing.decode refusing "abc"B 0)
        Assert.Equal(FrameResult.Wrong(FrameError.TooLong 10), Framing.decode (Framing.header 1 (fun _ -> Ok 10) 10) [| 0uy |] 0)

    [<Fact>]
    let ``constructors refuse nonsense`` () =
        Assert.Throws<ArgumentException>(fun () -> Framing.exactly 0 |> ignore) |> ignore
        Assert.Throws<ArgumentException>(fun () -> Framing.exactly -1 |> ignore) |> ignore
        Assert.Throws<ArgumentException>(fun () -> Framing.until [||] 10 |> ignore) |> ignore
        Assert.Throws<ArgumentException>(fun () -> Framing.until "x"B 0 |> ignore) |> ignore
        Assert.Throws<ArgumentException>(fun () -> Framing.line 0 |> ignore) |> ignore
        Assert.Throws<ArgumentException>(fun () -> Framing.lengthPrefixed LengthPrefix.OneByte 0 |> ignore) |> ignore
        Assert.Throws<ArgumentException>(fun () -> Framing.header 0 (fun _ -> Ok 0) 10 |> ignore) |> ignore
        Assert.Throws<ArgumentException>(fun () -> Framing.header 11 (fun _ -> Ok 0) 10 |> ignore) |> ignore
        Assert.Throws<ArgumentException>(fun () -> Framing.header 2 Unchecked.defaultof<byte array -> Result<int, string>> 10 |> ignore)
        |> ignore

    [<Fact>]
    let ``decoding resumes at lookedAt and does not look at earlier bytes again`` () =
        let stop = [| byte 'E'; byte 'N'; byte 'D' |]
        let framed = Framing.until stop 1000
        let mutable bytes = Array.create 10 (byte 'a')

        match Framing.decode framed bytes 0 with
        | FrameResult.NeedMore seen ->
            Assert.Equal(10, seen)
            // More than stop.Length - 1 bytes before seen changes; a decoder that starts at 0 finds this stop.
            bytes[0] <- byte 'E'
            bytes[1] <- byte 'N'
            bytes[2] <- byte 'D'
            Assert.Equal(FrameResult.NeedMore seen, Framing.decode framed bytes seen)
        | other -> failwith $"Expected NeedMore, got {other}"

        let lines = Framing.line 1000
        let mutable lineBytes = Array.create 10 (byte 'a')

        match Framing.decode lines lineBytes 0 with
        | FrameResult.NeedMore seen ->
            Assert.Equal(10, seen)
            // A line feed before seen is already looked at; a decoder that starts at 0 finds it.
            lineBytes[0] <- 10uy
            Assert.Equal(FrameResult.NeedMore seen, Framing.decode lines lineBytes seen)
        | other -> failwith $"Expected NeedMore, got {other}"

    [<Fact>]
    let ``a long message arriving byte by byte is decoded once with a stop across pieces`` () =
        let stop = [| 0uy; 1uy; 2uy |]
        let framing = Framing.until stop 100_000
        let body = Array.init 3000 (fun index -> byte (index % 200 + 3))
        let all = Array.append body stop
        let mutable lookedAt = 0
        let mutable found = false

        for length in 1 .. all.Length do
            let piece = Array.sub all 0 length

            match Framing.decode framing piece lookedAt with
            | FrameResult.NeedMore seen -> lookedAt <- seen
            | FrameResult.Message(message, used) ->
                Assert.Equal<byte array>(body, message)
                Assert.Equal(all.Length, used)
                found <- true
            | FrameResult.Wrong error -> failwith $"Expected a message but got {error}"

        Assert.True(found)
