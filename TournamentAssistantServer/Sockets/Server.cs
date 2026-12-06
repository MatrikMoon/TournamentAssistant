using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using Fleck;
using TournamentAssistantServer.Models;
using TournamentAssistantShared;
using TournamentAssistantShared.Models.Packets;
using TournamentAssistantShared.Utilities;
using TournamentAssistantShared.Models.Replay;

namespace TournamentAssistantServer.Sockets
{
    public class Server
    {
        public event Func<ConnectedUser, Packet, Task> PacketReceived;
        public event Func<ConnectedUser, Task> ClientConnected;
        public event Func<ConnectedUser, Task> ClientDisconnected;

        public bool Enabled { get; set; } = true;

        private sealed class LiveReplaySubscriber
        {
            public ConnectedUser User { get; set; }
            public bool Ready { get; set; }
        }

        private sealed class LiveReplayRecord
        {
            public Guid PublisherId { get; set; }
            public LiveReplayStatus Status { get; set; }
        }

        private List<ConnectedUser> _clients = new List<ConnectedUser>();
        private readonly object _liveReplayLock = new object();
        private readonly Dictionary<string, List<LiveReplaySubscriber>> _liveReplaySubscribers = new Dictionary<string, List<LiveReplaySubscriber>>(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> _liveReplayStarts = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        private readonly Dictionary<string, LiveReplayRecord> _liveReplayRecords = new Dictionary<string, LiveReplayRecord>(StringComparer.Ordinal);
        private readonly Dictionary<Guid, string> _liveReplayPublishers = new Dictionary<Guid, string>();
        private readonly List<ConnectedUser> _liveStatsSubscribers = new List<ConnectedUser>();
        private static readonly JsonSerializerOptions LiveStatsJsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            IgnoreNullValues = true
        };

        // Every client heartbeats every 10 seconds, so 30 seconds of silence means it's gone
        private static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(30);

        private Socket ipv4Server;
        private Socket ipv6Server;
        private WebSocketServer webSocketServer;
        private int port;
        private int websocketPort;

        private X509Certificate2 cert;
        private X509Certificate2 webSocketCertificate;

        public Server(
            int port,
            X509Certificate2 cert,
            int websocketPort = 0,
            X509Certificate2 webSocketCertificate = null
        )
        {
            this.port = port;
            this.cert = cert;
            this.websocketPort = websocketPort;
            this.webSocketCertificate = webSocketCertificate;
        }

