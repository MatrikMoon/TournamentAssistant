using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using TournamentAssistantServer.Database;
using TournamentAssistantDiscordBot.Discord;
using TournamentAssistantServer.Sockets;
using TournamentAssistantShared;
using TournamentAssistantShared.Models;
using TournamentAssistantShared.Models.Packets;
using static TournamentAssistantShared.Constants;
using System.Security.Cryptography.X509Certificates;
using TournamentAssistantShared.Models.Replay;
using TournamentAssistantServer.Models;
using TournamentAssistantServer.Webhooks;
using TournamentAssistantServer.Downloads;
using TournamentAssistantServer.FileStorage;
using TournamentAssistantServer.Replays;

namespace TournamentAssistantServer
{
    public class TAServer
    {
        Server server;
        OAuthServer oauthServer;

        // Track OAuth requests so that if oauth fails, we can respond with an update response
        // TODO: Remove soon, this is a hack for updating OAuth on 9/19/2024
        public Dictionary<string, string> PendingOAuthUsersPacketIds { get; private set; } = new Dictionary<string, string>();

        public event Func<Acknowledgement, Guid, Task> AckReceived;

        // The master server will maintain live connections to other servers, for the purpose of maintaining the master server
        // list and an updated list of tournaments
        private List<TAClient> ServerConnections { get; set; }

        private User Self { get; set; }

        private StateManager StateManager { get; set; }
        private PacketService.PacketService PacketService { get; set; }

        private QualifierBot QualifierBot { get; set; }
        private DatabaseService DatabaseService { get; set; }
        private AuthorizationService AuthorizationService { get; set; }
        private WebhookService WebhookService { get; set; }
        private ReplayStorage ReplayStorage { get; set; }
        private ReplayUploads ReplayUploads { get; set; }
        private FileService FileService { get; set; }
        private SaberUploads SaberUploads { get; set; }
        private DownloadService DownloadService { get; set; }
        private Scheduler Scheduler { get; set; }

        private ServerConfig Config { get; set; }

        public string ReplayDownloadBaseUrl => Config.PublicBaseUrl;

        // The public base URL of the server, used in links to stored files (e.g. {ApiBaseUrl}/api/sabers/{guid})
        public string ApiBaseUrl => Config.PublicBaseUrl;

        // The one port everything is served on, and whether to terminate TLS in-process (only without a proxy)
        public int ListenPort => Config.ListenPort;
        public bool UseTls => Config.UseTls;
        public X509Certificate2 TlsCertificate => Config.TlsCertificate;

        public Task BroadcastReplayStream(Guid publisherId, string platformId, string playerName, ReplayStreamPacket packet) =>
            server.BroadcastReplayStream(publisherId, platformId, playerName, packet);

        public void ClearReplayStream(string platformId) => server.ClearReplayStream(platformId);

        public List<LiveReplayStatus> GetLiveReplayStatuses() => server.GetLiveReplayStatuses();

        public string GetLiveReplayStatusesJson() => server.GetLiveReplayStatusesJson();

        public TAServer(string botTokenArg = null)
        {
            Directory.CreateDirectory("files");
            Config = new ServerConfig(botTokenArg);
        }

        private FileService CreateFileService()
        {
            var store = new FileStore("files/FileDatabase.db");
            var local = new LocalObjectStorage(FileService.LocalRoot);

            S3ObjectStorage s3 = null;
            if (Config.S3Configured)
            {
                s3 = new S3ObjectStorage(Config.S3Endpoint, Config.S3Region, Config.S3Bucket, Config.S3AccessKey, Config.S3SecretKey);
                Logger.Info($"Storing files in {s3.Description}");
            }
            else
            {
                Logger.Info($"No S3 access key is configured (TA_S3_ACCESS_KEY, or s3AccessKey in serverConfig.json), storing files in {local.Description}");
            }

            return new FileService(store, local, s3);
        }

        // -- Maintenance entry points, run from the CLI (see Entry.Main) instead of on startup -- //

        // Moves local files (images, sabers, replays) into the configured S3 bucket. Does nothing destructive
        // if S3 isn't configured.
        public async Task RunFileMigration()
        {
            Directory.CreateDirectory("files");

            FileService = CreateFileService();
            Logger.Info("Migrating local files into object storage...");
            await FileService.MigrateLocalFiles();
            Logger.Success("Local file migration complete");
        }

