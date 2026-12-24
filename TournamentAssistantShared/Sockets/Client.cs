using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using TournamentAssistantShared.Models.Packets;
using TournamentAssistantShared.Utilities;

namespace TournamentAssistantShared.Sockets
{
    // Talks to the server's WebSocket endpoint (the one the coordinator panels use): one binary
    // message is one protobuf Packet, with no "moon" header. The WebSocket itself is our vendored
    // copy of websocket-sharp, see WebSocketSharp/VENDORED.md
    public class Client
    {
        public event Func<PacketWrapper, Task> PacketReceived;
        public event Func<Task> ServerConnected;
        public event Func<Task> ServerFailedToConnect;
        public event Func<Task> ServerDisconnected;

        private readonly string endpoint;
        private readonly int port;
        private readonly bool insecureSkipCertificateValidation;

        private WebSocketSharp.WebSocket websocket;
        private volatile bool opened;
        private volatile bool shutdownRequested;
        private int disconnectRaised;

        // websocket-sharp never notices a network that silently went away (Wi-Fi dropped, a proxy in between
        // kept its side open): the socket stays open until TCP gives up, about 15 minutes later on Linux and Proton.
        // So after a quiet spell we ping, and a server we haven't heard from in SilenceLimit counts as gone
        private static readonly TimeSpan PingAfter = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(45);
        private Timer connectionWatchdog;
        private long lastHeardTicks;
        private int watchdogRunning;

        // The server sees one packet at a time from us, so we send one at a time too
        private readonly SemaphoreSlim writeSemaphore = new SemaphoreSlim(1, 1);

        // Packets are handed to PacketReceived in the order they arrived, and the next one waits
        // until the previous handler has finished, like the old raw receive loop did
        private readonly object receiveLock = new object();
        private readonly Queue<byte[]> receiveQueue = new Queue<byte[]>();
        private bool dispatching;

        public bool Connected => !shutdownRequested && websocket?.ReadyState == WebSocketSharp.WebSocketState.Open;

        // insecureSkipCertificateValidation accepts any server certificate. It exists only so
        // MockClientConsole can test against a local self-signed server, and must never be set by the plugin
        public Client(string endpoint, int port, bool insecureSkipCertificateValidation = false)
        {
            this.endpoint = endpoint;
            this.port = port;
            this.insecureSkipCertificateValidation = insecureSkipCertificateValidation;
        }

        public async Task Start()
        {
            WebSocketSharp.WebSocket ws = null;
            try
            {
                ws = new WebSocketSharp.WebSocket(BuildUrl(endpoint, port));

                // websocket-sharp writes its own log to the console, send it to ours instead. Failures it
                // logs also surface through our events, so it only needs to be visible in debug builds
                ws.Log.Output = (data, _) => Logger.Debug($"WebSocket ({data.Level}): {data.Message}");

                if (insecureSkipCertificateValidation)
                {
                    ws.SslConfiguration.ServerCertificateValidationCallback = (_, __, ___, ____) => true;
                }

                ws.OnOpen += (_, __) => opened = true;
                ws.OnMessage += WebSocket_OnMessage;
                ws.OnError += (_, e) => Logger.Debug($"WebSocket error: {e.Message} {e.Exception}");
                ws.OnClose += WebSocket_OnClose;

                websocket = ws;

                // Connect() blocks through DNS, TCP, TLS and the HTTP upgrade, so keep it off the caller's thread
                await Task.Run(() => ws.Connect());
            }
            catch (Exception e)
            {
                Logger.Debug(e.ToString());
            }

            if (shutdownRequested)
            {
                // Shutdown() called while connecting
                ws?.CloseAsync();
                return;
            }

            if (!opened)
            {
                if (ServerFailedToConnect != null) await ServerFailedToConnect.Invoke();
                return;
            }

            Interlocked.Exchange(ref lastHeardTicks, DateTime.UtcNow.Ticks);
            connectionWatchdog = new Timer(_ => CheckConnection(), null, 5000, 5000);

            if (ServerConnected != null) await ServerConnected.Invoke();
        }

