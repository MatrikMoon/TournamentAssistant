using Microsoft.IdentityModel.Logging;
using Microsoft.IdentityModel.Tokens;
using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using System.Text.Json;
using TournamentAssistantServer.Database;
using TournamentAssistantShared;
using TournamentAssistantShared.Models;
using TournamentAssistantServer.Sockets;

namespace TournamentAssistantServer
{
    // Tokens are signed and verified with raw RSA keys (ServerConfig), never X509 certificates, so a certificate's
    // validity period can never block a valid token (that was what expired the old mock cert). The server signs the
    // tokens it issues with its signing key; BeatKhana, legacy player and mock tokens are verified with public keys.
    public class AuthorizationService
    {
        public enum TokenKind
        {
            None,
            Player,
            Websocket,
            BotWebsocket,
            Rest,
            BeatKhanaWebsocket,
            BeatKhanaGame,
            BeatKhanaAuthoritative,
            MockPlayer,
            Readonly
        }

        private readonly DatabaseService _databaseService;
        private readonly RsaSecurityKey _serverSigningKey;
        private readonly RsaSecurityKey _beatKhanaPublicKey;
        private readonly RsaSecurityKey _pluginPublicKey;
        private readonly RsaSecurityKey _mockPublicKey;

        public AuthorizationService(
            DatabaseService databaseService,
            RsaSecurityKey serverSigningKey,
            RsaSecurityKey beatKhanaPublicKey,
            RsaSecurityKey pluginPublicKey,
            RsaSecurityKey mockPublicKey)
        {
            _databaseService = databaseService;
            _serverSigningKey = serverSigningKey;
            _beatKhanaPublicKey = beatKhanaPublicKey;
            _pluginPublicKey = pluginPublicKey;
            _mockPublicKey = mockPublicKey;
        }

        private SigningCredentials ServerSigningCredentials =>
            new SigningCredentials(_serverSigningKey, SecurityAlgorithms.RsaSha256);

