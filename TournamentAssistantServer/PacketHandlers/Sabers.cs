using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System;
using System.IO;
using System.Threading.Tasks;
using TournamentAssistantServer.ASP.Attributes;
using TournamentAssistantServer.FileStorage;
using TournamentAssistantServer.PacketService;
using TournamentAssistantServer.PacketService.Attributes;
using TournamentAssistantShared;
using TournamentAssistantShared.Models;
using TournamentAssistantShared.Models.Packets;
using TournamentAssistantShared.Sabers;
using Packets = TournamentAssistantShared.Models.Packets;

namespace TournamentAssistantServer.PacketHandlers
{
    // Custom sabers players chose to share with their replays. Replays name the saber they were played with by its guid,
    // and anyone can download a saber by that guid from /api/sabers/{guid}
    [ApiController]
    [Route("api/[controller]/[action]")]
    [Module(Packet.packetOneofCase.Request, "packet.Request.TypeCase")]
    public class Sabers : ControllerBase
    {
        public ExecutionContext ExecutionContext { get; set; }
        public TAServer TAServer { get; set; }
        public FileService FileService { get; set; }
        public SaberUploads SaberUploads { get; set; }

        [AllowFromPlayer]
        [PacketHandler((int)Packets.Request.TypeOneofCase.submit_saber)]
        [HttpPost]
        public async Task<ActionResult<Response.SubmitSaber>> SubmitSaber([FromBody] Request.SubmitSaber submitSaber, [FromUser] User user)
        {
            var saberGuid = SaberGuid.Normalize(submitSaber.SaberGuid);
            if (saberGuid == null)
            {
                return BadRequest(new Response.SubmitSaber { Message = "Invalid saber guid" });
            }

            var fileName = Path.GetFileName(submitSaber.FileName ?? "");
            if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > 200 || !SaberFiles.HasSaberExtension(fileName))
            {
                return BadRequest(new Response.SubmitSaber { SaberGuid = saberGuid, Message = "Only .saber, .whacker and .qsaber files can be shared" });
            }

            // The guid comes from the file's contents, so a saber the server already has never needs to be sent again
            if (submitSaber.ChunkIndex == 0 && await IsStored(saberGuid))
            {
                SaberUploads.Cancel(user.Guid, submitSaber.UploadId);
                return Stored(saberGuid, "Saber is already stored");
            }

            byte[] data;
            try
            {
                data = SaberUploads.AddChunk(user.Guid, submitSaber);
            }
            catch (InvalidDataException e)
            {
                return BadRequest(new Response.SubmitSaber { SaberGuid = saberGuid, Message = e.Message });
            }

            if (data == null)
            {
                return new Response.SubmitSaber
                {
                    SaberGuid = saberGuid,
                    Message = $"Received chunk {submitSaber.ChunkIndex + 1} of {submitSaber.ChunkCount}",
                };
            }

            if (SaberGuid.FromData(data) != saberGuid)
            {
                return BadRequest(new Response.SubmitSaber { SaberGuid = saberGuid, Message = "The saber doesn't match its guid" });
            }

            if (!SaberFiles.LooksLikeSaber(fileName, data))
            {
                return BadRequest(new Response.SubmitSaber { SaberGuid = saberGuid, Message = $"{fileName} is not a saber file" });
            }

            // Someone else may have finished uploading the same saber in the meantime
            if (!await IsStored(saberGuid))
            {
                try
                {
                    await FileService.Save(FileKinds.Saber, saberGuid, FileService.SaberKey(saberGuid, fileName), fileName, SaberFiles.ContentType(fileName), data, user.PlatformId);
                }
                catch (Exception e)
                {
                    Logger.Error($"Could not store saber {fileName} ({saberGuid}): {e.Message}");
                    return StatusCode(StatusCodes.Status503ServiceUnavailable, new Response.SubmitSaber { SaberGuid = saberGuid, Message = "The saber could not be stored, try again later" });
                }

                Logger.Info($"Stored saber {fileName} ({saberGuid}, {data.Length / 1024} KB) from {user.Name}");
            }

            return Stored(saberGuid, "Saber stored");
        }

        public class SaberDownload
        {
            public string SaberGuid { get; set; }
        }

        // Anyone can fetch any shared saber. The file keeps its original name, so it can be dropped straight into CustomSabers or Qosmetics.
        // A trailing extension, like /api/sabers/{guid}.saber, is allowed for tools that want one in the link
        [AllowUnauthorized]
        [HttpGet("/api/sabers/{SaberGuid}")]
        public async Task<IActionResult> Download([FromRoute] SaberDownload download)
        {
            var requested = download.SaberGuid ?? "";
            if (SaberFiles.HasSaberExtension(requested)) requested = Path.GetFileNameWithoutExtension(requested);

            var saberGuid = SaberGuid.Normalize(requested);
            if (saberGuid == null) return BadRequest("Invalid saber guid");

            var stored = await FileService.Open(saberGuid, FileKinds.Saber);
            if (stored == null) return NotFound();

            Response.Headers["Access-Control-Allow-Origin"] = "*";
            // A guid always names the same file
            Response.Headers["Cache-Control"] = "public, max-age=31536000, immutable";

            if (stored.Value.Record.Size > 0) Response.ContentLength = stored.Value.Record.Size;
            return File(stored.Value.Contents, stored.Value.Record.ContentType, stored.Value.Record.FileName);
        }

        private async Task<bool> IsStored(string saberGuid)
        {
            var record = FileService.Store.Get(saberGuid);
            if (record == null || record.Kind != FileKinds.Saber) return false;

            try
            {
                return await FileService.StorageFor(record).Size(record.StorageKey) == record.Size;
            }
            catch (Exception e)
            {
                Logger.Warning($"Could not check stored saber {saberGuid}: {e.Message}");
                return false;
            }
        }

        private Response.SubmitSaber Stored(string saberGuid, string message) => new Response.SubmitSaber
        {
            SaberGuid = saberGuid,
            Complete = true,
            Message = message,
            DownloadUrl = $"{TAServer?.ApiBaseUrl}/api/sabers/{saberGuid}",
        };
    }
}
