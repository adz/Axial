# Network

`INetwork` makes connections an explicit, mockable dependency. Operations return `Flow<'env, NetworkError, _>` and
fail with [`NetworkError`](/network/api/Axial.Network.NetworkError.html) rather than throwing. Read the
[Network guide](/network/network.html) for supplying the service and representative usage; this page is the operation
catalog.

## Connect and listen

`Network.local name`, `Network.tcp host port` and `Network.serial line` build an `Endpoint`. `Network.connect` opens a connection and
`Network.listen` starts a listener; both close with the scope that opened them. `Network.live` is the live service
and `Network.service` reads it from the environment. `TestNetwork` provides the in-memory service for tests.

## Accept and serve

`Network.accept listener` waits for the next client. `Network.serve maxClients handler listener` accepts clients in a
fiber each, up to `maxClients`, and interrupts the handlers when interrupted.

## Read and write

`Network.writeLine` / `Network.readLine` exchange lines; `Network.send` / `Network.receive` exchange bytes;
`Network.writeFrame` / `Network.readFrame` and `Network.receiveExactly` exchange framed messages. `Network.chunks`,
`Network.frames` and `Network.lines` stream what arrives as a `FlowStream`.

## Lifecycle and health

`Network.close` closes a connection before its scope does. `Network.keepAlive quiet connection` asks the system to
check a quiet connection, so a lost peer fails a read with `ConnectionLost` instead of hanging.
