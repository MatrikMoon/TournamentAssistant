using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TournamentAssistantShared;
using TournamentAssistantShared.Sabers;

namespace TournamentAssistantServer.FileStorage
{
    // Stores the server's files (tournament images, custom sabers, replays, downloads) in the S3 bucket, or on disk when no bucket is configured,
    // and keeps track of them in the file database
    public class FileService
    {
        // Where the file server used to keep everything, and where files go when there's no bucket
        public const string LocalRoot = "files/FileServerContent";
        private const string MigratedFolderName = ".migrated";

        public FileStore Store { get; }
        public LocalObjectStorage Local { get; }
        // Null when no bucket is configured
        public S3ObjectStorage S3 { get; }
        public bool HasS3 => S3 != null;

        private readonly SemaphoreSlim _migrationLock = new SemaphoreSlim(1, 1);

        public FileService(FileStore store, LocalObjectStorage local, S3ObjectStorage s3)
        {
            Store = store;
            Local = local;
            S3 = s3;
        }

        public IObjectStorage Primary => (IObjectStorage)S3 ?? Local;
        private string PrimaryName => HasS3 ? StorageNames.S3 : StorageNames.Local;

        public IObjectStorage StorageFor(FileRecord record)
        {
            if (record.Storage == StorageNames.S3)
            {
                if (S3 == null) throw new InvalidOperationException($"{record.Guid} is in the S3 bucket, but no bucket is configured");
                return S3;
            }
            return Local;
        }

        public static string ImageKey(string guid) => $"images/{guid}";
        public static string SaberKey(string guid, string fileName) => $"sabers/{guid}{Path.GetExtension(fileName).ToLowerInvariant()}";
        public static string ReplayKey(string tournamentId, string guid) => $"replays/{tournamentId}/{guid}.tarf";

        public static string DownloadKey(string category, string name) => $"downloads/{category}/{name}";
        public static string DownloadHistoryKey(string category, string historyName) => $"downloads/{category}/history/{historyName}";

        public async Task<FileRecord> Save(string kind, string guid, string key, string fileName, string contentType, byte[] data, string uploadedBy)
        {
            await Primary.Put(key, data, contentType);
            return Register(kind, guid, key, fileName, contentType, data.Length, SaberGuid.Sha256Hex(data), uploadedBy);
        }

        public async Task<FileRecord> SaveFile(string kind, string guid, string key, string fileName, string contentType, string path, string sha256, string uploadedBy)
        {
            await Primary.PutFile(key, path, contentType);
            return Register(kind, guid, key, fileName, contentType, new FileInfo(path).Length, sha256, uploadedBy);
        }