        public string SignString(string targetString)
        {
            var signedBytes = _serverSigningKey.Rsa.SignData(Encoding.UTF8.GetBytes(targetString), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return $"{targetString},{HttpUtility.UrlEncode(Convert.ToBase64String(signedBytes))}";
        }

        public bool VerifyString(string targetString, string signature)
        {
            var messageBytes = Encoding.UTF8.GetBytes(targetString);
            var signatureBytes = Convert.FromBase64String(signature);
            return _serverSigningKey.Rsa.VerifyData(messageBytes, signatureBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }

        public string GenerateWebsocketToken(User user, bool isBotToken = false)
        {
            if (user.discord_info == null)
            {
                throw new ArgumentException("User must have had their Discord info populated before having a token generated");
            }

            // Both regular and bot tokens are now signed with the server key. Bot tokens just live far longer.
            var expClaim = new Claim("exp", DateTimeOffset.UtcNow.AddDays(5).ToUnixTimeSeconds().ToString());
            if (isBotToken)
            {
                expClaim = new Claim("exp", DateTimeOffset.UtcNow.AddYears(10).ToUnixTimeSeconds().ToString());
            }

            var claims = new[]
            {
                new Claim("iat", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString()),
                expClaim,
                new Claim("ta:discord_id", user.discord_info.UserId),
                new Claim("ta:discord_name", user.discord_info.Username),
                new Claim("ta:discord_avatar", user.discord_info.AvatarUrl),
            };

            var token = new JwtSecurityToken(
                issuer: "ta_server",
                audience: "ta_users",
                claims: claims,
                signingCredentials: ServerSigningCredentials
            );

            return new JwtSecurityTokenHandler().WriteToken(token);
        }

        public string GenerateRestToken(User user)
        {
            if (user.discord_info == null)
            {
                throw new ArgumentException("User must have had their Discord info populated before having a token generated");
            }

            var claims = new[]
            {
                new Claim("iat", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString()),
                new Claim("exp", DateTimeOffset.UtcNow.AddDays(5).ToUnixTimeSeconds().ToString()),
                new Claim("ta:discord_id", user.discord_info.UserId),
                new Claim("ta:discord_name", user.discord_info.Username),
                new Claim("ta:discord_avatar", user.discord_info.AvatarUrl),
                new Claim("ta:is_rest", "true"),
            };

            var token = new JwtSecurityToken(
                issuer: "ta_server",
                audience: "ta_users",
                claims: claims,
                signingCredentials: ServerSigningCredentials
            );

            return new JwtSecurityTokenHandler().WriteToken(token);
        }

        public bool VerifyUser(string token, ConnectedUser socketUser, out User user, bool allowSocketlessWebsocket = false, bool allowSocketlessPlayer = false)
        {
            return VerifyUser(token, socketUser, out user, out _, allowSocketlessWebsocket, allowSocketlessPlayer);
        }

        public bool VerifyUser(string token, ConnectedUser socketUser, out User user, out TokenKind tokenKind, bool allowSocketlessWebsocket = false, bool allowSocketlessPlayer = false)
        {
            tokenKind = TokenKind.None;

            if (string.IsNullOrWhiteSpace(token))
            {
                user = null;
                return false;
            }

            var verifiedTokenKind = TokenKind.None;

            bool Verified(TokenKind kind, bool verified)
            {
                if (verified)
                {
                    verifiedTokenKind = kind;
                }

                return verified;
            }

            var anySucceeded = Verified(TokenKind.BeatKhanaAuthoritative, VerifyBeatKhanaAuthoritativeToken(token, socketUser, out user)) ||
                Verified(TokenKind.Player, VerifyAsPlayer(token, socketUser, out user, allowSocketlessPlayer)) ||
                Verified(TokenKind.Websocket, VerifyAsWebsocket(token, socketUser, out user, allowSocketlessWebsocket)) ||
                Verified(TokenKind.BotWebsocket, VerifyBotTokenAsWebsocket(token, socketUser, out user, allowSocketlessWebsocket)) ||
                Verified(TokenKind.Rest, VerifyAsRest(token, socketUser, out user)) ||
                Verified(TokenKind.BeatKhanaGame, VerifyBeatKhanaGameTokenAsPlayer(token, socketUser, out user, allowSocketlessPlayer)) ||
                Verified(TokenKind.BeatKhanaWebsocket, VerifyBeatKhanaTokenAsWebsocket(token, socketUser, out user, allowSocketlessWebsocket)) ||
                Verified(TokenKind.MockPlayer, VerifyAsMockPlayer(token, socketUser, out user, allowSocketlessPlayer));

            tokenKind = verifiedTokenKind;

            if (!anySucceeded)
            {
                Logger.Error($"All validation methods failed.");
            }

            return anySucceeded;
        }

        private static bool HasScope(IEnumerable<Claim> claims, string requiredScope)
        {
            var scopeValues = claims
                .Where(c => c.Type == "scopes" || c.Type == "scope")
                .Select(c => c.Value);

            foreach (var scopeValue in scopeValues)
            {
                if (scopeValue == requiredScope)
                {
                    return true;
                }

                if (scopeValue.StartsWith("["))
                {
                    var scopes = JsonSerializer.Deserialize<string[]>(scopeValue);
                    if (scopes?.Contains(requiredScope) == true)
                    {
                        return true;
                    }
                }

                if (scopeValue.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries).Contains(requiredScope))
                {
                    return true;
                }
            }

            return false;
        }

        private bool VerifyBeatKhanaAuthoritativeToken(string token, ConnectedUser socketUser, out User user)
        {
            user = null;
            if (_beatKhanaPublicKey == null) return false;
            try
            {
                var validationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = false,
                    ValidateAudience = false,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = _beatKhanaPublicKey,
#if DEBUG
                    ClockSkew = TimeSpan.Zero
#endif
                };

                new JwtSecurityTokenHandler().ValidateToken(token, validationParameters, out var validatedToken);
                var claims = ((JwtSecurityToken)validatedToken).Claims;
                if (!HasScope(claims, "tournamentassistant:bks:authoritative"))
                {
                    user = null;
                    return false;
                }

                user = new User
                {
                    Guid = socketUser?.id.ToString() ?? Guid.Empty.ToString(),
                    Name = "BeatKhana Server",
                    ClientType = socketUser == null
                        ? User.ClientTypes.RESTConnection
                        : User.ClientTypes.WebsocketConnection,
                    discord_info = new User.DiscordInfo
                    {
                        UserId = "1311028961471365120",
                        Username = "BeatKhana Server",
                        AvatarUrl = string.Empty,
                    },
                };
                return true;
            }
            catch (Exception)
            {
                user = null;
                return false;
            }
        }

