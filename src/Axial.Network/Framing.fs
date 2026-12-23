namespace Axial.Network

open System

/// <summary>The number of bytes in a length prefix and the order of its bytes.</summary>
[<RequireQualifiedAccess>]
type LengthPrefix =
    | OneByte
    | TwoBytesBigEndian
    | TwoBytesLittleEndian
    | FourBytesBigEndian
    | FourBytesLittleEndian

    override this.ToString() =
        match this with
        | OneByte -> "one byte"
        | TwoBytesBigEndian -> "two bytes, big endian"
        | TwoBytesLittleEndian -> "two bytes, little endian"
        | FourBytesBigEndian -> "four bytes, big endian"
        | FourBytesLittleEndian -> "four bytes, little endian"

/// <summary>Why a message does not fit its framing.</summary>
[<RequireQualifiedAccess>]
type FrameError =
    /// The message is longer than the limit in bytes.
    | TooLong of maxBytes: int
    /// The message breaks a rule of its framing, or a header refused it.
    | Bad of reason: string

    override this.ToString() =
        match this with
        | TooLong maxBytes -> $"The message is longer than {string maxBytes} bytes"
        | Bad reason -> reason

/// <summary>What decoding the bytes so far found.</summary>
[<RequireQualifiedAccess>]
type FrameResult =
    /// The framing needs more bytes. <c>lookedAt</c> is how many of the bytes so far have been examined.
    | NeedMore of lookedAt: int
    /// A message and how many bytes it used up, including its stop or prefix.
    | Message of message: byte array * used: int
    /// The bytes cannot become a message.
    | Wrong of error: FrameError

    override this.ToString() =
        match this with
        | NeedMore lookedAt -> $"Need more bytes after {string lookedAt}"
        | Message(message, used) -> $"A message of {string message.Length} bytes used {string used}"
        | Wrong error -> error.ToString()

/// <summary>Where a message ends in a stream of bytes. Create one with <c>Framing.exactly</c>, <c>Framing.until</c>,
/// <c>Framing.line</c>, <c>Framing.lengthPrefixed</c> or <c>Framing.header</c>.</summary>
type Framing =
    private
    | Exactly of count: int
    | Until of stop: byte array * maxBytes: int * table: int array
    | Line of maxBytes: int
    | LengthPrefixed of prefix: LengthPrefix * maxBytes: int
    | Header of headerSize: int * restOf: (byte array -> Result<int, string>) * maxBytes: int

