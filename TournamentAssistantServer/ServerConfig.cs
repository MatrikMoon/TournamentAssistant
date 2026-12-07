using Microsoft.IdentityModel.Tokens;
using System;
using System.Security.Cryptography.X509Certificates;
using TournamentAssistantServer.Utilities;
using TournamentAssistantShared;

namespace TournamentAssistantServer
{
    internal class ServerConfig
    {
        public const string DefaultS3Endpoint = "https://api.s3.beatkhana.com";
        public const string DefaultS3Bucket = "tournamentassistant";
        public const string DefaultS3Region = "us-east-1";

        // Server settings
        public Config Config { get; private set; }
        public string Address { get; private set; }
        public int Port { get; private set; }
        public string BotToken { get; private set; }
        public string ServerName { get; private set; }

        // Overlay settings
        public int WebsocketPort { get; private set; }
        public bool WebsocketUseSsl { get; private set; }

        // REST API / file server settings
        public bool ApiUseSsl { get; private set; }

        // Replay storage settings
        // A postgres URL like postgres://user:password@host:5432/database. Replays aren't stored when it's empty
        public string ReplayDatabaseUrl { get; private set; }
        // Where replay download links point to, for when the API is behind a reverse proxy
        public string ReplayDownloadBaseUrl { get; private set; }

        // File storage settings
        // Images, custom sabers and replays go to this S3 compatible bucket. Without an access key they're kept in files/FileServerContent instead
        public string S3Endpoint { get; private set; }
        public string S3Bucket { get; private set; }
        public string S3Region { get; private set; }
        public string S3AccessKey { get; private set; }
        public string S3SecretKey { get; private set; }
        public bool S3Configured => !string.IsNullOrWhiteSpace(S3AccessKey) && !string.IsNullOrWhiteSpace(S3SecretKey);

        // Oauth Settings
        public int OAuthPort { get; private set; }
        public string OAuthClientId { get; private set; }
        public string OAuthClientSecret { get; private set; }

        // Keys
#if DEBUG
        public X509Certificate2 ServerCert { get; } = new("files/server-dev.pfx", "password");
#else
        public X509Certificate2 ServerCert { get; } = new("files/server.pfx", "password");
#endif
        public RsaSecurityKey BeatKhanaPublicKey { get; private set; }
        public X509Certificate2 PluginCert { get; } = new("files/player.pfx", "TAPlayerPass");
#if true
        public X509Certificate2 MockCert { get; } = new("files/mock.pfx", "password");
#else
        public X509Certificate2 MockCert { get; } = null;
#endif

