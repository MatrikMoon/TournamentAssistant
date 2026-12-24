using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using TournamentAssistantShared;
using TournamentAssistantShared.Models;
using TournamentAssistantShared.SimpleJSON;

namespace TournamentAssistantServer.Sockets
{
    // Discord OAuth now rides on the one Kestrel port instead of its own HttpListener. OAuthController maps
    // GET /oauth to HandleCallback; GetOAuthUrl builds the authorize URL (used by the Connect handler).
    public class OAuthServer
    {
        public event Func<string, Task> UserNeedsToUpdate;

        private readonly string _oauthUrl;
        private readonly string _clientId;
        private readonly string _clientSecret;
        private readonly string _redirectUri;
        private readonly AuthorizationService _authorizationService;

        public OAuthServer(AuthorizationService authorizationService, string redirectUri, string clientId, string clientSecret)
        {
            _authorizationService = authorizationService;
            _clientId = clientId;
            _clientSecret = clientSecret;
            _redirectUri = redirectUri;
            _oauthUrl = $"https://discord.com/api/oauth2/authorize?client_id={clientId}&redirect_uri={Uri.EscapeDataString(_redirectUri)}&response_type=code&scope=identify";
        }

        public string GetOAuthUrl(string userId)
        {
            return $"{_oauthUrl}&state={_authorizationService.SignString(userId)}";
        }

        // Handles Discord's redirect back to /oauth. Returns the HTML to send to the browser.
        public async Task<string> HandleCallback(string code, string state)
        {
            try
            {
                var stateParts = (state ?? "").Split(',');

                if (stateParts.Length < 3)
                {
                    if (stateParts.Length > 0 && UserNeedsToUpdate != null)
                    {
                        await UserNeedsToUpdate.Invoke(stateParts[0]);
                    }
                    return "<script>window.close()</script>\r\n";
                }

                var userGuid = stateParts[0];
                var userGuidSignature = stateParts[1];
                var redirectUrl = stateParts[2];

                if (!_authorizationService.VerifyString(userGuid, userGuidSignature))
                {
                    throw new Exception("Failed to verify userGuid signature");
                }

                var parameters = HttpUtility.ParseQueryString(string.Empty);
                parameters["client_id"] = _clientId;
                parameters["client_secret"] = _clientSecret;
                parameters["code"] = code;
                parameters["grant_type"] = "authorization_code";
                parameters["redirect_uri"] = _redirectUri;
                parameters["scope"] = "identify";

                using var client = new HttpClient();
                var content = new StringContent(parameters.ToString());
                content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");

                var postResponse = await client.PostAsync("https://discord.com/api/oauth2/token", content);
                var responseJson = JSON.Parse(await postResponse.Content.ReadAsStringAsync());

                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(responseJson["token_type"], responseJson["access_token"]);

                var getResponse = await client.GetAsync("https://discord.com/api/users/@me");
                responseJson = JSON.Parse(await getResponse.Content.ReadAsStringAsync());

                var user = new User
                {
                    Guid = userGuid,
                    discord_info = new User.DiscordInfo
                    {
                        UserId = responseJson["id"],
                        Username = $"{responseJson["username"].Value}",
                        AvatarUrl = responseJson["avatar"],
                    },
                };

                var token = _authorizationService.GenerateWebsocketToken(user);
                return $"<script>window.location.href = \"{redirectUrl}?token={token}\"</script>\r\n";
            }
            catch (Exception e)
            {
                Logger.Error(e.Message);
                Logger.Error(e.StackTrace);
                return "<script>window.close()</script>\r\n";
            }
        }
    }
}
