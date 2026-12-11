using Microsoft.IdentityModel.Tokens;
using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using TournamentAssistantServer.Utilities;
using TournamentAssistantShared;

namespace TournamentAssistantServer
{
    // Configuration now comes from environment variables (see .env.example). A legacy files/serverConfig.json
    // is still read as a fallback so existing deployments keep working, but nothing is written to it anymore.
    //
    // Keys are RSA private/public keys, not X509 certificates, so they never expire. The server signs the tokens
    // it issues with TA_JWT_PRIVATE_KEY and verifies BeatKhana tokens with TA_BEATKHANA_PUBLIC_KEY.
    internal class ServerConfig
    {
        public const string DefaultS3Endpoint = "https://api.s3.beatkhana.com";
        public const string DefaultS3Bucket = "tournamentassistant";
        public const string DefaultS3Region = "us-east-1";

        // The one port everything is served on (websockets, /api, /live, /swagger, /bks, oauth). Plain http/ws;
        // a reverse proxy terminates TLS and upgrades to https/wss.
        public int ListenPort { get; private set; }

        // Only for a deployment with no reverse proxy: terminate TLS inside the server on ListenPort.
        public bool UseTls { get; private set; }
        public X509Certificate2 TlsCertificate { get; private set; }

        // The public host and port clients and the website reach the server on (behind the proxy). PublicPort is
        // what gets advertised in the server/tournament records; it is usually 443.
        public string Address { get; private set; }
        public int PublicPort { get; private set; }
        public string ServerName { get; private set; }
        public string BotToken { get; private set; }

        // The public base URL used to build links to stored files and the OAuth redirect, e.g.
        // https://server.ta.example.com . Defaults to https://{Address} .
        public string PublicBaseUrl { get; private set; }

        // File storage settings (S3). Without an access key, files stay on local disk under files/FileServerContent
        public string S3Endpoint { get; private set; }
        public string S3Bucket { get; private set; }
        public string S3Region { get; private set; }
        public string S3AccessKey { get; private set; }
        public string S3SecretKey { get; private set; }
        public bool S3Configured => !string.IsNullOrWhiteSpace(S3AccessKey) && !string.IsNullOrWhiteSpace(S3SecretKey);

        // The shared secret the build pipeline uploads downloads with. Uploads are off without one
        public string DownloadsUploadKey { get; private set; }

        // Discord OAuth (optional). Served from {PublicBaseUrl}/oauth on the one port.
        public string OAuthClientId { get; private set; }
        public string OAuthClientSecret { get; private set; }
        public bool OAuthConfigured => !string.IsNullOrWhiteSpace(OAuthClientId) && !string.IsNullOrWhiteSpace(OAuthClientSecret);
        public string OAuthRedirectUrl { get; private set; }

        // Keys. The server signing key is private (it signs the tokens the server issues); the rest are public
        // keys used only to verify tokens. None of them carry an expiry.
        public RsaSecurityKey ServerSigningKey { get; private set; }
        public RsaSecurityKey BeatKhanaPublicKey { get; private set; }
        // Used to verify legacy player and bot tokens. Null when no player key is configured.
        public RsaSecurityKey PluginPublicKey { get; private set; }
        // Used to verify mock-client tokens in testing. Null when no mock key is configured.
        public RsaSecurityKey MockPublicKey { get; private set; }

        private readonly Config _legacyConfig;

        public ServerConfig(string botTokenArg = null)
        {
            Directory.CreateDirectory("files");

            // Read legacy serverConfig.json only if it already exists; env always wins
            _legacyConfig = File.Exists("files/serverConfig.json") ? new Config("files/serverConfig.json") : null;

            ListenPort = ParseInt(Setting("TA_PORT", "port"), 8675);
            UseTls = ParseBool(Setting("TA_USE_TLS", null), false);

            Address = Setting("TA_SERVER_ADDRESS", "serverAddress");
            if (string.IsNullOrWhiteSpace(Address) || Address == "[serverAddress]") Address = "127.0.0.1";

            PublicPort = ParseInt(Setting("TA_PUBLIC_PORT", null), 443);
            ServerName = FirstNonEmpty(Setting("TA_SERVER_NAME", "serverName"), "Default Server Name");

            var baseUrl = Setting("TA_PUBLIC_BASE_URL", "replayDownloadBaseUrl");
            if (string.IsNullOrWhiteSpace(baseUrl) || baseUrl == "[replayDownloadBaseUrl]")
            {
                baseUrl = $"https://{Address}";
            }
            PublicBaseUrl = baseUrl.TrimEnd('/');

            BotToken = Secret("TA_BOT_TOKEN", "botToken");
            if (string.IsNullOrWhiteSpace(BotToken)) BotToken = botTokenArg;

            S3Endpoint = FirstNonEmpty(Setting("TA_S3_ENDPOINT", "s3Endpoint"), DefaultS3Endpoint).TrimEnd('/');
            S3Bucket = FirstNonEmpty(Setting("TA_S3_BUCKET", "s3Bucket"), DefaultS3Bucket);
            S3Region = FirstNonEmpty(Setting("TA_S3_REGION", "s3Region"), DefaultS3Region);
            S3AccessKey = Secret("TA_S3_ACCESS_KEY", "s3AccessKey");
            S3SecretKey = Secret("TA_S3_SECRET_KEY", "s3SecretKey");

            DownloadsUploadKey = Secret("TA_DOWNLOADS_UPLOAD_KEY", null);
            if (DownloadsUploadKey.Length > 0 && DownloadsUploadKey.Length < 32)
            {
                Logger.Warning("TA_DOWNLOADS_UPLOAD_KEY is shorter than 32 characters, use a long random key");
            }

            OAuthClientId = Secret("TA_DISCORD_CLIENT_ID", "discordClientId");
            OAuthClientSecret = Secret("TA_DISCORD_CLIENT_SECRET", "discordClientSecret");
            OAuthRedirectUrl = FirstNonEmpty(Setting("TA_OAUTH_REDIRECT_URL", null), $"{PublicBaseUrl}/oauth");

            // TLS certificate, only when terminating TLS in the server (no proxy)
            if (UseTls)
            {
                var pfxPath = FirstNonEmpty(Setting("TA_TLS_PFX_PATH", null), "files/server.pfx");
                var pfxPassword = FirstNonEmpty(Secret("TA_TLS_PFX_PASSWORD", null), "password");
                if (File.Exists(pfxPath))
                {
                    TlsCertificate = new X509Certificate2(pfxPath, pfxPassword);
                }
                else
                {
                    Logger.Warning($"TA_USE_TLS is set but {pfxPath} is missing; serving plain HTTP instead");
                    UseTls = false;
                }
            }

            ServerSigningKey = LoadServerSigningKey();
            BeatKhanaPublicKey = LoadBeatKhanaPublicKey();
            PluginPublicKey = LoadOptionalPublicKey("TA_PLUGIN_PUBLIC_KEY", "files/player.pfx", "TAPlayerPass");
            MockPublicKey = LoadOptionalPublicKey("TA_MOCK_PUBLIC_KEY", "files/mock.pfx", "password");
        }

