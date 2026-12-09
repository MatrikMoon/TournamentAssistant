using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using TournamentAssistantServer.Downloads;
using TournamentAssistantServer.PacketService.Attributes;
using TournamentAssistantShared;

namespace TournamentAssistantServer.PacketHandlers
{
    // The mods, tools and UI builds TA offers. Anyone can list and download them, and the build pipeline uploads
    // new versions with the key in TA_DOWNLOADS_UPLOAD_KEY
    [ApiController]
    [Route("downloads")]
    public class DownloadController : ControllerBase
    {
        private const long MaximumUploadBytes = 1L << 30;

        public DownloadService DownloadService { get; set; }
        public TAServer TAServer { get; set; }

        public class DownloadUpload
        {
            public IFormFile File { get; set; }
            // Stored under the uploaded file's own name when left out
            public string Name { get; set; }
            public string Version { get; set; }
        }

        [HttpGet]
        [AllowUnauthorized]
        public ActionResult<DownloadList> List()
        {
            Response.Headers["Access-Control-Allow-Origin"] = "*";
            Response.Headers["Cache-Control"] = "no-cache";

            return DownloadService.List(TAServer.ApiBaseUrl);
        }

        [HttpGet("{category}/{name}")]
        [AllowUnauthorized]
        public Task<IActionResult> Latest(string category, string name) => Serve(category, name, null);

        [HttpGet("{category}/{name}/{id}")]
        [AllowUnauthorized]
        public Task<IActionResult> Previous(string category, string name, string id) => Serve(category, name, id);

        [HttpPost("{category}")]
        [AllowUnauthorized]
        [RequireUploadKey]
        [RequestSizeLimit(MaximumUploadBytes)]
        [RequestFormLimits(MultipartBodyLengthLimit = MaximumUploadBytes)]
        public async Task<ActionResult<DownloadItem>> Upload(string category, [FromForm] DownloadUpload upload)
        {
            if (!DownloadCategories.Exists(category))
            {
                return NotFound($"Unknown category, use one of: {string.Join(", ", DownloadCategories.All.Select(c => c.Id))}");
            }

            if (upload.File == null || upload.File.Length == 0)
            {
                return BadRequest("No file uploaded");
            }

            var name = string.IsNullOrWhiteSpace(upload.Name) ? Path.GetFileName(upload.File.FileName) : upload.Name.Trim();
            if (!DownloadService.IsValidName(name))
            {
                return BadRequest("Names start with a letter or digit and only use letters, digits, spaces and ._()+-");
            }

            var version = upload.Version?.Trim() ?? "";
            if (version.Length > 0 && !DownloadService.IsValidVersion(version))
            {
                return BadRequest("Versions start with a letter or digit and only use letters, digits and ._+-");
            }

            bool changed;
            try
            {
                using var contents = upload.File.OpenReadStream();
                (_, changed) = await DownloadService.Publish(category, name, version, contents);
            }
            catch (Exception e)
            {
                Logger.Error($"Could not store download {category}/{name}: {e.Message}");
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "The download could not be stored, try again later");
            }

            if (changed) Logger.Info($"Stored download {category}/{name} {version}".TrimEnd());

            var item = DownloadService.Get(TAServer.ApiBaseUrl, category, name);
            return changed ? StatusCode(StatusCodes.Status201Created, item) : Ok(item);
        }

        private async Task<IActionResult> Serve(string category, string name, string id)
        {
            var download = DownloadService.Find(category, name, id);
            if (download == null) return NotFound();

            var contents = await DownloadService.Open(download);
            if (contents == null) return NotFound();

            Response.Headers["Access-Control-Allow-Origin"] = "*";
            Response.Headers["Cache-Control"] = id == null ? "no-cache" : "public, max-age=31536000, immutable";

            if (download.File.Size > 0) Response.ContentLength = download.File.Size;
            return File(contents, download.File.ContentType, download.Name);
        }

        // Checked before the body is read, so nothing is received from anyone without the key
        [AttributeUsage(AttributeTargets.Method)]
        private class RequireUploadKey : Attribute, IAuthorizationFilter
        {
            public void OnAuthorization(AuthorizationFilterContext context)
            {
                var downloads = context.HttpContext.RequestServices.GetRequiredService<DownloadService>();

                if (!downloads.UploadsEnabled)
                {
                    context.Result = new ObjectResult("Uploads are disabled, set TA_DOWNLOADS_UPLOAD_KEY to allow them") { StatusCode = StatusCodes.Status503ServiceUnavailable };
                }
                else if (!downloads.IsUploadKey(context.HttpContext.Request.Headers[DownloadService.UploadKeyHeader]))
                {
                    context.Result = new UnauthorizedResult();
                }
            }
        }
    }
}
