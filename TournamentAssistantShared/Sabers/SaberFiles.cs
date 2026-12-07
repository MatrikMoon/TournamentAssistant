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

        // The replay header custom field which holds the guid of the shared saber
        public const string ReplayCustomField = "sabers";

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