        // One-time import of an old Postgres replay database into the SQLite metadata database and the bucket.
        // The Postgres URL is passed on the command line, not read from configuration.
        public async Task ImportReplaysFromPostgres(string postgresUrl)
        {
            Directory.CreateDirectory("files");

            DatabaseService = new DatabaseService();
            FileService = CreateFileService();
            ReplayStorage = new ReplayStorage(DatabaseService, FileService);
            Logger.Info("Importing replays from Postgres into the SQLite metadata database and object storage...");
            await ReplayStorage.ImportFromPostgres(postgresUrl);
            Logger.Success("Replay import complete");
        }

        // Points every (non-archived) tournament in the database at one server address/port. Used after the
        // move to a single port so existing tournaments advertise the new endpoint (e.g. 443) to clients.
        public void SetTournamentServer(string address, int port, int websocketPort, string name)
        {
            Directory.CreateDirectory("files");

            using var db = new Database.Contexts.TournamentDatabaseContext();
            db.Database.EnsureCreated();

            var tournaments = db.Tournaments.AsEnumerable().Where(x => !x.Old).ToList();
            foreach (var tournament in tournaments)
            {
                tournament.ServerAddress = address;
                tournament.ServerPort = port.ToString();
                tournament.ServerWebsocketPort = websocketPort.ToString();
                if (!string.IsNullOrWhiteSpace(name))
                {
                    tournament.ServerName = name;
                }
            }

            db.SaveChanges();
            Logger.Success($"Updated {tournaments.Count} tournament(s) to {address} (port {port}, websocket port {websocketPort})");
        }

        public void RegisterHandlerService(PacketService.PacketService packetService)
        {
            server.PacketReceived += packetService.ParseMessage;
        }

        // Blocks until socket server begins to start (note that this is not "until server is started")
        public async void Start(Action<IServiceCollection> onServiceCollectionCreated = null)
        {
            // Set up the databases
            DatabaseService = new DatabaseService();
            WebhookService = new WebhookService(DatabaseService);

            // Set up state manager
            StateManager = new StateManager(this, DatabaseService);

            // Load saved tournaments from database
            await StateManager.LoadSavedTournaments();

            // Set up file storage: images, custom sabers and replays
            FileService = CreateFileService();
            SaberUploads = new SaberUploads();
            DownloadService = new DownloadService(FileService, Config.DownloadsUploadKey);

            // Set up replay storage (SQLite metadata + object storage), and the jobs that hide inactive
            // tournaments and remove old replays
            ReplayStorage = new ReplayStorage(DatabaseService, FileService);
            ReplayUploads = new ReplayUploads();
            Scheduler = new Scheduler(StateManager, DatabaseService, ReplayStorage, ReplayUploads, SaberUploads);
            Scheduler.Start();

            // Moving old local files and Postgres replays into the bucket is no longer done on startup. Run it
            // deliberately with scripts/migrate-files-to-s3.ps1 (the server's --migrate-files / --migrate-replays modes)

            // Set up Authorization Manager. Keys are non-expiring RSA keys, not X509 certs
            AuthorizationService = new AuthorizationService(DatabaseService, Config.ServerSigningKey, Config.BeatKhanaPublicKey, Config.PluginPublicKey, Config.MockPublicKey);

            // Create the default server list
            ServerConnections = new List<TAClient>();

            // If we have a token, start a qualifier bot
            if (!string.IsNullOrEmpty(Config.BotToken) && Config.BotToken != "[botToken]")
            {
                //We need to await this so the DI framework has time to load the database service
                QualifierBot = new QualifierBot(DiscordCallback_GetTournamentsWhereUserIsAdmin, DiscordCallback_AddAuthorizedUser, botToken: Config.BotToken);
                await QualifierBot.Start();
            }

            // Give our new server a sense of self :P
            Self = new User()
            {
                Guid = Guid.Empty.ToString(),
                Name = Config.ServerName ?? "HOST"
            };

            Logger.Info("Starting the server...");

            // Set up OAuth Server if Discord credentials are configured. It no longer has its own listener;
            // OAuthController serves its callback on the one Kestrel port at /oauth
            if (Config.OAuthConfigured)
            {
                oauthServer = new OAuthServer(AuthorizationService, Config.OAuthRedirectUrl, Config.OAuthClientId, Config.OAuthClientSecret);
                oauthServer.UserNeedsToUpdate += OAuthServer_UserNeedsToUpdate;
            }

            // The server no longer owns listeners; Kestrel accepts every connection and hands websockets here
            server = new Server();
            server.ClientConnected += Server_ClientConnected;
            server.ClientDisconnected += Server_ClientDisconnected;
            server.PacketReceived += Server_PacketReceived_AckHandler;

            var serviceCollection = new ServiceCollection()
                .AddSingleton(this)
                .AddSingleton(server)
                .AddSingleton(StateManager)
                .AddSingleton(DatabaseService)
                .AddSingleton(AuthorizationService)
                .AddSingleton(ReplayStorage)
                .AddSingleton(ReplayUploads)
                .AddSingleton(FileService)
                .AddSingleton(SaberUploads)
                .AddSingleton(DownloadService);

            if (QualifierBot != null)
            {
                serviceCollection.AddSingleton(QualifierBot);
            }

            // Registered so OAuthController can reach it. Absent when Discord OAuth is not configured
            if (oauthServer != null)
            {
                serviceCollection.AddSingleton(oauthServer);
            }

            var serviceProvider = serviceCollection.BuildServiceProvider();

            PacketService = new PacketService.PacketService(this, AuthorizationService, DatabaseService, oauthServer);
            PacketService.Initialize(Assembly.GetExecutingAssembly(), serviceProvider);

            server.Start();

            // Add self to known servers. One public endpoint now, so the game and websocket ports are the same
            await StateManager.AddServer(new CoreServer
            {
                Address = Config.Address,
                Port = Config.PublicPort,
                WebsocketPort = Config.PublicPort,
                Name = Config.ServerName
            });

            // (Optional) Verify that this server can be reached from the outside
            await Verifier.VerifyServer(Config.Address, Config.PublicPort);

            if (onServiceCollectionCreated != null)
            {
                onServiceCollectionCreated?.Invoke(serviceCollection);
            }
        }

