using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace TournamentAssistantShared.Sabers
{
    // Custom saber files players can share with their replays: .saber (CustomSabers and CustomSabersLite), .whacker (Qosmetics and CustomSabersLite) and .qsaber (old Qosmetics)
    public static class SaberFiles
    {
        public const long MaxSize = 100L * 1024 * 1024;

        // The replay header custom field which holds the guid of the shared saber. This is the raw reference
        // and is kept exactly as it always was, so every existing TARF decoder still reads it unchanged.
        public const string ReplayCustomField = "sabers";

        // Added alongside "sabers": the endpoint a decoder can fetch the saber file from. "sabers_endpoint" is
        // the base (so the file is at {endpoint}{guid}) and "sabers_url" is the ready-made full URL. Both are
        // optional and purely additive; a decoder that only knows "sabers" ignores them.
        public const string ReplayEndpointField = "sabers_endpoint";
        public const string ReplayUrlField = "sabers_url";

        // The id of the ReplayStreamStart.replay_extensions entry that carries the shared saber reference during
        // live replay streaming. Viewers that don't know the id ignore it, matching the ScoreSaber Ludus pattern.
        public const string LiveExtensionId = "ta:saber";

        public static readonly string[] Extensions = { ".saber", ".whacker", ".qsaber" };

        public static bool HasSaberExtension(string fileName)
        {
            var extension = Path.GetExtension(fileName ?? "");
            return Extensions.Any(x => string.Equals(x, extension, StringComparison.OrdinalIgnoreCase));
        }

        // .saber and .qsaber files are Unity asset bundles, .whacker files are zips with a bundle and a package.json inside
        public static bool LooksLikeSaber(string fileName, byte[] data)
        {
            if (data == null || data.Length < 8) return false;

            var extension = Path.GetExtension(fileName ?? "").ToLowerInvariant();
            if (extension == ".whacker") return data[0] == 'P' && data[1] == 'K' && data[2] == 3 && data[3] == 4;
            if (extension == ".saber" || extension == ".qsaber")
            {
                var header = Encoding.ASCII.GetString(data, 0, 8);
                return header.StartsWith("UnityFS") || header.StartsWith("UnityWeb") || header.StartsWith("UnityRaw");
            }
            return false;
        }

        public static string ContentType(string fileName)
        {
            return Path.GetExtension(fileName ?? "").ToLowerInvariant() == ".whacker" ? "application/zip" : "application/octet-stream";
        }
    }

    // A shared saber, named by its content guid, together with where to fetch the file. Used to stamp a replay
    // header's custom fields and to carry the saber through live replay streaming. The JSON form is the payload
    // of the live ReplayStreamStart extension (SaberFiles.LiveExtensionId).
    public sealed class SaberReference
    {
        public string Guid { get; set; }
        public string FileName { get; set; }
        // The ready-made URL of the file, e.g. https://host/api/sabers/{guid}
        public string Url { get; set; }
        // The base the file is served from, e.g. https://host/api/sabers/ (so the file is at {Endpoint}{Guid})
        public string Endpoint { get; set; }

        public bool HasGuid => !string.IsNullOrWhiteSpace(Guid);

        // Derive the endpoint (everything up to and including the last '/') from a full download url
        public static string EndpointFromUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            var slash = url.LastIndexOf('/');
            return slash >= 0 ? url.Substring(0, slash + 1) : url;
        }

        public string ToJson()
        {
            var json = new SimpleJSON.JSONObject();
            if (!string.IsNullOrWhiteSpace(Guid)) json["guid"] = Guid;
            if (!string.IsNullOrWhiteSpace(FileName)) json["fileName"] = FileName;
            if (!string.IsNullOrWhiteSpace(Url)) json["url"] = Url;
            if (!string.IsNullOrWhiteSpace(Endpoint)) json["endpoint"] = Endpoint;
            return json.ToString();
        }

        public static SaberReference FromJson(string json)
        {
            try
            {
                var node = SimpleJSON.JSON.Parse(json ?? "");
                if (node == null) return null;
                var reference = new SaberReference
                {
                    Guid = Value(node, "guid"),
                    FileName = Value(node, "fileName"),
                    Url = Value(node, "url"),
                    Endpoint = Value(node, "endpoint"),
                };
                return reference.HasGuid ? reference : null;
            }
            catch
            {
                return null;
            }
        }

        private static string Value(SimpleJSON.JSONNode node, string key)
        {
            var value = node[key]?.Value;
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
    }

    // A saber's guid is made from the SHA-256 of its file: the first 16 bytes, marked as a version 8 (custom) UUID.
    // So every client names a saber the same way before uploading it, and the server never stores the same file twice.
    // TournamentAssistantStandalone/src/TA/SaberSharing.cpp derives it the same way
    public static class SaberGuid
    {
        public static string FromSha256(byte[] sha256)
        {
            if (sha256 == null || sha256.Length < 16) throw new ArgumentException("A SHA-256 hash is 32 bytes");

            var bytes = sha256.Take(16).ToArray();
            bytes[6] = (byte)((bytes[6] & 0x0F) | 0x80);
            bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);

            var hex = string.Concat(bytes.Select(x => x.ToString("x2")));
            return $"{hex.Substring(0, 8)}-{hex.Substring(8, 4)}-{hex.Substring(12, 4)}-{hex.Substring(16, 4)}-{hex.Substring(20, 12)}";
        }

        public static string FromData(byte[] data)
        {
            using var sha256 = SHA256.Create();
            return FromSha256(sha256.ComputeHash(data));
        }

        public static string Sha256Hex(byte[] data)
        {
            using var sha256 = SHA256.Create();
            return string.Concat(sha256.ComputeHash(data).Select(x => x.ToString("x2")));
        }

        // Accepts any casing, with or without dashes or braces, and returns the lowercase dashed form. Null when it isn't a guid
        public static string Normalize(string guid)
        {
            return Guid.TryParse(guid ?? "", out var parsed) ? parsed.ToString("D") : null;
        }
    }
}