        // Blocks while setting up listeners
        public void Start()
        {
            var ipv4Address = IPAddress.Any;
            var ipv6Address = IPAddress.IPv6Any;
            var localIPV4EndPoint = new IPEndPoint(ipv4Address, port);
            var localIPV6EndPoint = new IPEndPoint(ipv6Address, port);

            ipv4Server = new Socket(ipv4Address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            ipv6Server = new Socket(ipv6Address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);

            ipv4Server.Bind(localIPV4EndPoint);
            ipv6Server.Bind(localIPV6EndPoint);

            ipv4Server.Listen(100);
            ipv6Server.Listen(100);

            async Task processClient(Socket clientSocket)
            {
                var connectedUser = new ConnectedUser
                {
                    socket = clientSocket,
                    id = Guid.NewGuid(),
                    sslStream = new SslStream(new NetworkStream(clientSocket, ownsSocket: true)),
                };

                try
                {
                    // Give up on clients that don't finish the TLS handshake within 10 seconds, even ones that keep
                    // sending a byte now and then. The async handshake also doesn't tie up a thread while it waits
                    var handshake = connectedUser.sslStream.AuthenticateAsServerAsync(cert);
                    if (await Task.WhenAny(handshake, Task.Delay(10000)) != handshake)
                    {
                        throw new TimeoutException("Client did not finish the TLS handshake in time");
                    }
                    await handshake;

                    AddUser(connectedUser);

                    if (ClientConnected != null)
                        await ClientConnected.Invoke(connectedUser);

                    ReceiveLoop(connectedUser);
                }
                catch (Exception e)
                {
                    Logger.Error(e);
                    Logger.Error(e.Message);
                    Logger.Error(e.StackTrace);
                    connectedUser.sslStream.Dispose();

                    // If we failed after the user was added, don't leave them behind in the user list
                    await ClientDisconnected_Internal(connectedUser);
                }
            }

            ConnectedUser processWebsocketClient(IWebSocketConnection websocketConnection)
            {
                var connectedUser = new ConnectedUser
                {
                    id = websocketConnection.ConnectionInfo.Id,
                    websocketConnection = websocketConnection,
                    websocketSendSemaphore = new(1),
                    websocketReceiveQueue = new Queue<byte[]>(),
                };

                AddUser(connectedUser);

                // ClientConnected is raised by DispatchWebsocketPackets, before the first packet is handled
                return connectedUser;
            }

            async Task ipv4Accept()
            {
                while (Enabled)
                {
                    // Start an asynchronous socket to listen for connections.
                    Logger.Debug($"Waiting for an IPV4 connection on {ipv4Address}:{port} ...");
                    Socket clientSocket;
                    try
                    {
                        clientSocket = await ipv4Server.AcceptAsync();
                    }
                    catch (Exception e)
                    {
                        // An unhandled accept error would end this loop and leave the port accepting TCP but never serving it
                        Logger.Error(e);
                        await Task.Delay(1000);
                        continue;
                    }
                    Logger.Debug($"Accepted connection on {ipv4Address}:{port} ...");

                    _ = Task.Run(() => processClient(clientSocket));
                }
            }

            async Task ipv6Accept()
            {
                while (Enabled)
                {
                    // Start an asynchronous socket to listen for connections.
                    Logger.Debug($"Waiting for an IPV6 connection on {ipv6Address}:{port} ...");
                    Socket clientSocket;
                    try
                    {
                        clientSocket = await ipv6Server.AcceptAsync();
                    }
                    catch (Exception e)
                    {
                        // An unhandled accept error would end this loop and leave the port accepting TCP but never serving it
                        Logger.Error(e);
                        await Task.Delay(1000);
                        continue;
                    }
                    Logger.Debug($"Accpeted connection on {ipv6Address}:{port} ...");

                    _ = Task.Run(() => processClient(clientSocket));
                }
            }

            Task websocketAccept()
            {
                try
                {
                    var scheme = webSocketCertificate == null ? "ws" : "wss";
                    webSocketServer = new WebSocketServer($"{scheme}://0.0.0.0:{websocketPort}");
                    if (webSocketCertificate != null)
                    {
                        webSocketServer.Certificate = webSocketCertificate;
                        webSocketServer.EnabledSslProtocols = System
                            .Security
                            .Authentication
                            .SslProtocols
                            .Tls12;
                    }

                    webSocketServer.Start(socket =>
                    {
                        if (string.Equals(socket.ConnectionInfo.Path, "/live/stats", StringComparison.Ordinal))
                        {
                            var subscriber = new ConnectedUser
                            {
                                id = socket.ConnectionInfo.Id,
                                websocketConnection = socket,
                                websocketSendSemaphore = new SemaphoreSlim(1, 1),
                            };
                            socket.OnOpen = async () => await AddLiveStatsSubscriber(subscriber);
                            socket.OnBinary = _ => socket.Close();
                            socket.OnClose = () => RemoveLiveStatsSubscriber(subscriber);
                            socket.OnError = _ => RemoveLiveStatsSubscriber(subscriber);
                            return;
                        }

                        var livePlatformId = GetLivePlatformId(socket.ConnectionInfo.Path);
                        if (livePlatformId != null)
                        {
                            var subscriber = new ConnectedUser
                            {
                                id = socket.ConnectionInfo.Id,
                                websocketConnection = socket,
                                websocketSendSemaphore = new SemaphoreSlim(1, 1),
                            };
                            socket.OnOpen = async () => await AddLiveReplaySubscriber(livePlatformId, subscriber);
                            socket.OnBinary = _ => socket.Close();
                            socket.OnClose = () => RemoveLiveReplaySubscriber(livePlatformId, subscriber);
                            socket.OnError = _ => RemoveLiveReplaySubscriber(livePlatformId, subscriber);
                            return;
                        }

                        // Browsers answer our pings on their own, even from throttled background tabs
                        socket.OnPong = _ =>
                        {
                            var player = GetUserById(socket.ConnectionInfo.Id);
                            if (player != null) player.lastReceived = DateTime.UtcNow;
                        };

                        socket.OnClose = async () =>
                        {
                            Logger.Warning($"OnClose: {socket.ConnectionInfo.Id}");
                            var player = GetUserById(socket.ConnectionInfo.Id);

                            if (player != null)
                            {
                                await ClientDisconnected_Internal(player);
                            }
                        };

                        // Fleck calls this once per message without waiting for the previous one to be handled,
                        // so the packet is queued here and handled by DispatchWebsocketPackets in arrival order
                        socket.OnBinary = receiveResult =>
                        {
                            var player = GetUserById(socket.ConnectionInfo.Id);
                            var isNewConnection = false;

                            // Accept the connection if the client doesn't exist yet
                            if (player == null)
                            {
                                Logger.Debug(
                                    $"Accpeted WebSocket connection on {webSocketServer.Location} ..."
                                );
                                player = processWebsocketClient(socket);
                                isNewConnection = true;
                            }

                            player.lastReceived = DateTime.UtcNow;

                            lock (player.websocketReceiveLock)
                            {
                                player.websocketReceiveQueue.Enqueue(receiveResult);
                                if (player.websocketDispatching)
                                    return;
                                player.websocketDispatching = true;
                            }

                            _ = Task.Run(() => DispatchWebsocketPackets(player, isNewConnection));
                        };
                    });

                    Logger.Debug(
                        $"Waiting for a WebSocket connection on {webSocketServer.Location} ..."
                    );
                }
                catch (Exception e)
                {
                    Logger.Error(e);
                }

                return Task.CompletedTask;
            }

            // A client that vanishes without closing its socket (game crash, network drop, headset asleep)
            // never ends its ReceiveLoop, so without this it would stay in the tournament and its matches forever
            async Task dropSilentClients()
            {
                while (Enabled)
                {
                    await Task.Delay(5000);

                    foreach (var user in GetUsers())
                    {
                        try
                        {
                            // Bytes waiting on the socket mean the client is alive and we just haven't read them yet
                            // (its receive loop is busy with a slow packet), so that doesn't count as silence
                            if (DateTime.UtcNow - user.lastReceived > ClientTimeout && (user.socket?.Available ?? 0) == 0)
                            {
                                Logger.Warning($"Client {user.id} sent nothing for {ClientTimeout.TotalSeconds} seconds, disconnecting it");
                                _ = ClientDisconnected_Internal(user);
                            }
                            else if (user.websocketConnection?.IsAvailable == true)
                            {
                                _ = user.websocketConnection.SendPing(new byte[0]);
                            }
                        }
                        catch (ObjectDisposedException) { } // Disconnected while we were looking at it
                        catch (Exception e)
                        {
                            Logger.Error(e);
                        }
                    }
                }
            }

            Task.Run(ipv4Accept);
            Task.Run(ipv6Accept);
            Task.Run(dropSilentClients);

            // Accept websocket connections if a port is specified
            if (websocketPort > 0)
            {
                Task.Run(websocketAccept);
            }
        }

        private async void ReceiveLoop(ConnectedUser player)
        {
            try
            {
                var streamEnded = false;
                // Begin receiving the data from the remote device.
                while ((player?.socket?.Connected ?? false) && !streamEnded)
                {
                    var bytesRead = await player.sslStream.ReadAsync(
                        player.buffer,
                        0,
                        ConnectedUser.BUFFER_SIZE
                    );
                    if (bytesRead > 0)
                    {
                        player.lastReceived = DateTime.UtcNow;

                        var currentBytes = new byte[bytesRead];
                        Buffer.BlockCopy(player.buffer, 0, currentBytes, 0, bytesRead);

                        player.accumulatedBytes.AddRange(currentBytes);
                        if (player.accumulatedBytes.Count >= PacketWrapper.packetHeaderSize)
                        {
                            // If we're not at the start of a packet, increment our position until we are, or we run out of bytes
                            var accumulatedBytes = player.accumulatedBytes.ToArray();
                            while (
                                accumulatedBytes.Length >= PacketWrapper.packetHeaderSize
                                && !PacketWrapper.StreamIsAtPacket(accumulatedBytes)
                            )
                            {
                                player.accumulatedBytes.RemoveAt(0);
                                accumulatedBytes = player.accumulatedBytes.ToArray();
                            }

                            if (accumulatedBytes.Length >= PacketWrapper.packetHeaderSize
                                && PacketWrapper.StreamIsAtPacket(accumulatedBytes))
                            {
                                var declaredSize = BitConverter.ToInt32(accumulatedBytes, 4);
                                if (declaredSize < 0 || declaredSize > PacketWrapper.maxPayloadSize)
                                    throw new InvalidDataException($"Incoming packet declares invalid payload size {declaredSize}");
                            }

                            while (
                                accumulatedBytes.Length >= PacketWrapper.packetHeaderSize
                                && PacketWrapper.PotentiallyValidPacket(accumulatedBytes)
                            )
                            {
                                PacketWrapper readPacket = null;
                                try
                                {
                                    readPacket = PacketWrapper.FromBytes(accumulatedBytes);
                                    if (
                                        PacketReceived?.Invoke(player, readPacket.Payload)
                                        is Task task
                                    )
                                    {
                                        await task;
                                    }
                                }
                                catch (Exception e)
                                {
                                    Logger.Error(e.Message);
                                    Logger.Error(e.StackTrace);
                                }

                                // Remove the bytes which we've already used from the accumulated List
                                // If the packet failed to parse, skip the header so that the rest of the packet is consumed by the above vailidity check on the next run
                                player.accumulatedBytes.RemoveRange(
                                    0,
                                    readPacket?.Size ?? PacketWrapper.packetHeaderSize
                                );
                                accumulatedBytes = player.accumulatedBytes.ToArray();
                            }
                        }
                    }
                    else if (bytesRead == 0)
                    {
                        streamEnded = true;
                        Logger.Debug($"Server: client {player.id} has disconnected");
                    }
                }
            }
            catch (ObjectDisposedException) { }
            catch (Exception e)
            {
                Logger.Debug(e.ToString());
            }
            finally
            {
                await ClientDisconnected_Internal(player);
            }
        }

        // Handles a WebSocket client's queued packets one at a time, in the order they arrived, like ReceiveLoop
        // does for raw clients. Only one of these runs per client at a time (see websocketDispatching)
        private async Task DispatchWebsocketPackets(ConnectedUser player, bool isNewConnection)
        {
            if (isNewConnection)
            {
                try
                {
                    if (ClientConnected != null)
                        await ClientConnected.Invoke(player);
                }
                catch (Exception e)
                {
                    Logger.Error(e);
                }
                Logger.Success($"Client Connected: {player.id}");
            }

            while (true)
            {
                byte[] receiveResult;
                lock (player.websocketReceiveLock)
                {
                    if (player.websocketReceiveQueue.Count == 0)
                    {
                        player.websocketDispatching = false;
                        return;
                    }
                    receiveResult = player.websocketReceiveQueue.Dequeue();
                }

                try
                {
                    var readPacket = receiveResult.ProtoDeserialize<Packet>();
                    if (PacketReceived != null)
                        await PacketReceived.Invoke(player, readPacket);
                }
                catch (Exception e)
                {
                    Logger.Error(
                        "Caught websocket deserialization error, closing websocket"
                    );
                    Logger.Error(e.Message);
                    Logger.Error(e.StackTrace);

                    File.WriteAllBytes($"{player.id}-SOCKET_ERROR", receiveResult);

                    lock (player.websocketReceiveLock)
                    {
                        player.websocketReceiveQueue.Clear();
                    }

                    player.websocketConnection.Close();
                }
            }
        }

        // Thread-safe helpers
        private ConnectedUser GetUserById(Guid id)
        {
            lock (_clients)
            {
                return _clients.FirstOrDefault(x => x.id == id);
            }
        }

        private List<ConnectedUser> GetUsersById(Guid[] ids)
        {
            lock (_clients)
            {
                return _clients.Where(x => ids.Contains(x.id)).ToList();
            }
        }

        private List<ConnectedUser> GetUsers()
        {
            lock (_clients)
            {
                return _clients.ToList();
            }
        }

        private void AddUser(ConnectedUser player)
        {
            lock (_clients)
            {
                _clients.Add(player);
            }
        }

        private bool RemoveUser(ConnectedUser player)
        {
            lock (_clients)
            {
                return _clients.Remove(player);
            }
        }

        private static string GetLivePlatformId(string path)
        {
            const string prefix = "/live/u/";
            if (string.IsNullOrEmpty(path) || !path.StartsWith(prefix, StringComparison.Ordinal))
                return null;
            var platformId = Uri.UnescapeDataString(path.Substring(prefix.Length)).Trim();
            if (platformId.Length == 0 || platformId.Length > 128 || platformId.Contains("/"))
                return null;
            return platformId.All(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.') ? platformId : null;
        }

        private async Task AddLiveReplaySubscriber(string platformId, ConnectedUser subscriber)
        {
            var registration = new LiveReplaySubscriber { User = subscriber };
            lock (_liveReplayLock)
            {
                if (!_liveReplaySubscribers.TryGetValue(platformId, out var subscribers))
                    _liveReplaySubscribers[platformId] = subscribers = new List<LiveReplaySubscriber>();
                subscribers.Add(registration);
            }
            _ = BroadcastLiveStats();

            // Keep the subscriber out of normal broadcasts until it has received the latest
            // start packet. If a new play starts during this send, loop and bootstrap again.
            byte[] sentStart = null;
            while (subscriber.websocketConnection?.IsAvailable == true)
            {
                byte[] currentStart;
                lock (_liveReplayLock)
                {
                    if (!_liveReplaySubscribers.TryGetValue(platformId, out var subscribers)
                        || !subscribers.Contains(registration))
                        return;

                    _liveReplayStarts.TryGetValue(platformId, out currentStart);
                    if (ReferenceEquals(currentStart, sentStart))
                    {
                        registration.Ready = true;
                        return;
                    }
                }

                if (currentStart != null && !await SendLiveReplayPayload(platformId, subscriber, currentStart))
                    return;
                sentStart = currentStart;
            }

            RemoveLiveReplaySubscriber(platformId, subscriber);
        }

        private void RemoveLiveReplaySubscriber(string platformId, ConnectedUser subscriber)
        {
            var changed = false;
            lock (_liveReplayLock)
            {
                if (!_liveReplaySubscribers.TryGetValue(platformId, out var subscribers))
                    return;
                changed = subscribers.RemoveAll(x => x.User == subscriber) > 0;
                if (subscribers.Count == 0)
                    _liveReplaySubscribers.Remove(platformId);
            }
            if (changed)
                _ = BroadcastLiveStats();
        }

        public async Task BroadcastReplayStream(Guid publisherId, string platformId, string playerName, ReplayStreamPacket packet)
        {
            var payload = packet.ProtoSerialize();
            List<ConnectedUser> subscribers;
            var statusChanged = false;
            lock (_liveReplayLock)
            {
                if (packet.Start != null)
                {
                    _liveReplayStarts[platformId] = payload;
                    _liveReplayPublishers[publisherId] = platformId;
                    _liveReplayRecords[platformId] = new LiveReplayRecord
                    {
                        PublisherId = publisherId,
                        Status = CreateLiveReplayStatus(platformId, playerName, packet)
                    };
                    statusChanged = true;
                }

                subscribers = _liveReplaySubscribers.TryGetValue(platformId, out var current)
                    ? current.Where(x => x.Ready).Select(x => x.User).ToList()
                    : new List<ConnectedUser>();
            }

            if (statusChanged)
                _ = BroadcastLiveStats();
            await Task.WhenAll(subscribers.Select(subscriber => SendLiveReplayPayload(platformId, subscriber, payload)));
        }

        public void ClearReplayStream(string platformId)
        {
            ClearReplayStream(platformId, null);
        }

        private void ClearReplayStream(string platformId, Guid? publisherId)
        {
            if (string.IsNullOrWhiteSpace(platformId))
                return;
            var changed = false;
            lock (_liveReplayLock)
            {
                if (publisherId.HasValue
                    && _liveReplayRecords.TryGetValue(platformId, out var current)
                    && current.PublisherId != publisherId.Value)
                    return;
                _liveReplayStarts.Remove(platformId);
                changed = _liveReplayRecords.Remove(platformId);
                foreach (var owner in _liveReplayPublishers.Where(x => x.Value == platformId).Select(x => x.Key).ToList())
                    _liveReplayPublishers.Remove(owner);
            }
            if (changed)
                _ = BroadcastLiveStats();
        }

        private void ClearReplayStreamForPublisher(Guid publisherId)
        {
            string platformId;
            lock (_liveReplayLock)
            {
                if (!_liveReplayPublishers.TryGetValue(publisherId, out platformId))
                    return;
            }
            ClearReplayStream(platformId, publisherId);
        }

        public List<LiveReplayStatus> GetLiveReplayStatuses()
        {
            lock (_liveReplayLock)
            {
                return _liveReplayRecords
                    .OrderBy(x => x.Key, StringComparer.Ordinal)
                    .Select(x => CopyLiveReplayStatus(x.Value.Status, GetViewCountLocked(x.Key)))
                    .ToList();
            }
        }

        public string GetLiveReplayStatusesJson() =>
            JsonSerializer.Serialize(GetLiveReplayStatuses(), LiveStatsJsonOptions);

        private int GetViewCountLocked(string platformId)
        {
            return _liveReplaySubscribers.TryGetValue(platformId, out var subscribers)
                ? subscribers.Count(x => x.User.websocketConnection?.IsAvailable == true)
                : 0;
        }

        private async Task AddLiveStatsSubscriber(ConnectedUser subscriber)
        {
            lock (_liveReplayLock)
                _liveStatsSubscribers.Add(subscriber);
            if (!await SendLiveStatsSnapshot(subscriber, GetLiveReplayStatusesJson()))
                RemoveLiveStatsSubscriber(subscriber);
        }

        private void RemoveLiveStatsSubscriber(ConnectedUser subscriber)
        {
            lock (_liveReplayLock)
                _liveStatsSubscribers.RemoveAll(x => x == subscriber);
        }

        private async Task BroadcastLiveStats()
        {
            List<ConnectedUser> subscribers;
            lock (_liveReplayLock)
                subscribers = _liveStatsSubscribers.ToList();
            if (subscribers.Count == 0)
                return;
            var json = GetLiveReplayStatusesJson();
            await Task.WhenAll(subscribers.Select(subscriber => SendLiveStatsSnapshot(subscriber, json)));
        }

        private async Task<bool> SendLiveStatsSnapshot(ConnectedUser subscriber, string json)
        {
            var acquired = false;
            try
            {
                await subscriber.websocketSendSemaphore.WaitAsync();
                acquired = true;
                if (subscriber.websocketConnection?.IsAvailable != true)
                    return false;
                await subscriber.websocketConnection.Send(json);
                return true;
            }
            catch (Exception e)
            {
                Logger.Debug(e.ToString());
                RemoveLiveStatsSubscriber(subscriber);
                return false;
            }
            finally
            {
                if (acquired)
                    subscriber.websocketSendSemaphore.Release();
            }
        }

        private static LiveReplayStatus CreateLiveReplayStatus(string platformId, string playerName, ReplayStreamPacket packet)
        {
            var start = packet.Start;
            var inMatch = !string.IsNullOrWhiteSpace(packet.MatchId);
            return new LiveReplayStatus
            {
                PlatformId = platformId,
                IsInMatch = inMatch,
                IsInQualifier = !inMatch,
                MatchGuid = inMatch ? packet.MatchId : null,
                StreamId = packet.StreamId,
                ConnectionId = packet.ConnectionId,
                PlayerName = playerName ?? string.Empty,
                ProtocolVersion = start.ProtocolVersion,
                ClientStartTimeUnixMs = start.ClientStartTimeUnixMs,
                ServerStartTimeUnixMs = start.ServerStartTimeUnixMs,
                GameSessionId = start.GameSessionId,
                Player = start.Player == null ? null : new LiveReplayPlayer
                {
                    PlayerId = start.Player.PlayerId,
                    Platform = start.Player.Platform,
                    GameVersion = start.Player.GameVersion,
                    ClientVersion = start.Player.ClientVersion
                },
                Beatmap = start.Beatmap == null ? null : new LiveReplayBeatmap
                {
                    MapHash = start.Beatmap.MapHash,
                    LevelId = start.Beatmap.LevelId,
                    Difficulty = start.Beatmap.Difficulty,
                    DifficultyName = start.Beatmap.DifficultyName,
                    Characteristic = start.Beatmap.Characteristic,
                    Modifiers = start.Beatmap.Modifiers.ToList(),
                    MaxScore = start.Beatmap.MaxScore
                },
                ReplayMetadata = Metadata(start.ReplayMetadata)
            };
        }

        private static LiveReplayStatus CopyLiveReplayStatus(LiveReplayStatus status, int viewCount)
        {
            return new LiveReplayStatus
            {
                PlatformId = status.PlatformId,
                IsInMatch = status.IsInMatch,
                IsInQualifier = status.IsInQualifier,
                ViewCount = viewCount,
                MatchGuid = status.MatchGuid,
                StreamId = status.StreamId,
                ConnectionId = status.ConnectionId,
                PlayerName = status.PlayerName,
                ProtocolVersion = status.ProtocolVersion,
                ClientStartTimeUnixMs = status.ClientStartTimeUnixMs,
                ServerStartTimeUnixMs = status.ServerStartTimeUnixMs,
                GameSessionId = status.GameSessionId,
                Player = status.Player,
                Beatmap = status.Beatmap,
                ReplayMetadata = status.ReplayMetadata
            };
        }

        private static LiveReplayMetadata Metadata(StreamReplayMetadata metadata)
        {
            if (metadata == null)
                return null;
            return new LiveReplayMetadata
            {
                ReplayVersion = metadata.ReplayVersion,
                LevelId = metadata.LevelId,
                Difficulty = metadata.Difficulty,
                Characteristic = metadata.Characteristic,
                Environment = metadata.Environment,
                Modifiers = metadata.Modifiers.ToList(),
                NoteSpawnOffset = metadata.NoteSpawnOffset,
                LeftHanded = metadata.LeftHanded,
                InitialHeight = metadata.InitialHeight,
                RoomRotation = metadata.RoomRotation,
                RoomCenter = metadata.RoomCenter == null ? null : new LiveReplayVector3 { X = metadata.RoomCenter.X, Y = metadata.RoomCenter.Y, Z = metadata.RoomCenter.Z },
                GameVersion = metadata.GameVersion,
                PluginVersion = metadata.PluginVersion,
                Platform = metadata.Platform,
                SongSpeed = metadata.SongSpeed,
                JumpDistance = metadata.JumpDistance,
                LeftSaberColor = Color(metadata.LeftSaberColor),
                RightSaberColor = Color(metadata.RightSaberColor)
            };
        }

        private static LiveReplayColor Color(ReplayColor color)
        {
            return color == null ? null : new LiveReplayColor { R = color.R, G = color.G, B = color.B, A = color.A };
        }

        private async Task<bool> SendLiveReplayPayload(string platformId, ConnectedUser subscriber, byte[] payload)
        {
            var acquired = false;
            try
            {
                await subscriber.websocketSendSemaphore.WaitAsync();
                acquired = true;
                if (subscriber.websocketConnection?.IsAvailable != true)
                    return false;
                await subscriber.websocketConnection.Send(payload);
                return true;
            }
            catch (Exception e)
            {
                Logger.Debug(e.ToString());
                RemoveLiveReplaySubscriber(platformId, subscriber);
                return false;
            }
            finally
            {
                if (acquired)
                    subscriber.websocketSendSemaphore.Release();
            }
        }

        private async Task ClientDisconnected_Internal(ConnectedUser player)
        {
            // Actually close the connection. When we give up on a client (failed send, went silent) the socket
            // used to stay open, so the client thought it was still connected while the server had forgotten it
            try
            {
                player.websocketConnection?.Close();
                player.sslStream?.Dispose();

                // Don't handle packets that were still queued from a client we've let go of
                if (player.websocketReceiveQueue != null)
                {
                    lock (player.websocketReceiveLock)
                    {
                        player.websocketReceiveQueue.Clear();
                    }
                }
            }
            catch (Exception e)
            {
                Logger.Debug(e.ToString());
            }

            if (RemoveUser(player))
            {
                ClearReplayStreamForPublisher(player.id);
                try
                {
                    if (ClientDisconnected != null)
                        await ClientDisconnected.Invoke(player);
                }
                catch (Exception e)
                {
                    Logger.Error(e);
                }
            }
        }

        public async Task Broadcast(PacketWrapper packet)
        {
            try
            {
                await Task.WhenAll(GetUsers().Select(x => Send(x, packet)).ToArray());
            }
            catch (Exception e)
            {
                Logger.Debug(e.ToString());
            }
        }

        public async Task Send(Guid id, PacketWrapper packet) =>
            await Send(new Guid[] { id }, packet);

        public async Task Send(Guid[] ids, PacketWrapper packet)
        {
            try
            {
                await Task.WhenAll(GetUsersById(ids).Select(x => Send(x, packet)).ToArray());
            }
            catch (Exception e)
            {
                Logger.Debug(e.ToString());
            }
        }

        private async Task Send(ConnectedUser connectedUser, PacketWrapper packet)
        {
            try
            {
                // Wait for any previous writes to complete before sending another
                await connectedUser.writeSemaphore.WaitAsync();

                if (connectedUser.sslStream != null)
                {
                    var data = packet.ToBytes();

                    // Console.WriteLine($"Sending: {data.Length} bytes");
                    await connectedUser.sslStream.WriteAsync(data, 0, data.Length);
                }
                else if (
                    connectedUser.websocketConnection != null
                    && connectedUser.websocketConnection.IsAvailable
                )
                {
                    var data = packet.Payload.ProtoSerialize();
                    await connectedUser.websocketConnection.Send(data);
                }
                else
                    throw new Exception(
                        "ConnectedUser must have either a networkStream or websocketContext to send data"
                    );
            }
            catch (Exception e)
            {
                Logger.Debug(e.ToString());
                await ClientDisconnected_Internal(connectedUser);
            }
            finally
            {
                connectedUser.writeSemaphore.Release();
            }
        }

        /// <summary>
        /// Waits for a response to the request with the designated ID, or if none is supplied,
        /// any request at all. After which, it will unsubscribe from the event
        /// </summary>
        /// <param name="clientId">The id of the client to which to send the request</param>
        /// <param name="requestPacket">The packet to send</param>
        /// <param name="onReceived">A Function executed when a matching Packet is received. If no <paramref name="id"/> is provided, this will trigger on any Packet with an id.
        /// This Function should return a boolean indicating whether or not the request was satisfied. For example, if it returns True, the event subscription is cancelled and the timer
        /// destroyed, and no more messages will be parsed through the Function. If it returns false, it is assumed that the Packet was unsatisfactory, and the Function will continue to receive
        /// potential matches.</param>
        /// <param name="id">The id of the Packet to wait for. Optional. If none is provided, all Packets with ids will be sent to <paramref name="onReceived"/>.</param>
        /// <param name="onTimeout">A Function that executes in the event of a timeout. Optional.</param>
        /// <param name="timeout">Duration in milliseconds before the wait times out.</param>
        /// <returns></returns>
        public async Task SendAndAwaitResponse(
            Guid clientId,
            PacketWrapper requestPacket,
            Func<Packet, Task<bool>> onReceived,
            string id = null,
            Func<Task> onTimeout = null,
            int timeout = 30000
        )
        {
            Func<ConnectedUser, Packet, Task> receivedPacket = null;

            //TODO: I don't think Register awaits async callbacks
            var cancellationTokenSource = new CancellationTokenSource();
            var registration = cancellationTokenSource.Token.Register(async () =>
            {
                PacketReceived -= receivedPacket;
                if (onTimeout != null)
                    await onTimeout.Invoke();

                cancellationTokenSource.Dispose();
            });

            receivedPacket = async (client, responsePacket) =>
            {
                if (clientId == client.id && (id == null || responsePacket.Id.ToString() == id))
                {
                    if (await onReceived(responsePacket))
                    {
                        PacketReceived -= receivedPacket;

                        registration.Dispose();
                        cancellationTokenSource.Dispose();
                    }
                }
            };

            cancellationTokenSource.CancelAfter(timeout);
            PacketReceived += receivedPacket;

            await Send(clientId, requestPacket);
        }

        public void Shutdown()
        {
            Enabled = false;
            if (ipv4Server.Connected)
                ipv4Server.Shutdown(SocketShutdown.Both);
            ipv4Server.Close();

            if (ipv6Server.Connected)
                ipv6Server.Shutdown(SocketShutdown.Both);
            ipv6Server.Close();

            if (webSocketServer != null)
            {
                webSocketServer.Dispose();
            }
        }
    }
}