        private bool VerifyAsWebsocket(string token, ConnectedUser socketUser, out User user, bool allowSocketlessWebsocket = false)
        {
            try
            {
                var validationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = "ta_server",
                    ValidAudience = "ta_users",
                    IssuerSigningKey = _serverSigningKey,
#if DEBUG
                    ClockSkew = TimeSpan.Zero
#endif
                };

                IdentityModelEventSource.ShowPII = true;
                var principal = new JwtSecurityTokenHandler().ValidateToken(token, validationParameters, out var validatedToken);
                var claims = ((JwtSecurityToken)validatedToken).Claims;

                bool.TryParse(claims.FirstOrDefault(x => x.Type == "ta:is_rest")?.Value, out var isRest);
                var discordId = claims.First(x => x.Type == "ta:discord_id").Value;
                var discordUsername = claims.First(x => x.Type == "ta:discord_name").Value;
                var avatarUrl = $"https://cdn.discordapp.com/avatars/{claims.First(x => x.Type == "ta:discord_id").Value}/{claims.First(x => x.Type == "ta:discord_avatar").Value}.png";

                if (isRest || (socketUser == null && !allowSocketlessWebsocket))
                {
                    user = null;
                    return false;
                }

                // A guid discordId means it's a bot token, checked by VerifyBotTokenAsWebsocket instead
                if (Guid.TryParse(discordId, out var _)) {
                    user = null;
                    return false;
                }

                if (string.IsNullOrEmpty(discordId))
                {
                    avatarUrl = null;
                }

                user = new User
                {
                    Guid = socketUser?.id.ToString() ?? Guid.NewGuid().ToString(),
                    ClientType = User.ClientTypes.WebsocketConnection,
                    discord_info = new User.DiscordInfo
                    {
                        UserId = discordId,
                        Username = discordUsername,
                        AvatarUrl = avatarUrl
                    }
                };

                return true;
            }
            catch (Exception)
            {
            }

            user = null;
            return false;
        }

        private bool VerifyBotTokenAsWebsocket(string token, ConnectedUser socketUser, out User user, bool allowSocketlessWebsocket = false)
        {
            try
            {
                var userDatabase = _databaseService.NewUserDatabaseContext();

                if (!userDatabase.TokenExists(token))
                {
                    user = null;
                    return false;
                }

                // New bot tokens are signed with the server key; older ones were signed with the plugin key, so
                // accept either. Both have issuer ta_server.
                var signingKeys = new List<SecurityKey> { _serverSigningKey };
                if (_pluginPublicKey != null) signingKeys.Add(_pluginPublicKey);

                var validationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = "ta_server",
                    ValidAudience = "ta_users",
                    IssuerSigningKeys = signingKeys,
#if DEBUG
                    ClockSkew = TimeSpan.Zero
#endif
                };

                IdentityModelEventSource.ShowPII = true;
                var principal = new JwtSecurityTokenHandler().ValidateToken(token, validationParameters, out var validatedToken);
                var claims = ((JwtSecurityToken)validatedToken).Claims;

                bool.TryParse(claims.FirstOrDefault(x => x.Type == "ta:is_rest")?.Value, out var isRest);
                var discordId = claims.First(x => x.Type == "ta:discord_id").Value;
                var discordUsername = claims.First(x => x.Type == "ta:discord_name").Value;

                if (isRest || (socketUser == null && !allowSocketlessWebsocket))
                {
                    user = null;
                    return false;
                }

                user = new User
                {
                    Guid = socketUser?.id.ToString() ?? Guid.NewGuid().ToString(),
                    ClientType = User.ClientTypes.WebsocketConnection,
                    discord_info = new User.DiscordInfo
                    {
                        UserId = discordId,
                        Username = discordUsername,
                    }
                };

                return true;
            }
            catch (Exception)
            {
            }