        private void CheckConnection()
        {
            // Ping() can wait a few seconds for its pong, so a slow check isn't started over
            if (Interlocked.Exchange(ref watchdogRunning, 1) != 0) return;
            try
            {
                var ws = websocket;
                if (shutdownRequested || ws == null) return;

                var silence = TimeSpan.FromTicks(DateTime.UtcNow.Ticks - Interlocked.Read(ref lastHeardTicks));
                if (silence < PingAfter) return;

                // The server's keep-alive pongs answer this as well, any of them shows it's still there
                if (ws.Ping())
                {
                    Interlocked.Exchange(ref lastHeardTicks, DateTime.UtcNow.Ticks);
                    return;
                }

                if (silence > SilenceLimit)
                {
                    Logger.Warning($"Client: heard nothing from the server for {(int)silence.TotalSeconds} seconds, dropping the connection");
                    _ = ServerDisconnected_Internal();
                }
            }
            catch (Exception e)
            {
                Logger.Debug(e.ToString());
            }
            finally
            {
                Interlocked.Exchange(ref watchdogRunning, 0);
            }
        }

        private static string BuildUrl(string endpoint, int port)
        {
            var host = endpoint;
            if (IPAddress.TryParse(endpoint, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                host = $"[{endpoint}]";
            }
            return $"wss://{host}:{port}/";
        }

        private void WebSocket_OnMessage(object sender, WebSocketSharp.MessageEventArgs e)
        {
            Interlocked.Exchange(ref lastHeardTicks, DateTime.UtcNow.Ticks);
            if (!e.IsBinary) return;

            lock (receiveLock)
            {
                if (shutdownRequested) return;

                receiveQueue.Enqueue(e.RawData);
                if (dispatching) return;
                dispatching = true;
            }

            Task.Run(DispatchReceivedPackets);
        }

        private async Task DispatchReceivedPackets()
        {
            while (true)
            {
                byte[] data;
                lock (receiveLock)
                {
                    if (receiveQueue.Count == 0)
                    {
                        dispatching = false;
                        return;
                    }
                    data = receiveQueue.Dequeue();
                }

                try
                {
                    var packet = new PacketWrapper(data.ProtoDeserialize<Packet>());
                    var handler = PacketReceived?.Invoke(packet);
                    if (handler != null) await handler;
                }
                catch (Exception e)
                {
                    Logger.Error(e.Message);
                    Logger.Error(e.StackTrace);
                }
            }
        }

        private void WebSocket_OnClose(object sender, WebSocketSharp.CloseEventArgs e)
        {
            // A failed connection attempt closes too, but that's reported by Start() as ServerFailedToConnect
            if (!opened) return;

            Logger.Debug($"Client: connection closed ({e.Code} {e.Reason})");
            _ = ServerDisconnected_Internal();
        }

        public async Task Send(PacketWrapper packet)
        {
            var data = packet.Payload.ProtoSerialize();

            await writeSemaphore.WaitAsync();
            try
            {
                var ws = websocket;
                if (ws == null || !Connected)
                {
                    throw new IOException("Client: not connected");
                }

                var sendCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                ws.SendAsync(data, sent => sendCompleted.TrySetResult(sent));

                if (!await sendCompleted.Task)
                {
                    _ = ServerDisconnected_Internal();

                    // Ancestor functions will handle this and likely reset the connection
                    throw new IOException("Client: send failed");
                }
            }
            catch (InvalidOperationException e)
            {
                // The connection closed between our check and the send
                throw new IOException("Client: not connected", e);
            }
            finally
            {
                writeSemaphore.Release();
            }
        }

        private async Task ServerDisconnected_Internal()
        {
            // The close event and a failed send can both get here, only report the disconnect once
            if (Interlocked.Exchange(ref disconnectRaised, 1) != 0) return;

            Shutdown();
            if (ServerDisconnected != null) await ServerDisconnected.Invoke();
        }

        public void Shutdown()
        {
            shutdownRequested = true;
            connectionWatchdog?.Dispose();

            // Giving up on a connection that hasn't opened yet isn't a disconnect, the old client
            // stayed quiet in that case too
            if (!opened) Interlocked.Exchange(ref disconnectRaised, 1);

            lock (receiveLock)
            {
                receiveQueue.Clear();
            }

            // CloseAsync, because Close() waits up to five seconds for the server to answer
            websocket?.CloseAsync();
        }
    }
}