        private async Task<List<Tournament>> DiscordCallback_GetTournamentsWhereUserIsAdmin(string userId)
        {
            var tournamentDatabase = DatabaseService.NewTournamentDatabaseContext();

            return await tournamentDatabase.GetTournamentsWhereUserIsAdmin(userId);
        }

        private void DiscordCallback_AddAuthorizedUser(string tournamentId, string userId, List<Role> permissions)
        {
            var tournamentDatabase = DatabaseService.NewTournamentDatabaseContext();

            tournamentDatabase.AddAuthorizedUser(tournamentId, userId, permissions.Select(x => x.RoleId).ToArray());
        }

        private Task OAuthServer_UserNeedsToUpdate(string userId)
        {
            var packetId = PendingOAuthUsersPacketIds[userId];

            PendingOAuthUsersPacketIds.Remove(userId);

            return Send(Guid.Parse(userId), new Packet
            {
                Response = new Response
                {
                    Type = Response.ResponseType.Fail,
                    connect = new Response.Connect
                    {
                        ServerVersion = WEBSOCKET_VERSION_CODE,
                        Message = $"Version mismatch, this server expected version {WEBSOCKET_VERSION} (TAUI version: {TAUI_VERSION})",
                        Reason = Response.Connect.ConnectFailReason.IncorrectVersion
                    },
                    RespondingToPacketId = packetId
                }
            });
        }

        public void Shutdown()
        {
            Scheduler?.Dispose();
            WebhookService?.Dispose();
            server.Shutdown();
        }

        public void AddServerConnection(TAClient serverConnection)
        {
            ServerConnections.Add(serverConnection);
        }

        private async Task Server_ClientDisconnected(ConnectedUser client)
        {
            Logger.Error($"Client Disconnected! {client.id}");

            foreach (var tournament in StateManager.GetTournaments())
            {
                var users = StateManager.GetUsers(tournament.Guid);
                var user = users.FirstOrDefault(x => x.Guid == client.id.ToString());
                if (user != null)
                {
                    await StateManager.RemoveUser(tournament.Guid, user);
                }
            }
        }

        private Task Server_ClientConnected(ConnectedUser client)
        {
            return Task.CompletedTask;
        }

