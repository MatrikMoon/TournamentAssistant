using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using TournamentAssistantServer.Models;
using TournamentAssistantShared;
using TournamentAssistantShared.Models.Packets;
using TournamentAssistantShared.Utilities;
using TournamentAssistantShared.Models.Replay;
using TournamentAssistantShared.Sabers;

namespace TournamentAssistantServer.Sockets
{
    // The server no longer owns any listeners. Every client (game clients, website, overlay and live
    // viewers) connects over a WebSocket on the one Kestrel port; the WebSocketRoutingMiddleware accepts
    // the upgrade and hands the socket here through AcceptMainConnection / AcceptLiveReplay / AcceptLiveStats.
    // One binary message is one protobuf Packet, with no length-prefixed "moon" header.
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

        public Server()
        {
        }

        // The only background job left: drop clients that vanished without closing their socket.
        public void Start()
        {
            Task.Run(DropSilentClients);
        }

        // Entry point for a game/website/overlay client connecting on "/". Runs until the socket closes.
        public async Task AcceptMainConnection(WebSocketConnection connection)
        {
            var connectedUser = new ConnectedUser
            {
                id = connection.Id,
                websocketConnection = connection,
                websocketSendSemaphore = new SemaphoreSlim(1, 1),
            };

            AddUser(connectedUser);

            try
            {
                if (ClientConnected != null)
                    await ClientConnected.Invoke(connectedUser);
                Logger.Success($"Client Connected: {connectedUser.id}");
            }
            catch (Exception e)
            {
                Logger.Error(e);
            }

            try
            {
                while (Enabled && connection.IsAvailable)
                {
                    var message = await connection.ReceiveMessage(CancellationToken.None);
                    if (message == null) break;

                    connectedUser.lastReceived = DateTime.UtcNow;

                    try
                    {
                        var readPacket = message.ProtoDeserialize<Packet>();
                        if (PacketReceived != null)
                            await PacketReceived.Invoke(connectedUser, readPacket);
                    }
                    catch (Exception e)
                    {
                        Logger.Error("Caught websocket deserialization error, closing websocket");
                        Logger.Error(e.Message);
                        Logger.Error(e.StackTrace);
                        break;
                    }
                }
            }
            finally
            {
                await ClientDisconnected_Internal(connectedUser);
            }
        }

        // Entry point for a "/live/u/{platformId}" viewer. Runs until the socket closes.
        public async Task AcceptLiveReplay(string platformId, WebSocketConnection connection)
        {
            var subscriber = new ConnectedUser
            {
                id = connection.Id,
                websocketConnection = connection,
                websocketSendSemaphore = new SemaphoreSlim(1, 1),
            };

            var bootstrap = AddLiveReplaySubscriber(platformId, subscriber);
            try
            {
                // A viewer only receives; anything it sends is ignored, and we stay here until it closes
                while (connection.IsAvailable)
                {
                    var message = await connection.ReceiveMessage(CancellationToken.None);
                    if (message == null) break;
                }
            }
            finally
            {
                RemoveLiveReplaySubscriber(platformId, subscriber);
                await connection.Close();
            }

            await bootstrap;
        }

        // Entry point for a "/live/stats" viewer. Runs until the socket closes.
        public async Task AcceptLiveStats(WebSocketConnection connection)
        {
            var subscriber = new ConnectedUser
            {
                id = connection.Id,
                websocketConnection = connection,
                websocketSendSemaphore = new SemaphoreSlim(1, 1),
            };

            await AddLiveStatsSubscriber(subscriber);
            try
            {
                while (connection.IsAvailable)
                {
                    var message = await connection.ReceiveMessage(CancellationToken.None);
                    if (message == null) break;
                }
            }
            finally
            {
                RemoveLiveStatsSubscriber(subscriber);
                await connection.Close();
            }
        }

        // A client that vanishes without closing its socket (game crash, network drop, headset asleep) never
        // ends its receive loop on its own. Kestrel's keep-alive only sends frames, it never waits for an answer, so
        // the socket stays open until TCP gives up, which takes about 15 minutes on Linux and never happens behind
        // a reverse proxy. The game clients heartbeat from their own thread every 10 seconds, so silence from one
        // means it's gone. Websites aren't held to that: a browser slows the timers of a background tab to once a minute
        private async Task DropSilentClients()
        {
            while (Enabled)
            {
                await Task.Delay(5000);

                foreach (var user in GetUsers())
                {
                    try
                    {
                        if (DateTime.UtcNow - user.lastReceived > ClientTimeout && (user.isGameClient || user.websocketConnection?.IsAvailable != true))
                        {
                            Logger.Warning($"Client {user.id} sent nothing for {ClientTimeout.TotalSeconds} seconds, disconnecting it");
                            _ = ClientDisconnected_Internal(user);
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

        // Parses "/live/u/{platformId}" into the platform id, or null when the path isn't a live-replay path.
        // Kept here so the routing middleware and the server agree on exactly what a valid platform id is.
        public static string GetLivePlatformId(string path)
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

        // The shared saber reference, if the player chose to share one, travels in a start-of-stream extension
        // (SaberFiles.LiveExtensionId). It is cached with the start packet, so a viewer that joins mid-song is
        // bootstrapped with it and can fetch the saber file, same as the first viewer.
        private static SaberReference SaberReferenceFromStart(ReplayStreamStart start)
        {
            if (start?.ReplayExtensions == null) return null;
            foreach (var extension in start.ReplayExtensions)
            {
                if (extension?.Id != SaberFiles.LiveExtensionId || extension.Payload == null) continue;
                var reference = SaberReference.FromJson(System.Text.Encoding.UTF8.GetString(extension.Payload));
                if (reference != null) return reference;
            }
            return null;
        }

        private static LiveReplayStatus CreateLiveReplayStatus(string platformId, string playerName, ReplayStreamPacket packet)
        {
            var start = packet.Start;
            var inMatch = !string.IsNullOrWhiteSpace(packet.MatchId);
            var saber = SaberReferenceFromStart(start);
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
                // The shared saber reference, if the player chose to share it, so a viewer can fetch the file
                SaberGuid = saber?.Guid,
                SaberDownloadUrl = saber?.Url,
                SaberFileName = saber?.FileName,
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
                SaberGuid = status.SaberGuid,
                SaberDownloadUrl = status.SaberDownloadUrl,
                SaberFileName = status.SaberFileName,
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
            try
            {
                if (player.websocketConnection != null)
                    await player.websocketConnection.Close();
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

                if (connectedUser.websocketConnection != null && connectedUser.websocketConnection.IsAvailable)
                {
                    var data = packet.Payload.ProtoSerialize();
                    await connectedUser.websocketConnection.Send(data);
                }
                else
                    throw new Exception("ConnectedUser has no open websocket to send data on");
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
            foreach (var user in GetUsers())
            {
                try { _ = user.websocketConnection?.Close(); } catch { }
            }
        }
    }
}
