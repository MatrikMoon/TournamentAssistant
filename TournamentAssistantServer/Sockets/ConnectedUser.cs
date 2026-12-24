using System;
using System.Threading;

namespace TournamentAssistantServer.Sockets
{
    public class ConnectedUser
    {
        public Guid id;

        // Sometimes, multiple callers can try to send data to the same client before a previous
        // write is complete. This blocks writes to this client until any previous write is done.
        // (WebSocketConnection also serializes its own sends, so this is belt-and-suspenders.)
        public SemaphoreSlim writeSemaphore = new SemaphoreSlim(1, 1);

        // Every client now connects over a WebSocket (game clients, website, overlay and live viewers),
        // served on the one Kestrel port. The raw TLS/TCP path is gone.
        public WebSocketConnection websocketConnection = null;

        // Live-replay and live-stats subscribers send without going through writeSemaphore
        public SemaphoreSlim websocketSendSemaphore = null;

        // Last time we heard anything from this client. The server drops clients that go quiet for too long,
        // since a client that vanished without closing its socket would otherwise stay "connected" forever
        public DateTime lastReceived = DateTime.UtcNow;

        // Set once a packet from this connection carried a player token, i.e. it's the PC plugin or the Quest standalone
        public volatile bool isGameClient;
    }
}