        static string LogPacket(Packet packet)
        {
            string secondaryInfo = string.Empty;
            if (packet.packetCase == Packet.packetOneofCase.Command)
            {
                var command = packet.Command;
                if (command.TypeCase == Command.TypeOneofCase.play_song)
                {
                    var playSong = command.play_song;
                    secondaryInfo = playSong.GameplayParameters.Beatmap.LevelId + " : " +
                                    playSong.GameplayParameters.Beatmap.Difficulty;
                }
                else
                {
                    secondaryInfo = command.TypeCase.ToString();
                }
            }
            else if (packet.packetCase == Packet.packetOneofCase.Request)
            {
                var request = packet.Request;
                if (request.TypeCase == Request.TypeOneofCase.load_song)
                {
                    var loadSong = request.load_song;
                    secondaryInfo = loadSong.LevelId;
                }
            }
            else if (packet.packetCase == Packet.packetOneofCase.Event)
            {
                var @event = packet.Event;

                secondaryInfo = @event.ChangedObjectCase.ToString();
                if (@event.ChangedObjectCase == Event.ChangedObjectOneofCase.user_updated)
                {
                    var user = @event.user_updated.User;
                    secondaryInfo =
                        $"{secondaryInfo} from ({user.Name} : {user.DownloadState}) : ({user.PlayState} : {user.StreamDelayMs})";
                }
                else if (@event.ChangedObjectCase == Event.ChangedObjectOneofCase.match_updated)
                {
                    var match = @event.match_updated.Match;
                    secondaryInfo = $"{secondaryInfo} ({match.SelectedMap?.GameplayParameters.Beatmap.Difficulty})";
                }
            }
            if (packet.packetCase == Packet.packetOneofCase.ForwardingPacket)
            {
                var forwardedpacketCase = packet.ForwardingPacket.Packet.packetCase;
                secondaryInfo = $"{forwardedpacketCase}";
            }

            return $"({packet.packetCase}) ({secondaryInfo})";
        }

        public Task InvokeAckReceived(Packet packet)
        {
            return AckReceived?.Invoke(packet.Acknowledgement, Guid.Parse(packet.From));
        }

        public async Task Send(Guid id, Packet packet)
        {
            Logger.Debug($"Sending data: {LogPacket(packet)}");
            packet.From = Self?.Guid ?? Guid.Empty.ToString();
            await server.Send(id, new PacketWrapper(packet));
        }

        public async Task Send(Guid[] ids, Packet packet)
        {
            Logger.Debug($"Sending data: {LogPacket(packet)}");
            packet.From = Self?.Guid ?? Guid.Empty.ToString();
            await server.Send(ids, new PacketWrapper(packet));
        }

        public async Task ForwardTo(Guid[] ids, Guid from, Packet packet)
        {
            packet.From = from.ToString();
            Logger.Debug($"Sending data: {LogPacket(packet)}");
            await server.Send(ids, new PacketWrapper(packet));
        }

        public async Task BroadcastToAllInTournament(Guid tournamentId, Packet packet)
        {
            if (packet.Event != null)
                WebhookService.PublishEvent(tournamentId.ToString(), packet.Event);
            packet.From = Self.Guid;
            Logger.Debug($"Sending data: {LogPacket(packet)}");
            await server.Send(StateManager.GetUsers(tournamentId.ToString()).Select(x => Guid.Parse(x.Guid)).ToArray(), new PacketWrapper(packet));
        }

        public async Task BroadcastToAllClients(Packet packet)
        {
            packet.From = Self.Guid;
            Logger.Debug($"Sending data: {LogPacket(packet)}");
            await server.Broadcast(new PacketWrapper(packet));
        }

        public void PublishWebhook(
            string tournamentId,
            Webhook.Trigger trigger,
            string oneOfKind,
            object payload
        ) => WebhookService.Publish(tournamentId, trigger, oneOfKind, payload);

        public void PublishWebhookEvent(string tournamentId, Event @event) =>
            WebhookService.PublishEvent(tournamentId, @event);

        private Task Server_PacketReceived_AckHandler(ConnectedUser user, Packet packet)
        {
            Logger.Debug($"Received data: {LogPacket(packet)}");

            //Ready to go, only disabled since it is currently unusued
            /*if (packet.packetCase != Packet.packetOneofCase.Acknowledgement)
            {
                await Send(Guid.Parse(packet.From), new Packet
                {
                    Acknowledgement = new Acknowledgement
                    {
                        PacketId = packet.Id
                    }
                });
            }*/

            return Task.CompletedTask;
        }
    }
}
