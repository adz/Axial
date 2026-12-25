namespace Axial.Tests

open System
open System.Runtime.InteropServices
open Axial
open Axial.Network
open Xunit

/// The device at the other end of a serial cable: a pseudo-terminal of Linux, whose other side is a port that a program
/// can open. It keeps no parity, so that needs a real port or an emulated one.
module private Cable =
    [<DllImport("libc", SetLastError = true)>]
    extern int posix_openpt(int flags)

    [<DllImport("libc", SetLastError = true)>]
    extern int grantpt(int cable)

    [<DllImport("libc", SetLastError = true)>]
    extern int unlockpt(int cable)

    [<DllImport("libc", SetLastError = true)>]
    extern int ptsname_r(int cable, byte[] name, unativeint length)

    [<DllImport("libc", SetLastError = true)>]
    extern nativeint read(int cable, byte[] bytes, unativeint length)

    [<DllImport("libc", SetLastError = true)>]
    extern nativeint write(int cable, byte[] bytes, unativeint length)

    [<DllImport("libc", SetLastError = true)>]
    extern int close(int cable)

type private Device() =
    let cable = Cable.posix_openpt 0x102
    let mutable isPlugged = true

    let port =
        let name = Array.zeroCreate<byte> 100

        if cable < 0 || Cable.grantpt cable <> 0 || Cable.unlockpt cable <> 0 || Cable.ptsname_r (cable, name, 100un) <> 0 then
            failwith $"No pseudo-terminal: error {Marshal.GetLastPInvokeError()}"

        Text.Encoding.ASCII.GetString(name, 0, Array.IndexOf(name, 0uy))

    member _.Port = port
    member _.Send(bytes: byte array) = Assert.Equal(nativeint bytes.Length, Cable.write (cable, bytes, unativeint bytes.Length))

    member _.Receive() =
        let bytes = Array.zeroCreate<byte> 100
        let count = Cable.read (cable, bytes, 100un)
        Array.sub bytes 0 (int count)

    member _.Unplug() =
        if isPlugged then
            isPlugged <- false
            Cable.close cable |> ignore

    interface IDisposable with
        member this.Dispose() = this.Unplug()

