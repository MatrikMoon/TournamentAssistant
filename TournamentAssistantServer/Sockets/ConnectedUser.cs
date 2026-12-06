using Fleck;
using System;
using System.Collections.Generic;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading;

namespace TournamentAssistantServer.Sockets
{
    public class ConnectedUser
    {
        public Guid id;

        // Sometimes, multiple clients can try to send data to the same client
        // before a previous write is complete, causing an exception. This will
        // be used to block writes to this client until any previous writes are complete
        public SemaphoreSlim writeSemaphore = new SemaphoreSlim(1, 1);
        
        public Socket socket = null;
        public SslStream sslStream = null;
        public IWebSocketConnection websocketConnection = null;
        public SemaphoreSlim websocketSendSemaphore = null;

        // Packets from a WebSocket client are handled one at a time, in the order they arrived, like the
        // raw TLS receive loop does. Fleck hands us each message without waiting for the previous handler
        public readonly object websocketReceiveLock = new object();
        public Queue<byte[]> websocketReceiveQueue = null;
        public bool websocketDispatching = false;

        // Last time we heard anything from this client. The server drops clients that go quiet for too long,
        // since a client that vanished without closing its socket would otherwise stay "connected" forever
        public DateTime lastReceived = DateTime.UtcNow;

        public const int BUFFER_SIZE = 8192;
        public byte[] buffer = new byte[BUFFER_SIZE];
        public List<byte> accumulatedBytes = new();
    }
}
