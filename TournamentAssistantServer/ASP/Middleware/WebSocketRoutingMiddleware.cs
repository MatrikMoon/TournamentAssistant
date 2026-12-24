using Microsoft.AspNetCore.Http;
using System;
using System.Threading.Tasks;
using TournamentAssistantServer.Sockets;

namespace TournamentAssistantServer.ASP.Middleware
{
    // Everything is served on one port now, so websocket upgrades and plain HTTP requests arrive on the same
    // Kestrel pipeline. This middleware takes the upgrades by path and hands them to the socket server; every
    // other request ("/api/...", "/swagger", "/bks", "/oauth", ...) falls through to MVC.
    //
    //   /              the main game/website/overlay client protocol (one binary message = one protobuf Packet)
    //   /live/stats    the live-replay status feed
    //   /live/u/{id}   a live-replay viewer for one platform id
    public class WebSocketRoutingMiddleware
    {
        private readonly RequestDelegate _next;

        public WebSocketRoutingMiddleware(RequestDelegate next)
        {
            _next = next;
        }

        public async Task Invoke(HttpContext context, Server server)
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                await _next(context);
                return;
            }

            var path = context.Request.Path.Value ?? "/";

            if (string.Equals(path, "/live/stats", StringComparison.Ordinal))
            {
                var socket = await context.WebSockets.AcceptWebSocketAsync();
                await server.AcceptLiveStats(new WebSocketConnection(socket, Guid.NewGuid(), path));
                return;
            }

            var platformId = Server.GetLivePlatformId(path);
            if (platformId != null)
            {
                var socket = await context.WebSockets.AcceptWebSocketAsync();
                await server.AcceptLiveReplay(platformId, new WebSocketConnection(socket, Guid.NewGuid(), path));
                return;
            }

            // Anything else that upgrades is a main-protocol client. A stray /live/ path that isn't a valid
            // platform id is rejected rather than treated as a game client.
            if (path.StartsWith("/live", StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            var mainSocket = await context.WebSockets.AcceptWebSocketAsync();
            await server.AcceptMainConnection(new WebSocketConnection(mainSocket, Guid.NewGuid(), path));
        }
    }
}