        public ServerConfig(string botTokenArg = null)
        {
            BeatKhanaPublicKey = new RsaSecurityKey(RSAUtilities.CreateRsaFromPublicKeyPem("files/beatkhana-public.pem"));

            Config = new Config("files/serverConfig.json");

            var portValue = Config.GetString("port");
            if (portValue == string.Empty)
            {
                portValue = "8675";
                Config.SaveString("port", portValue);
            }

            var nameValue = Config.GetString("serverName");
            if (nameValue == string.Empty)
            {
                nameValue = "Default Server Name";
                Config.SaveString("serverName", nameValue);
            }

            var addressValue = Config.GetString("serverAddress");
            if (addressValue == string.Empty || addressValue == "[serverAddress]")
            {
                addressValue = "[serverAddress]";
                Config.SaveString("serverAddress", addressValue);
            }

            var overlayPortValue = Config.GetString("overlayPort");
            if (overlayPortValue == string.Empty || overlayPortValue == "[overlayPort]")
            {
                overlayPortValue = "8676";
                Config.SaveString("overlayPort", overlayPortValue);
            }

            var websocketUseSslValue = Config.GetString("websocketUseSsl");
            if (!bool.TryParse(websocketUseSslValue, out var websocketUseSsl))
            {
                websocketUseSsl = true;
                Config.SaveString("websocketUseSsl", websocketUseSsl.ToString());
            }

            var apiUseSslValue = Config.GetString("apiUseSsl");
            if (!bool.TryParse(apiUseSslValue, out var apiUseSsl))
            {
                apiUseSsl = true;
                Config.SaveString("apiUseSsl", apiUseSsl.ToString());
            }

            var oauthPortValue = Config.GetString("oauthPort");
            if (oauthPortValue == string.Empty || oauthPortValue == "[oauthPort]")
            {
                oauthPortValue = "8677";
                Config.SaveString("oauthPort", oauthPortValue);
            }

            var discordClientId = Config.GetString("discordClientId");
            if (discordClientId == string.Empty)
            {
                discordClientId = string.Empty;
                Config.SaveString("discordClientId", "[discordClientId]");
            }

            var discordClientSecret = Config.GetString("discordClientSecret");
            if (discordClientSecret == string.Empty)
            {
                discordClientSecret = string.Empty;
                Config.SaveString("discordClientSecret", "[discordClientSecret]");
            }

            var botTokenValue = Config.GetString("botToken");
            if (botTokenValue == string.Empty || botTokenValue == "[botToken]")
            {
                botTokenValue = botTokenArg;
                Config.SaveString("botToken", "[botToken]");
            }

            var replayDatabaseUrl = Config.GetString("replayDatabaseUrl");
            if (replayDatabaseUrl == "[replayDatabaseUrl]")
            {
                replayDatabaseUrl = string.Empty;
            }
            else if (replayDatabaseUrl == string.Empty)
            {
                Config.SaveString("replayDatabaseUrl", "[replayDatabaseUrl]");
            }

            var replayDownloadBaseUrl = Config.GetString("replayDownloadBaseUrl");
            if (replayDownloadBaseUrl == string.Empty)
            {
                Config.SaveString("replayDownloadBaseUrl", "[replayDownloadBaseUrl]");
            }
            if (replayDownloadBaseUrl == string.Empty || replayDownloadBaseUrl == "[replayDownloadBaseUrl]")
            {
                replayDownloadBaseUrl = $"https://{addressValue}:8678";
            }

            S3Endpoint = ReadSetting("s3Endpoint", "TA_S3_ENDPOINT", DefaultS3Endpoint).TrimEnd('/');
            S3Bucket = ReadSetting("s3Bucket", "TA_S3_BUCKET", DefaultS3Bucket);
            S3Region = ReadSetting("s3Region", "TA_S3_REGION", DefaultS3Region);
            S3AccessKey = ReadSecret("s3AccessKey", "TA_S3_ACCESS_KEY");
            S3SecretKey = ReadSecret("s3SecretKey", "TA_S3_SECRET_KEY");

            ReplayDatabaseUrl = replayDatabaseUrl;
            ReplayDownloadBaseUrl = replayDownloadBaseUrl.TrimEnd('/');
            Address = addressValue;
            Port = int.Parse(portValue);
            WebsocketPort = int.Parse(overlayPortValue);
            WebsocketUseSsl = websocketUseSsl;
            ApiUseSsl = apiUseSsl;
            OAuthPort = int.Parse(oauthPortValue);
            OAuthClientId = discordClientId;
            OAuthClientSecret = discordClientSecret;
            BotToken = botTokenValue;
            ServerName = nameValue;
        }
            // An environment variable wins over serverConfig.json, so containers can be configured without editing the file
        private string ReadSetting(string name, string environmentVariable, string defaultValue)
        {
            var fromEnvironment = Environment.GetEnvironmentVariable(environmentVariable);
            if (!string.IsNullOrWhiteSpace(fromEnvironment)) return fromEnvironment.Trim();

            var value = Config.GetString(name);
            if (string.IsNullOrWhiteSpace(value))
            {
                Config.SaveString(name, defaultValue);
                return defaultValue;
            }
            return value.Trim();
        }

        // Secrets have no default, an empty or placeholder value means the setting isn't used
        private string ReadSecret(string name, string environmentVariable)
        {
            var fromEnvironment = Environment.GetEnvironmentVariable(environmentVariable);
            if (!string.IsNullOrWhiteSpace(fromEnvironment)) return fromEnvironment.Trim();

            var placeholder = $"[{name}]";
            var value = Config.GetString(name);
            if (string.IsNullOrWhiteSpace(value))
            {
                Config.SaveString(name, placeholder);
                return string.Empty;
            }
            return value == placeholder ? string.Empty : value.Trim();
        }
    }
}
