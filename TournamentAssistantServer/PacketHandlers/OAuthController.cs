using Microsoft.AspNetCore.Mvc;
using System.Threading.Tasks;
using TournamentAssistantServer.PacketService.Attributes;
using TournamentAssistantServer.Sockets;

namespace TournamentAssistantServer.PacketHandlers
{
    // Discord's OAuth redirect lands here, on the one Kestrel port, at GET /oauth. The browser is sent back to
    // the client with its freshly signed token. Nothing here needs a token of its own.
    [ApiController]
    public class OAuthController : ControllerBase
    {
        // Property-injected by PropertyInjectionActivator. Null when OAuth is not configured.
        public OAuthServer OAuthServer { get; set; }

        [AllowUnauthorized]
        [HttpGet("/oauth")]
        public async Task<IActionResult> Callback([FromQuery] string code, [FromQuery] string state)
        {
            if (OAuthServer == null)
            {
                return NotFound("Discord OAuth is not configured on this server");
            }

            var html = await OAuthServer.HandleCallback(code, state);
            return Content(html, "text/html");
        }
    }
}