            user = null;
            return false;
        }

        private bool VerifyAsRest(string token, ConnectedUser socketUser, out User user)
        {
            try
            {
                var validationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = "ta_server",
                    ValidAudience = "ta_users",
                    IssuerSigningKey = _serverSigningKey,
#if DEBUG
                    ClockSkew = TimeSpan.Zero
#endif
                };

                IdentityModelEventSource.ShowPII = true;
                var principal = new JwtSecurityTokenHandler().ValidateToken(token, validationParameters, out var validatedToken);
                var claims = ((JwtSecurityToken)validatedToken).Claims;

                bool.TryParse(claims.FirstOrDefault(x => x.Type == "ta:is_rest")?.Value, out var isRest);
                var discordId = claims.First(x => x.Type == "ta:discord_id").Value;
                var discordUsername = claims.First(x => x.Type == "ta:discord_name").Value;
                var avatarUrl = $"https://cdn.discordapp.com/avatars/{claims.First(x => x.Type == "ta:discord_id").Value}/{claims.First(x => x.Type == "ta:discord_avatar").Value}.png";

                if (!isRest || socketUser != null)
                {
                    user = null;
                    return false;
                }

                if (string.IsNullOrEmpty(discordId))
                {
                    avatarUrl = null;
                }

                user = new User
                {
                    Guid = Guid.Empty.ToString(),
                    ClientType = User.ClientTypes.RESTConnection,
                    discord_info = new User.DiscordInfo
                    {
                        UserId = discordId,
                        Username = discordUsername,
                        AvatarUrl = avatarUrl
                    }
                };

                return true;
            }
            catch (Exception)
            {
            }

            user = null;
            return false;
        }

        private bool VerifyBeatKhanaTokenAsWebsocket(string token, ConnectedUser socketUser, out User user, bool allowSocketlessWebsocket = false)
        {
            user = null;
            if (_beatKhanaPublicKey == null) return false;
            try
            {
                var validationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = false,
                    ValidateAudience = false,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = _beatKhanaPublicKey,
#if DEBUG
                    ClockSkew = TimeSpan.Zero
#endif
                };

                IdentityModelEventSource.ShowPII = true;
                var principal = new JwtSecurityTokenHandler().ValidateToken(token, validationParameters, out var validatedToken);
                var claims = ((JwtSecurityToken)validatedToken).Claims;

                bool.TryParse(claims.FirstOrDefault(x => x.Type == "ta:is_rest")?.Value, out var isRest);
                var discordId = claims.First(x => x.Type == "id").Value;
                var discordUsername = claims.First(x => x.Type == "username").Value;
                var avatarUrl = claims.First(x => x.Type == "avatarUrl").Value;

                if (isRest || (socketUser == null && !allowSocketlessWebsocket))
                {
                    user = null;
                    return false;
                }

                if (!HasScope(claims, "tournamentassistant"))
                {
                    user = null;
                    return false;
                }

                if (string.IsNullOrEmpty(discordId))
                {
                    avatarUrl = null;
                }

                user = new User
                {
                    Guid = socketUser?.id.ToString() ?? Guid.NewGuid().ToString(),
                    ClientType = User.ClientTypes.WebsocketConnection,
                    discord_info = new User.DiscordInfo
                    {
                        UserId = discordId,
                        Username = discordUsername,
                        AvatarUrl = avatarUrl
                    }
                };

                return true;
            }
            catch (Exception)
            {
            }

            user = null;
            return false;
        }

        private bool VerifyBeatKhanaGameTokenAsPlayer(string token, ConnectedUser socketUser, out User user, bool allowSocketlessPlayer = false)
        {
            user = null;
            if (_beatKhanaPublicKey == null) return false;
            try
            {
                if (socketUser == null && !allowSocketlessPlayer)
                {
                    user = null;
                    return false;
                }

                var validationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = false,
                    ValidateAudience = false,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = _beatKhanaPublicKey,
#if DEBUG
                    ClockSkew = TimeSpan.Zero
#endif
                };

                IdentityModelEventSource.ShowPII = true;
                var principal = new JwtSecurityTokenHandler().ValidateToken(token, validationParameters, out var validatedToken);
                var claims = ((JwtSecurityToken)validatedToken).Claims;

                if (!HasScope(claims, "tournamentassistant:game"))
                {
                    user = null;
                    return false;
                }

                var platformId = claims.FirstOrDefault(x => x.Type == "platformId")?.Value ??
                                 claims.FirstOrDefault(x => x.Type == "ta:platform_id")?.Value;
                if (string.IsNullOrWhiteSpace(platformId))
                {
                    user = null;
                    return false;
                }

                var username = claims.FirstOrDefault(x => x.Type == "username")?.Value ??
                               claims.FirstOrDefault(x => x.Type == "platformUsername")?.Value ??
                               "Quest Player";
                var discordId = claims.FirstOrDefault(x => x.Type == "id")?.Value ??
                                claims.FirstOrDefault(x => x.Type == "discordId")?.Value ??
                                string.Empty;
                var avatarUrl = claims.FirstOrDefault(x => x.Type == "avatarUrl")?.Value;

                user = new User
                {
                    Guid = socketUser?.id.ToString() ?? Guid.NewGuid().ToString(),
                    Name = username,
                    PlatformId = platformId,
                    ClientType = User.ClientTypes.Player,
                    discord_info = new User.DiscordInfo
                    {
                        UserId = discordId,
                        Username = username,
                        AvatarUrl = avatarUrl
                    }
                };

                return true;
            }
            catch (Exception)
            {
            }

            user = null;
            return false;
        }

        private bool VerifyAsPlayer(string token, ConnectedUser socketUser, out User user, bool allowSocketlessPlayer = false)
        {
            user = null;
            if (_pluginPublicKey == null) return false;
            try
            {
                if (socketUser == null && !allowSocketlessPlayer)
                {
                    user = null;
                    return false;
                }

                var validationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = "ta_plugin",
                    ValidAudience = "ta_users",
                    IssuerSigningKey = _pluginPublicKey,
                };

                IdentityModelEventSource.ShowPII = true;
                var principal = new JwtSecurityTokenHandler().ValidateToken(token, validationParameters, out var validatedToken);
                var claims = ((JwtSecurityToken)validatedToken).Claims;

                var discordId = claims.First(x => x.Type == "ta:discord_id").Value;
                var discordUsername = claims.First(x => x.Type == "ta:discord_name").Value;
                var avatarUrl = $"https://cdn.discordapp.com/avatars/{claims.First(x => x.Type == "ta:discord_id").Value}/{claims.First(x => x.Type == "ta:discord_avatar").Value}.png";

                if (string.IsNullOrEmpty(discordId))
                {
                    avatarUrl = null;
                }

                user = new User
                {
                    Guid = socketUser?.id.ToString() ?? Guid.NewGuid().ToString(),
                    Name = claims.First(x => x.Type == "ta:platform_username").Value,
                    PlatformId = claims.First(x => x.Type == "ta:platform_id").Value,
                    ClientType = User.ClientTypes.Player,
                    discord_info = new User.DiscordInfo
                    {
                        UserId = discordId,
                        Username = discordUsername,
                        AvatarUrl = avatarUrl
                    }
                };

                return true;
            }
            catch (Exception)
            {
            }

            user = null;
            return false;
        }

        private bool VerifyAsMockPlayer(string token, ConnectedUser socketUser, out User user, bool allowSocketlessPlayer = false)
        {
            user = null;
            if (_mockPublicKey == null) return false;
            try
            {
                if (socketUser == null && !allowSocketlessPlayer)
                {
                    user = null;
                    return false;
                }

                var validationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = "ta_plugin_mock",
                    ValidAudience = "ta_users",
                    IssuerSigningKey = _mockPublicKey,
                };

                IdentityModelEventSource.ShowPII = true;
                var principal = new JwtSecurityTokenHandler().ValidateToken(token, validationParameters, out var validatedToken);
                var claims = ((JwtSecurityToken)validatedToken).Claims;

                user = new User
                {
                    Guid = socketUser?.id.ToString() ?? Guid.NewGuid().ToString(),
                    Name = claims.First(x => x.Type == "ta:platform_username").Value,
                    PlatformId = claims.First(x => x.Type == "ta:platform_id").Value,
                    ClientType = User.ClientTypes.Player,
                    IsMock = true,
                    discord_info = new User.DiscordInfo
                    {
                        UserId = null,
                        Username = null,
                        AvatarUrl = null
                    }
                };

                return true;
            }
            catch (Exception e)
            {
                Logger.Error($"Failed to validate token as mock player:");
                Logger.Error(e.Message);
            }

            user = null;
            return false;
        }
    }
}