        // The non-expiring RSA key the server signs its tokens with. From TA_JWT_PRIVATE_KEY (PEM), else a
        // persisted files/jwt-private.pem, else freshly generated and saved so restarts keep the same key.
        private RsaSecurityKey LoadServerSigningKey()
        {
            var pem = Env("TA_JWT_PRIVATE_KEY");
            if (!string.IsNullOrWhiteSpace(pem))
            {
                Logger.Info("Using the JWT signing key from TA_JWT_PRIVATE_KEY");
                return new RsaSecurityKey(RSAUtilities.RsaFromPrivatePem(pem));
            }

            const string path = "files/jwt-private.pem";
            if (File.Exists(path))
            {
                return new RsaSecurityKey(RSAUtilities.RsaFromPrivatePem(File.ReadAllText(path)));
            }

            Logger.Warning("No TA_JWT_PRIVATE_KEY set and no files/jwt-private.pem; generating a new signing key.");
            Logger.Warning("Set TA_JWT_PRIVATE_KEY in .env to this key so every deployment uses the same one.");
            var rsa = RSAUtilities.GenerateRsa(3072);
            try { File.WriteAllText(path, RSAUtilities.ExportPrivatePem(rsa)); }
            catch (Exception e) { Logger.Warning($"Could not persist {path}: {e.Message}"); }
            return new RsaSecurityKey(rsa);
        }

        private RsaSecurityKey LoadBeatKhanaPublicKey()
        {
            var pem = Env("TA_BEATKHANA_PUBLIC_KEY");
            if (!string.IsNullOrWhiteSpace(pem))
            {
                return new RsaSecurityKey(RSAUtilities.RsaFromPublicPem(pem));
            }
            if (File.Exists("files/beatkhana-public.pem"))
            {
                return new RsaSecurityKey(RSAUtilities.CreateRsaFromPublicKeyPem("files/beatkhana-public.pem"));
            }
            Logger.Warning("No BeatKhana public key configured; BeatKhana sign-in will not work.");
            return null;
        }

        // Loads a public key used only to verify tokens, from a PEM env var or, failing that, the public half of
        // a legacy .pfx. Verifying with a raw RSA public key means a certificate's expiry never blocks a token.
        private RsaSecurityKey LoadOptionalPublicKey(string envName, string legacyPfxPath, string legacyPfxPassword)
        {
            var pem = Env(envName);
            if (!string.IsNullOrWhiteSpace(pem))
            {
                return new RsaSecurityKey(RSAUtilities.RsaFromPublicPem(pem));
            }
            if (File.Exists(legacyPfxPath))
            {
                try
                {
                    using var cert = new X509Certificate2(legacyPfxPath, legacyPfxPassword);
                    return new RsaSecurityKey(cert.GetRSAPublicKey());
                }
                catch (Exception e)
                {
                    Logger.Warning($"Could not read {legacyPfxPath}: {e.Message}");
                }
            }
            return null;
        }

        private static string Env(string name) =>
            string.IsNullOrWhiteSpace(name) ? null : Environment.GetEnvironmentVariable(name);

        // Env first, then legacy serverConfig.json, then empty
        private string Setting(string envName, string legacyJsonName)
        {
            var env = Env(envName);
            if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
            if (legacyJsonName != null && _legacyConfig != null)
            {
                var value = _legacyConfig.GetString(legacyJsonName);
                if (!string.IsNullOrWhiteSpace(value) && !value.StartsWith("[")) return value.Trim();
            }
            return string.Empty;
        }

        // Same as Setting, but a placeholder "[name]" counts as unset
        private string Secret(string envName, string legacyJsonName)
        {
            var value = Setting(envName, legacyJsonName);
            return value.StartsWith("[") && value.EndsWith("]") ? string.Empty : value;
        }

        private static string FirstNonEmpty(string value, string fallback) =>
            string.IsNullOrWhiteSpace(value) ? fallback : value;

        private static int ParseInt(string value, int fallback) =>
            int.TryParse(value, out var parsed) ? parsed : fallback;

        private static bool ParseBool(string value, bool fallback) =>
            bool.TryParse(value, out var parsed) ? parsed : fallback;
    }
}
