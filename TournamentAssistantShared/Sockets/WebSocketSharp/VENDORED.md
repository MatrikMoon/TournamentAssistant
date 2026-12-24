# Vendored websocket-sharp

Source: https://github.com/sta/websocket-sharp (MIT, see LICENSE.txt in this folder)
Upstream commit: 5223d3b14253525224ed13c6a81a963200933a1d (2026-11-06, "[Modify] Edit it")

Copied from `websocket-sharp/`: every `*.cs` file in the root, `Net/` and `Net/WebSockets/`, except the files listed under "Removed".
File headers and licence notices are unchanged. Every change to the code is marked with a `TA:` comment.

## Local modifications

- Namespaces renamed: `WebSocketSharp` -> `TournamentAssistantShared.Sockets.WebSocketSharp` (same for `.Net`, `.Net.WebSockets`),
  so this copy can never collide with another mod's websocket-sharp.
- Removed (server half and HttpListener reimplementation): `AssemblyInfo.cs`, all of `Server/`, `Net/WebSockets/HttpListenerWebSocketContext.cs`,
  `Net/WebSockets/TcpListenerWebSocketContext.cs`, and from `Net/`: `Chunk.cs`, `ChunkStream.cs`, `ChunkedRequestStream.cs`, `EndPointListener.cs`,
  `EndPointManager.cs`, `HttpConnection.cs`, `HttpListener*.cs`, `HttpStreamAsyncResult.cs`, `InputChunkState.cs`, `InputState.cs`, `LineState.cs`,
  `ReadBufferState.cs`, `RequestStream.cs`, `ResponseStream.cs`, `ServerSslConfiguration.cs`.
- `Ext.cs`: removed `using WebSocketSharp.Server;`.
- `WebSocket.cs`: removed the two internal server constructors. The other "As server" members remain but are unreachable
  (this is why the compiler warns that `_socket` is never assigned).
- `WebSocket.cs`: the five `delegate.BeginInvoke` calls (`closeAsync`, `open`, `sendAsync`, `AcceptAsync`, `ConnectAsync`) now use
  `ThreadPool.QueueUserWorkItem`. `BeginInvoke` throws PlatformNotSupportedException on .NET Core and .NET 5+.
- `WebSocket.cs`: `FragmentLength` raised from 1016 to `Int32.MaxValue - 14`, so outgoing messages are never fragmented. Fleck 1.2.0 (older servers)
  appends a control frame that arrives between fragments (such as our automatic pong) to the fragmented message and breaks the connection.
- `WebSocket.cs`: with no SSL protocols, client certificates or revocation check configured (the default), the TLS handshake calls the
  one-argument `SslStream.AuthenticateAsClient(host)`, as the old raw client did, so each runtime picks its own default protocols.
- `WebSocket.cs`: `processFragmentFrame` rejects (close code 1009) a fragmented message whose total size goes over `PayloadData.MaxLength`.
- `PayloadData.cs`: `MaxLength` lowered from `Int64.MaxValue` to `PacketWrapper.maxPayloadSize` (16 MB).
- `Net/ClientSslConfiguration.cs`: the default server certificate validation callback returns `sslPolicyErrors == SslPolicyErrors.None`
  instead of `true`.