        private FileRecord Register(string kind, string guid, string key, string fileName, string contentType, long size, string sha256, string uploadedBy)
        {
            var record = new FileRecord
            {
                Guid = guid,
                Kind = kind,
                Storage = PrimaryName,
                StorageKey = key,
                FileName = fileName,
                ContentType = contentType,
                Size = size,
                Sha256 = sha256,
                UploadedBy = uploadedBy ?? "",
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
            Store.Upsert(record);
            return record;
        }

        // Null when the file isn't known or its contents are gone
        public async Task<(FileRecord Record, Stream Contents)?> Open(string guid, string kind)
        {
            var record = Store.Get(guid);
            if (record == null || record.Kind != kind) return null;

            var contents = await StorageFor(record).Open(record.StorageKey);
            if (contents == null) return null;
            return (record, contents);
        }

        public async Task Delete(string guid)
        {
            var record = Store.Get(guid);
            if (record == null) return;

            await StorageFor(record).Delete(record.StorageKey);
            Store.Delete(guid);
        }

        public static string ImageContentType(byte[] header)
        {
            if (header.Length >= 8 && header[0] == 0x89 && header[1] == 'P' && header[2] == 'N' && header[3] == 'G') return "image/png";
            if (header.Length >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF) return "image/jpeg";
            if (header.Length >= 6 && header[0] == 'G' && header[1] == 'I' && header[2] == 'F') return "image/gif";
            if (header.Length >= 12 && header[0] == 'R' && header[1] == 'I' && header[2] == 'F' && header[3] == 'F' && header[8] == 'W' && header[9] == 'E' && header[10] == 'B' && header[11] == 'P') return "image/webp";
            return "application/octet-stream";
        }

        // Runs on every start. Each step only touches files it hasn't handled yet, so restarting never uploads or registers anything twice:
        // 1. Images the old file server left in files/FileServerContent are added to the database, where they are
        // 2. With a bucket configured, everything still on disk is uploaded under its final key, checked, and the local copy moved to files/FileServerContent/.migrated
        public async Task MigrateLocalFiles()
        {
            await _migrationLock.WaitAsync();
            try
            {
                RegisterLegacyImages();
                if (HasS3) await UploadLocalFilesToS3();
            }
            catch (Exception e)
            {
                Logger.Error($"File migration failed, it will be tried again on the next start: {e}");
            }
            finally
            {
                _migrationLock.Release();
            }
        }

        private void RegisterLegacyImages()
        {
            var root = Path.GetFullPath(LocalRoot);
            if (!Directory.Exists(root)) return;

            var known = Store.GetGuids(FileKinds.Image);
            var registered = 0;
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(path);
                if (name.StartsWith(".") || name.EndsWith(".uploading") || known.Contains(name)) continue;

                // The old file server named every upload with a fresh guid and nothing else
                if (!Guid.TryParse(name, out _)) continue;

                var info = new FileInfo(path);
                var header = new byte[16];
                using (var stream = info.OpenRead())
                {
                    stream.Read(header, 0, header.Length);
                }

                Store.Upsert(new FileRecord
                {
                    Guid = name,
                    Kind = FileKinds.Image,
                    Storage = StorageNames.Local,
                    StorageKey = name,
                    FileName = name,
                    ContentType = ImageContentType(header),
                    Size = info.Length,
                    Sha256 = "",
                    UploadedBy = "",
                    CreatedAt = new DateTimeOffset(info.CreationTimeUtc).ToUnixTimeMilliseconds(),
                });
                registered++;
            }

            if (registered > 0) Logger.Info($"Added {registered} existing images to the file database");
        }

        private async Task UploadLocalFilesToS3()
        {
            var pending = Store.GetByStorage(StorageNames.Local);
            if (pending.Count == 0) return;

            Logger.Info($"Moving {pending.Count} files to {S3.Description}");
            var moved = 0;
            var missing = 0;
            foreach (var record in pending)
            {
                try
                {
                    var localSize = await Local.Size(record.StorageKey);
                    if (localSize < 0)
                    {
                        // Nothing on disk to upload. Keep the record, an operator may still put the file back
                        missing++;
                        continue;
                    }

                    var key = FinalKey(record);

                    // A restart between uploading and updating the database finds the object already there
                    if (await S3.Size(key) != localSize)
                    {
                        var localPath = Path.Combine(Path.GetFullPath(LocalRoot), record.StorageKey);
                        await S3.PutFile(key, localPath, record.ContentType);
                        if (await S3.Size(key) != localSize) throw new IOException($"{key} has the wrong size after uploading");
                    }

                    var localKey = record.StorageKey;
                    record.Storage = StorageNames.S3;
                    record.StorageKey = key;
                    Store.Upsert(record);

                    MoveToMigrated(localKey);
                    moved++;
                }
                catch (Exception e)
                {
                    Logger.Warning($"Could not move {record.Kind} {record.Guid} to S3, it will be tried again on the next start: {e.Message}");
                }
            }

            Logger.Info($"Moved {moved} files to S3" + (missing > 0 ? $", {missing} were missing on disk" : ""));
        }

        private static string FinalKey(FileRecord record)
        {
            switch (record.Kind)
            {
                case FileKinds.Image: return ImageKey(record.Guid);
                case FileKinds.Saber: return SaberKey(record.Guid, record.FileName);
                default: return record.StorageKey.Replace('\\', '/');
            }
        }

        // The uploaded file stays on disk for a while as a backup, out of the way of the file server
        private static void MoveToMigrated(string localKey)
        {
            var root = Path.GetFullPath(LocalRoot);
            var source = Path.GetFullPath(Path.Combine(root, localKey));
            var target = Path.GetFullPath(Path.Combine(root, MigratedFolderName, localKey));
            if (!source.StartsWith(root + Path.DirectorySeparatorChar) || !target.StartsWith(root + Path.DirectorySeparatorChar)) return;
            if (!File.Exists(source)) return;

            Directory.CreateDirectory(Path.GetDirectoryName(target));
            if (File.Exists(target)) File.Delete(target);
            File.Move(source, target);
        }
    }
}
