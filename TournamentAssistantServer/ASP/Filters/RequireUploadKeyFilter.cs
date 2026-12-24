using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using TournamentAssistantServer.Downloads;

namespace TournamentAssistantServer.ASP.Filters
{
    // An authorization filter, so it runs before the body is read and nothing is received from anyone without the key
    public class RequireUploadKeyFilter : IAuthorizationFilter
    {
        private readonly DownloadService downloadService;

        public RequireUploadKeyFilter(DownloadService downloadService)
        {
            this.downloadService = downloadService;
        }

        public void OnAuthorization(AuthorizationFilterContext context)
        {
            if (!downloadService.UploadsEnabled)
            {
                context.Result = new ObjectResult("Uploads are disabled, set TA_DOWNLOADS_UPLOAD_KEY to allow them")
                {
                    StatusCode = StatusCodes.Status503ServiceUnavailable,
                };
                return;
            }

            if (!downloadService.IsUploadKey(context.HttpContext.Request.Headers[DownloadService.UploadKeyHeader]))
            {
                context.Result = new UnauthorizedResult();
            }
        }
    }
}
