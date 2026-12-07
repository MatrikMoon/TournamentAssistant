using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using TournamentAssistantServer.FileStorage;
using TournamentAssistantServer.PacketService.Attributes;

namespace TournamentAssistantServer.PacketHandlers
{
    [ApiController]
    [Route("api/[controller]")]
    public class FileController : Controller
    {
        public const int ImageMinimumBytes = 512;
        public const int ImageMaximumBytes = 10_000_000;

        public FileService FileService { get; set; }

        // Images live in the S3 bucket (or files/FileServerContent without one) and are found through the file database
        [HttpGet("{filename}")]
        [AllowUnauthorized]
        public async Task<IActionResult> Download(string filename)
        {
            // Every image is named with the guid it was uploaded as
            if (!Guid.TryParse(filename, out _))
                return BadRequest("Invalid filename.");

            var stored = await FileService.Open(filename, FileKinds.Image);
            if (stored == null)
                return NotFound();

            // TODO!!: Shouldn't this be handled by the cors middleware? But it seems like it's not...
            Response.Headers["Access-Control-Allow-Origin"] = "*";
            Response.Headers["Cache-Control"] = "public, max-age=86400";

            if (stored.Value.Record.Size > 0) Response.ContentLength = stored.Value.Record.Size;
            return File(stored.Value.Contents, stored.Value.Record.ContentType);
        }

        /**
         * Sometimes, in rare cases (right now only for file
         * upload and download, ie: the tournament image server),
         * we don't need to bother the user with getting the a REST
         * token, since this is really the only call they'll be making with it...
         * So we'll be nice and allow websocket tokens in this one controller.
         */
        [HttpPost("upload")]
        [AllowFromWebsocket]
        public async Task<IActionResult> Upload(IFormFile file)
        {
            if (file == null || file.Length == 0 || !IsValidImage(file))
            {
                return BadRequest("No file uploaded, or invalid file. Image must be less than 10MB.");
            }

            // The name the image is stored and downloaded as, nothing from the uploaded file name is used
            var sanitizedFileName = Guid.NewGuid().ToString();

            byte[] data;
            using (var memory = new MemoryStream())
            {
                await file.CopyToAsync(memory);
                data = memory.ToArray();
            }

            try
            {
                await FileService.Save(FileKinds.Image, sanitizedFileName, FileService.ImageKey(sanitizedFileName), Path.GetFileName(file.FileName), FileService.ImageContentType(data), data, "");
            }
            catch (Exception e)
            {
                TournamentAssistantShared.Logger.Error($"Could not store uploaded image: {e.Message}");
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "The image could not be stored, try again later.");
            }

            // Response.Headers["Access-Control-Allow-Origin"] = "*";

            return CreatedAtAction(nameof(Download), new { filename = sanitizedFileName }, sanitizedFileName);
        }

        [NonAction]
        public static bool IsValidImage(IFormFile file)
        {
            //-------------------------------------------
            //  Check the image mime types
            //-------------------------------------------
            if (!string.Equals(file.ContentType, "image/jpg", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(file.ContentType, "image/jpeg", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(file.ContentType, "image/pjpeg", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(file.ContentType, "image/gif", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(file.ContentType, "image/x-png", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(file.ContentType, "image/png", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            //-------------------------------------------
            //  Check the image extension
            //-------------------------------------------
            var postedFileExtension = Path.GetExtension(file.FileName);
            if (!string.Equals(postedFileExtension, ".jpg", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(postedFileExtension, ".png", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(postedFileExtension, ".gif", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(postedFileExtension, ".jpeg", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            //-------------------------------------------
            //  Attempt to read the file and check the first bytes
            //-------------------------------------------
            try
            {
                //------------------------------------------
                //   Check whether the image size exceeding the limit or not
                //------------------------------------------ 
                if (file.Length < ImageMinimumBytes)
                {
                    return false;
                }

                if (file.Length > ImageMaximumBytes)
                {
                    return false;
                }

                using var memoryStream = new MemoryStream();
                file.CopyTo(memoryStream);

                byte[] buffer = new byte[ImageMinimumBytes];
                memoryStream.Read(buffer, 0, ImageMinimumBytes);
                string content = System.Text.Encoding.UTF8.GetString(buffer);
                if (Regex.IsMatch(content, @"<script|<html|<head|<title|<body|<pre|<table|<a\s+href|<img|<plaintext|<cross\-domain\-policy",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline))
                {
                    return false;
                }

                //-------------------------------------------
                //  Try to instantiate new Bitmap, if .NET will throw exception
                //  we can assume that it's not a valid image
                //-------------------------------------------

                /*try
                {
                    using var bitmap = new System.Drawing.Bitmap(memoryStream);
                }
                catch (Exception)
                {
                    return false;
                }*/
            }
            catch (Exception)
            {
                return false;
            }

            return true;
        }
    }
}
