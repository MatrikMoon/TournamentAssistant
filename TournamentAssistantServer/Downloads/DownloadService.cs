using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TournamentAssistantServer.FileStorage;

namespace TournamentAssistantServer.Downloads
{
    public static class DownloadCategories
    {
        public static readonly IReadOnlyList<(string Id, string Name)> All = new[]
        {
            ("pc-mods", "PC mods"),
            ("standalone-mods", "Standalone mods"),
            ("developer-tools", "Developer tools"),
            ("ui", "UI"),
        };

        public static bool Exists(string id) => All.Any(category => category.Id == id);
    }

    public class DownloadList
    {
        public List<DownloadCategory> Categories { get; set; } = new List<DownloadCategory>();
    }

    public class DownloadCategory
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public List<DownloadItem> Downloads { get; set; } = new List<DownloadItem>();
    }

    public class DownloadItem
    {
        public string Name { get; set; }
        // Always serves the latest version
        public string Url { get; set; }
        public DownloadVersion Latest { get; set; }
        // Older versions, newest first
        public List<DownloadVersion> History { get; set; }
    }

    public class DownloadVersion
    {
        public string Id { get; set; }
        public string Version { get; set; }
        public long Size { get; set; }
        public string Sha256 { get; set; }
        public DateTimeOffset UploadedAt { get; set; }
        // Always serves this version
        public string Url { get; set; }
    }

    // The files TA offers for download: mods, tools and the UI. A new upload under a name that already exists
    // becomes the latest version, and the one it replaces is moved to the history next to it
    public class DownloadService
    {
        public const string UploadKeyHeader = "X-Upload-Key";

        private static readonly Regex NamePattern = new Regex(@"^[A-Za-z0-9][A-Za-z0-9 ._()+-]{0,199}$");
        private static readonly Regex VersionPattern = new Regex(@"^[A-Za-z0-9][A-Za-z0-9._+-]{0,63}$");

        private readonly FileService _files;
        private readonly DownloadStore _store;
        private readonly byte[] _uploadKeyHash;
        private readonly SemaphoreSlim _publishLock = new SemaphoreSlim(1, 1);

        public bool UploadsEnabled => _uploadKeyHash != null;

        public DownloadService(FileService files, string uploadKey)
        {
            _files = files;
            _store = new DownloadStore(files.Store);
            _uploadKeyHash = string.IsNullOrEmpty(uploadKey) ? null : Hash(uploadKey);
        }

        public static bool IsValidName(string name) => name != null && NamePattern.IsMatch(name);

        public static bool IsValidVersion(string version) => version != null && VersionPattern.IsMatch(version);

        // Hashing both sides first makes the comparison take the same time whatever the length of the key
        public bool IsUploadKey(string key) =>
            _uploadKeyHash != null && !string.IsNullOrEmpty(key) && CryptographicOperations.FixedTimeEquals(Hash(key), _uploadKeyHash);

        public DownloadList List(string baseUrl)
        {
            var downloads = _store.All();
            var list = new DownloadList();

            foreach (var (id, name) in DownloadCategories.All)
            {
                var category = new DownloadCategory { Id = id, Name = name };

                foreach (var versions in downloads.Where(download => download.Category == id).GroupBy(download => download.Name))
                {
                    category.Downloads.Add(Describe(baseUrl, versions.ToList()));
                }

                list.Categories.Add(category);
            }

            return list;
        }

        // Null when there is no such download
        public DownloadItem Get(string baseUrl, string category, string name)
        {
            var versions = _store.Versions(category, name);
            return versions.Count == 0 ? null : Describe(baseUrl, versions);
        }

        // The latest version without an id, null when there is no such download or version
        public Download Find(string category, string name, string id)
        {
            if (id == null) return _store.Latest(category, name);

            var download = _store.Get(id);
            return download != null && download.Category == category && download.Name == name ? download : null;
        }

        public Task<Stream> Open(Download download) =>
            _files.StorageFor(download.File).Open(download.File.StorageKey);

        // Returns false for Changed when the file is the same as the latest version, which is then kept as it is
        public async Task<(Download Download, bool Changed)> Publish(string category, string name, string version, Stream contents)
        {
            var path = Path.GetTempFileName();

            try
            {
                using (var file = File.Create(path))
                {
                    await contents.CopyToAsync(file);
                }

                var sha256 = Sha256(path);

                await _publishLock.WaitAsync();
                try
                {
                    var previous = _store.Latest(category, name);
                    if (previous != null && previous.File.Sha256 == sha256 && previous.Version == version)
                    {
                        return (previous, false);
                    }

                    var key = FileService.DownloadKey(category, name);
                    if (previous != null && previous.File.StorageKey == key)
                    {
                        await MoveToHistory(previous);
                    }

                    var record = await _files.SaveFile(FileKinds.Download, Guid.NewGuid().ToString(), key, name, ContentType(path), path, sha256, "");
                    var download = new Download { File = record, Category = category, Name = name, Version = version };
                    _store.Add(download);

                    return (download, true);
                }
                finally
                {
                    _publishLock.Release();
                }
            }
            finally
            {
                File.Delete(path);
            }
        }

        // Until the new version is stored, the record already points at the copy, so the old version is served whole all along
        private async Task MoveToHistory(Download download)
        {
            var record = download.File;
            var historyKey = FileService.DownloadHistoryKey(download.Category, HistoryName(download));

            await _files.StorageFor(record).Copy(record.StorageKey, historyKey);

            record.StorageKey = historyKey;
            _files.Store.Upsert(record);
        }

        // TournamentAssistant.dll uploaded as 1.6.0 becomes TournamentAssistant-1.6.0-20261209-101500123.dll
        private static string HistoryName(Download download)
        {
            var stem = Path.GetFileNameWithoutExtension(download.Name);
            var extension = Path.GetExtension(download.Name);
            var version = string.IsNullOrEmpty(download.Version) ? "" : $"-{download.Version}";
            var uploadedAt = DateTimeOffset.FromUnixTimeMilliseconds(download.File.CreatedAt).UtcDateTime.ToString("yyyyMMdd-HHmmssfff");

            return $"{stem}{version}-{uploadedAt}{extension}";
        }

        private static DownloadItem Describe(string baseUrl, List<Download> versions)
        {
            var latest = versions.FirstOrDefault(download => download.Latest) ?? versions[0];
            var url = $"{baseUrl}/downloads/{latest.Category}/{Uri.EscapeDataString(latest.Name)}";

            return new DownloadItem
            {
                Name = latest.Name,
                Url = url,
                Latest = Describe(url, latest),
                History = versions.Where(download => download != latest).Select(download => Describe(url, download)).ToList(),
            };
        }

        private static DownloadVersion Describe(string downloadUrl, Download download) => new DownloadVersion
        {
            Id = download.File.Guid,
            Version = download.Version,
            Size = download.File.Size,
            Sha256 = download.File.Sha256,
            UploadedAt = DateTimeOffset.FromUnixTimeMilliseconds(download.File.CreatedAt),
            Url = $"{downloadUrl}/{download.File.Guid}",
        };

        private static string ContentType(string path)
        {
            var header = new byte[16];
            using (var file = File.OpenRead(path))
            {
                file.Read(header, 0, header.Length);
            }

            return FileService.ImageContentType(header);
        }

        private static string Sha256(string path)
        {
            using var sha = SHA256.Create();
            using var file = File.OpenRead(path);
            return BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
        }

        private static byte[] Hash(string key)
        {
            using var sha = SHA256.Create();
            return sha.ComputeHash(Encoding.UTF8.GetBytes(key));
        }
    }
}