module SerialTests =
    type Env =
        { Network: INetwork }

        interface IHasNetwork with
            member this.Network = this.Network

    let private run network (workflow: Flow<Env, NetworkError, 'value>) =
        workflow
        |> Flow.scoped
        |> Flow.timeout (TimeSpan.FromSeconds 20.) (NetworkError.ConnectionLost "the test took too long")
        |> Flow.run { Network = network }

    let private onLinux test =
        if OperatingSystem.IsLinux() then
            use device = new Device()
            test device (Network.serial (SerialLine.at device.Port 9600))

    let private asResult (workflow: Flow<Env, NetworkError, 'value>) : Flow<Env, NetworkError, Result<'value, NetworkError>> =
        workflow |> Flow.map Ok |> Flow.recover (Error >> Flow.succeed)

    let private isLost (result: Result<'value, NetworkError>) =
        match result with
        | Error(NetworkError.ConnectionLost reason) -> reason <> "the test took too long"
        | _ -> false

    [<Fact>]
    let ``bytes go both ways over a serial port, unchanged`` () =
        onLinux (fun device place ->
            let all = [| 0uy .. 255uy |] |> Array.chunkBySize 64

            let exit =
                flow {
                    let! connection = Network.connect place
                    let mutable isSame = true

                    for part in all do
                        do! connection |> Network.send part
                        isSame <- isSame && device.Receive() = part
                        device.Send part
                        let! back = connection |> Network.receiveExactly part.Length
                        isSame <- isSame && back = Some part

                    return isSame, string connection.Remote = device.Port
                }
                |> run Network.live

            Assert.Equal(Exit.Success(true, true), exit))

    [<Fact>]
    let ``an interrupted read of a serial port loses nothing`` () =
        onLinux (fun device place ->
            let exit =
                flow {
                    let! connection = Network.connect place
                    device.Send [| 1uy; 2uy |]

                    let! early =
                        connection
                        |> Network.receiveExactly 4
                        |> Flow.timeout (TimeSpan.FromMilliseconds 200.) (NetworkError.BadMessage "too slow")
                        |> asResult

                    device.Send [| 3uy; 4uy |]
                    let! whole = connection |> Network.receiveExactly 4
                    return early, whole
                }
                |> run Network.live

            Assert.Equal(Exit.Success(Error(NetworkError.BadMessage "too slow"), Some [| 1uy .. 4uy |]), exit))

    [<Fact>]
    let ``an unplugged serial port fails reads and writes, and closes`` () =
        onLinux (fun device place ->
            let exit =
                flow {
                    let! connection = Network.connect place
                    let! reading = connection |> Network.receive |> asResult |> Flow.fork
                    do! Flow.sleep (TimeSpan.FromMilliseconds 100.)
                    device.Unplug()
                    let! read = Fiber.join reading
                    let! first = connection |> Network.send [| 1uy |] |> asResult
                    let! second = connection |> Network.send [| 1uy |] |> asResult
                    let! readAgain = connection |> Network.receive |> asResult
                    return isLost read, isLost first, isLost second, isLost readAgain
                }
                |> run Network.live

            Assert.Equal(Exit.Success(true, true, true, true), exit))

    [<Fact>]
    let ``a serial port that is unplugged in the middle of a write closes`` () =
        for round in 1..40 do
            onLinux (fun device place ->
                let exit =
                    flow {
                        let! connection = Network.connect place
                        let! reading = connection |> Network.receive |> asResult |> Flow.fork

                        let! writing =
                            flow {
                                let mutable isOpen = true

                                while isOpen do
                                    let! sent = connection |> Network.send [| 1uy |] |> asResult
                                    isOpen <- not (isLost sent)
                            }
                            |> Flow.fork

                        do! Flow.sleep (TimeSpan.FromMilliseconds(float (round % 5)))
                        device.Unplug()
                        let! read = Fiber.join reading
                        do! Fiber.join writing
                        return isLost read
                    }
                    |> run Network.live

                Assert.Equal(Exit.Success true, exit))

    [<Fact>]
    let ``a serial port that cannot be opened fails to connect`` () =
        let failure line =
            match Network.connect (Network.serial line) |> Flow.map ignore |> run Network.live with
            | Exit.Failure(Cause.Fail(NetworkError.ConnectFailed(Endpoint.Serial told, reason))) when told = line -> reason
            | exit -> failwith $"%A{exit}"

        if OperatingSystem.IsLinux() then
            Assert.Contains("not there", failure (SerialLine.at "/dev/tty-that-is-not-there" 9600))
            use device = new Device()
            Assert.NotEmpty(failure { SerialLine.at device.Port 9600 with DataBits = 12 })
            Assert.NotEmpty(failure (SerialLine.at device.Port 0))

            let exit =
                flow {
                    let! _ = Network.connect (Network.serial (SerialLine.at device.Port 9600))
                    return failure (SerialLine.at device.Port 9600)
                }
                |> run Network.live

            match exit with
            | Exit.Success reason -> Assert.Contains("another program", reason)
            | exit -> failwith $"%A{exit}"

    [<Fact>]
    let ``nobody listens on a real serial line, and a test plays the device by listening`` () =
        let place = Network.serial { SerialLine.at "/dev/ttyS9" 19200 with Parity = SerialParity.Even }

        match Network.listen place |> Flow.map ignore |> run Network.live with
        | Exit.Failure(Cause.Fail(NetworkError.ListenFailed(told, _))) -> Assert.Equal(place, told)
        | exit -> failwith $"%A{exit}"

        let exit =
            flow {
                let! line = Network.listen place
                let! program = Network.connect place
                let! device = Network.accept line
                do! program |> Network.send [| 1uy |]
                let! asked = device |> Network.receiveExactly 1
                do! device |> Network.send [| 2uy |]
                let! answered = program |> Network.receiveExactly 1
                return asked, answered, string program.Remote
            }
            |> run (TestNetwork())

        Assert.Equal(Exit.Success(Some [| 1uy |], Some [| 2uy |], "/dev/ttyS9"), exit)