/// <summary>Where a message ends, and how to add or remove that border.</summary>
[<RequireQualifiedAccess>]
module Framing =
    let private stopTable (stop: byte array) =
        let table = Array.zeroCreate<int> stop.Length
        let mutable matched = 0

        for index in 1 .. stop.Length - 1 do
            while matched > 0 && stop[index] <> stop[matched] do
                matched <- table[matched - 1]

            if stop[index] = stop[matched] then
                matched <- matched + 1

            table[index] <- matched

        table

    let private prefixSize prefix =
        match prefix with
        | LengthPrefix.OneByte -> 1
        | LengthPrefix.TwoBytesBigEndian
        | LengthPrefix.TwoBytesLittleEndian -> 2
        | LengthPrefix.FourBytesBigEndian
        | LengthPrefix.FourBytesLittleEndian -> 4

    let private prefixCapacity prefix =
        match prefix with
        | LengthPrefix.OneByte -> 255
        | LengthPrefix.TwoBytesBigEndian
        | LengthPrefix.TwoBytesLittleEndian -> 65535
        | LengthPrefix.FourBytesBigEndian
        | LengthPrefix.FourBytesLittleEndian -> Int32.MaxValue

    let private readLength prefix (bytes: ReadOnlySpan<byte>) : uint64 =
        match prefix with
        | LengthPrefix.OneByte -> uint64 bytes[0]
        | LengthPrefix.TwoBytesBigEndian -> (uint64 bytes[0] <<< 8) ||| uint64 bytes[1]
        | LengthPrefix.TwoBytesLittleEndian -> uint64 bytes[0] ||| (uint64 bytes[1] <<< 8)
        | LengthPrefix.FourBytesBigEndian ->
            (uint64 bytes[0] <<< 24)
            ||| (uint64 bytes[1] <<< 16)
            ||| (uint64 bytes[2] <<< 8)
            ||| uint64 bytes[3]
        | LengthPrefix.FourBytesLittleEndian ->
            uint64 bytes[0]
            ||| (uint64 bytes[1] <<< 8)
            ||| (uint64 bytes[2] <<< 16)
            ||| (uint64 bytes[3] <<< 24)

    let private writeLength prefix (target: Span<byte>) (length: int) =
        match prefix with
        | LengthPrefix.OneByte -> target[0] <- byte length
        | LengthPrefix.TwoBytesBigEndian ->
            target[0] <- byte(length >>> 8)
            target[1] <- byte length
        | LengthPrefix.TwoBytesLittleEndian ->
            target[0] <- byte length
            target[1] <- byte(length >>> 8)
        | LengthPrefix.FourBytesBigEndian ->
            target[0] <- byte(length >>> 24)
            target[1] <- byte(length >>> 16)
            target[2] <- byte(length >>> 8)
            target[3] <- byte length
        | LengthPrefix.FourBytesLittleEndian ->
            target[0] <- byte length
            target[1] <- byte(length >>> 8)
            target[2] <- byte(length >>> 16)
            target[3] <- byte(length >>> 24)

    /// <summary>A message of exactly this many bytes, at least one.</summary>
    let exactly (count: int) : Framing =
        if count < 1 then invalidArg (nameof count) "The number of bytes must be at least one."
        Exactly count

    /// <summary>Bytes up to the stop, which may be several bytes and is not part of the message. The message is at most
    /// <c>maxBytes</c> bytes, without the stop.</summary>
    let until (stop: byte array) (maxBytes: int) : Framing =
        if isNull stop || stop.Length = 0 then
            invalidArg (nameof stop) "The stop must be at least one byte."

        if maxBytes < 1 then invalidArg (nameof maxBytes) "The limit must be at least one byte."

        let stop = Array.copy stop
        Until(stop, maxBytes, stopTable stop)

    /// <summary>A line of bytes ending at LF, with a CR before the LF dropped. The message is at most <c>maxBytes</c>
    /// bytes, without the LF or a dropped CR.</summary>
    let line (maxBytes: int) : Framing =
        if maxBytes < 1 then invalidArg (nameof maxBytes) "The limit must be at least one byte."
        Line maxBytes

    /// <summary>A message whose length comes first, in the prefix's width and byte order. The length counts what follows
    /// the prefix, which is at most <c>maxBytes</c> bytes.</summary>
    let lengthPrefixed (prefix: LengthPrefix) (maxBytes: int) : Framing =
        if maxBytes < 1 then invalidArg (nameof maxBytes) "The limit must be at least one byte."
        LengthPrefixed(prefix, maxBytes)

    /// <summary>A message whose header of <c>headerSize</c> bytes says with <c>restOf</c> how many bytes follow it. The
    /// message includes the header and is at most <c>maxBytes</c> bytes in all.</summary>
    /// <remarks><c>restOf</c> reads the whole header and returns the number of bytes that follow it. Use this for a
    /// protocol whose header carries a length plus other fields, where <c>lengthPrefixed</c> does not fit.</remarks>
    /// <example>
    /// <code>
    /// // A one-byte header: its value is the number of bytes that follow.
    /// let framing = Framing.header 1 (fun header -&gt; Ok(int header[0])) 255
    /// let message = Array.append [| 5uy |] "hello"B
    /// Framing.encode framing message
    /// // Ok [| 5uy; 'h'uy; 'e'uy; 'l'uy; 'l'uy; 'o'uy |]
    /// </code>
    /// </example>
    let header (headerSize: int) (restOf: byte array -> Result<int, string>) (maxBytes: int) : Framing =
        if maxBytes < 1 then invalidArg (nameof maxBytes) "The limit must be at least one byte."
        if headerSize < 1 then invalidArg (nameof headerSize) "A header must be at least one byte."

        if headerSize > maxBytes then
            invalidArg (nameof headerSize) "The header cannot be longer than the limit."

        if isNull (box restOf) then invalidArg (nameof restOf) "The header needs a rule for the bytes that follow it."
        Header(headerSize, restOf, maxBytes)

    let private scanStop (stop: byte array) (table: int array) (bytes: ReadOnlySpan<byte>) (from: int) =
        let mutable found = -1
        let mutable matched = 0
        let mutable index = from

        while found < 0 && index < bytes.Length do
            let value = bytes[index]

            while matched > 0 && stop[matched] <> value do
                matched <- table[matched - 1]

            if stop[matched] = value then matched <- matched + 1

            if matched = stop.Length then
                found <- index - stop.Length + 1
            else
                index <- index + 1

        found, matched

    /// The engine for bytes from anywhere, including a span without a copy.
    let internal decodeSpan (framing: Framing) (bytes: ReadOnlySpan<byte>) (lookedAt: int) : FrameResult =
        let seen = max 0 (min lookedAt bytes.Length)
        let available = bytes.Length

        match framing with
        | Exactly count ->
            if available < count then
                FrameResult.NeedMore available
            else
                FrameResult.Message(bytes.Slice(0, count).ToArray(), count)

        | Until(stop, maxBytes, table) ->
            // A stop can begin in the last stop.Length - 1 bytes that were seen before.
            let from = max 0 (seen - (stop.Length - 1))
            let found, matched = scanStop stop table bytes from

            if found >= 0 then
                if found > maxBytes then
                    FrameResult.Wrong(FrameError.TooLong maxBytes)
                else
                    FrameResult.Message(bytes.Slice(0, found).ToArray(), found + stop.Length)
            else
                // A future stop can start at available - matched, so that is the shortest message still possible.
                let shortest = available - matched

                if shortest > maxBytes then
                    FrameResult.Wrong(FrameError.TooLong maxBytes)
                else
                    FrameResult.NeedMore available

        | Line maxBytes ->
            let mutable ending = seen

            while ending < available && bytes[ending] <> 10uy do
                ending <- ending + 1

            if ending < available then
                let length = if ending > 0 && bytes[ending - 1] = 13uy then ending - 1 else ending

                if length > maxBytes then
                    FrameResult.Wrong(FrameError.TooLong maxBytes)
                else
                    FrameResult.Message(bytes.Slice(0, length).ToArray(), ending + 1)
            else
                let shortest =
                    if available > 0 && bytes[available - 1] = 13uy then available - 1 else available

                if shortest > maxBytes then
                    FrameResult.Wrong(FrameError.TooLong maxBytes)
                else
                    FrameResult.NeedMore available

        | LengthPrefixed(prefix, maxBytes) ->
            let size = prefixSize prefix

            if available < size then
                FrameResult.NeedMore available
            else
                let length = readLength prefix bytes

                if length > uint64 maxBytes then
                    FrameResult.Wrong(FrameError.TooLong maxBytes)
                else
                    let total = uint64 size + length

                    if uint64 available < total then
                        FrameResult.NeedMore available
                    else
                        let count = int length
                        FrameResult.Message(bytes.Slice(size, count).ToArray(), int total)

        | Header(headerSize, restOf, maxBytes) ->
            if available < headerSize then
                FrameResult.NeedMore available
            else
                match restOf (bytes.Slice(0, headerSize).ToArray()) with
                | Error reason -> FrameResult.Wrong(FrameError.Bad reason)
                | Ok rest ->
                    if rest < 0 then
                        FrameResult.Wrong(FrameError.Bad "The header says the bytes that follow are negative.")
                    else
                        let total = int64 headerSize + int64 rest

                        if total > int64 maxBytes then
                            FrameResult.Wrong(FrameError.TooLong maxBytes)
                        elif int64 available < total then
                            FrameResult.NeedMore available
                        else
                            let count = int total
                            FrameResult.Message(bytes.Slice(0, count).ToArray(), count)

    /// <summary>Works out whether the bytes so far hold a message. <c>lookedAt</c> is how many of them were examined
    /// before; pass the value from the previous <c>NeedMore</c>.</summary>
    let decode (framing: Framing) (bytes: byte array) (lookedAt: int) : FrameResult =
        if isNull bytes then invalidArg (nameof bytes) "The bytes cannot be null."
        decodeSpan framing (ReadOnlySpan bytes) lookedAt

    let private frame (message: byte array) (stop: byte array) =
        let total = int64 message.Length + int64 stop.Length
        let result = Array.zeroCreate<byte> (int total)
        Array.blit message 0 result 0 message.Length
        Array.blit stop 0 result message.Length stop.Length
        result

    /// <summary>Adds the framing's stop or length prefix to a message. Refuses a message that does not fit its
    /// framing.</summary>
    let encode (framing: Framing) (message: byte array) : Result<byte array, FrameError> =
        if isNull message then invalidArg (nameof message) "The message cannot be null."

        match framing with
        | Exactly count ->
            if message.Length <> count then
                let found, wanted = string message.Length, string count
                Error(FrameError.Bad("The message is " + found + " bytes, but it must be " + wanted + "."))
            else
                Ok(Array.copy message)

        | Until(stop, maxBytes, _) ->
            if message.Length > maxBytes then
                Error(FrameError.TooLong maxBytes)
            else
                let total = int64 message.Length + int64 stop.Length

                if total > int64 Int32.MaxValue then
                    Error(FrameError.TooLong maxBytes)
                else
                    let encoded = frame message stop
                    let first = (ReadOnlySpan encoded).IndexOf(ReadOnlySpan stop)

                    if first < message.Length then
                        Error(FrameError.Bad "The message contains the stop or ends with part of it.")
                    else
                        Ok encoded

        | Line maxBytes ->
            if message.Length > maxBytes then
                Error(FrameError.TooLong maxBytes)
            elif message.Length > 0 && message[message.Length - 1] = 13uy then
                Error(FrameError.Bad "A line cannot end with a carriage return.")
            elif (ReadOnlySpan message).IndexOf(10uy) >= 0 then
                Error(FrameError.Bad "A line cannot contain a line feed.")
            elif int64 message.Length + 1L > int64 Int32.MaxValue then
                Error(FrameError.TooLong maxBytes)
            else
                let encoded = Array.zeroCreate<byte> (message.Length + 1)
                Array.blit message 0 encoded 0 message.Length
                encoded[message.Length] <- 10uy
                Ok encoded

        | LengthPrefixed(prefix, maxBytes) ->
            if message.Length > maxBytes then
                Error(FrameError.TooLong maxBytes)
            else
                let capacity = prefixCapacity prefix

                if message.Length > capacity then
                    Error(FrameError.TooLong capacity)
                else
                    let size = prefixSize prefix

                    if int64 size + int64 message.Length > int64 Int32.MaxValue then
                        Error(FrameError.TooLong maxBytes)
                    else
                        let encoded = Array.zeroCreate<byte> (size + message.Length)
                        writeLength prefix (Span<byte>(encoded, 0, size)) message.Length
                        Array.blit message 0 encoded size message.Length
                        Ok encoded

        | Header(headerSize, restOf, maxBytes) ->
            if message.Length < headerSize then
                Error(FrameError.Bad $"The message is shorter than its {string headerSize}-byte header.")
            elif message.Length > maxBytes then
                Error(FrameError.TooLong maxBytes)
            else
                let header = Array.sub message 0 headerSize

                match restOf header with
                | Error reason -> Error(FrameError.Bad reason)
                | Ok rest ->
                    if rest < 0 then
                        Error(FrameError.Bad "The header says the bytes that follow are negative.")
                    else
                        let total = int64 headerSize + int64 rest

                        if total > int64 maxBytes then
                            Error(FrameError.TooLong maxBytes)
                        elif total <> int64 message.Length then
                            let said, found = string total, string message.Length
                            Error(FrameError.Bad("The header says the message is " + said + " bytes, but it is " + found + "."))
                        else
                            Ok(Array.copy message)
