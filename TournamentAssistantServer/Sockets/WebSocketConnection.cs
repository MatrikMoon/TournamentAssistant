using System;
using System.IO;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

namespace TournamentAssistantServer.Sockets
{
    // Thin wrapper around the System.Net.WebSockets socket Kestrel hands us for an accepted upgrade.
    // It exposes the small surface the rest of the server used to reach for on Fleck's IWebSocketConnection
    // (IsAvailable, Send, Close), so the live-replay and dispatch code did not have to change when the
    // server moved from Fleck + raw TLS onto a single Kestrel port. One binary message is one protobuf Packet.
    public sealed class WebSocketConnection
    {
        private readonly WebSocket _socket;
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);

        // Long enough for the full tournament state over a slow headset connection
        private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);

        public WebSocketConnection(WebSocket socket, Guid id, string path)
        {
            _socket = socket;
            Id = id;
            Path = path ?? "/";
        }

        public Guid Id { get; }

        // The request path the upgrade came in on, e.g. "/", "/live/stats" or "/live/u/{platformId}"
        public string Path { get; }

        public bool IsAvailable => _socket.State == WebSocketState.Open;

        public WebSocket Raw => _socket;

        public Task Send(byte[] data) => SendInternal(data, WebSocketMessageType.Binary);

        public Task Send(string text) =>
            SendInternal(System.Text.Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text);

        private async Task SendInternal(byte[] data, WebSocketMessageType type)
        {
            await _sendLock.WaitAsync();
            try
            {
                if (_socket.State != WebSocketState.Open) return;

                // A client that went away behind a proxy, or whose network died, stops reading, and once the buffers
                // fill a send never finishes. Broadcasts wait for every send, so one such client would hold up everyone.
                // Cancelling aborts the socket, and the failed send disconnects the client
                using var timeout = new CancellationTokenSource(SendTimeout);
                await _socket.SendAsync(new ArraySegment<byte>(data), type, true, timeout.Token);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        // Reads one whole message, reassembling fragments. Returns null when the peer closed the connection
        // or the socket is no longer usable. Non-binary frames (a stray text/ping) are read and discarded.
        public async Task<byte[]> ReceiveMessage(CancellationToken cancellationToken)
        {
            var buffer = new byte[16 * 1024];
            using var message = new MemoryStream();

            while (true)
            {
                WebSocketReceiveResult result;
                try
                {
                    result = await _socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
                }
                catch (Exception)
                {
                    return null;
                }

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                message.Write(buffer, 0, result.Count);

                // Guard against a client that never ends a message
                if (message.Length > PacketWrapperMaxMessageSize)
                {
                    return null;
                }

                if (result.EndOfMessage)
                {
                    return message.ToArray();
                }
            }
        }

        // Matches the ceiling the raw receive loop enforced on a declared packet payload
        private const long PacketWrapperMaxMessageSize = 200L * 1024 * 1024;

        public async Task Close()
        {
            try
            {
                if (_socket.State == WebSocketState.Open || _socket.State == WebSocketState.CloseReceived)
                {
                    using var timeout = new CancellationTokenSource(CloseTimeout);
                    await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
                }
            }
            catch (Exception)
            {
                // The socket may already be gone; aborting is enough
            }
            finally
            {
                try { _socket.Abort(); } catch { }
            }
        }
    }
}
