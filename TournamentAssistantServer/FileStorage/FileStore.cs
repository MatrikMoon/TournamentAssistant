using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace TournamentAssistantServer.FileStorage
{
    public static class FileKinds
    {
        public const string Image = "image";
        public const string Saber = "saber";
        public const string Replay = "replay";
        public const string Download = "download";
    }

    public static class StorageNames
    {
        public const string S3 = "s3";
        public const string Local = "local";
    }

    public class FileRecord
    {
        public string Guid { get; set; }
        public string Kind { get; set; }
        // Which storage holds the contents, StorageNames.S3 or StorageNames.Local
        public string Storage { get; set; }
        public string StorageKey { get; set; }
        public string FileName { get; set; }
        public string ContentType { get; set; }
        public long Size { get; set; }
        // Lowercase hex, empty for files registered before their contents were read
        public string Sha256 { get; set; }
        public string UploadedBy { get; set; }
        public long CreatedAt { get; set; }
    }

    // The database of every file the server keeps: images, custom sabers, replays and downloads. Only the details live here, the contents are in object storage
    public class FileStore
    {
        internal const string Columns = "guid, kind, storage, storage_key, file_name, content_type, size, sha256, uploaded_by, created_at";

        // Applied in order, each one exactly once. New changes go at the end
        private static readonly string[] Migrations =
        {
            @"CREATE TABLE files (
                guid TEXT NOT NULL PRIMARY KEY,
                kind TEXT NOT NULL,
                storage TEXT NOT NULL,
                storage_key TEXT NOT NULL,
                file_name TEXT NOT NULL,
                content_type TEXT NOT NULL,
                size INTEGER NOT NULL,
                sha256 TEXT NOT NULL,
                uploaded_by TEXT NOT NULL,
                created_at INTEGER NOT NULL
            );
            CREATE INDEX files_kind_sha256 ON files (kind, sha256);
            CREATE INDEX files_storage ON files (storage);",

            // Every version of every download, the file itself is the files row with the same guid
            @"CREATE TABLE downloads (
                guid TEXT NOT NULL PRIMARY KEY,
                category TEXT NOT NULL,
                name TEXT NOT NULL,
                version TEXT NOT NULL,
                latest INTEGER NOT NULL
            );
            CREATE INDEX downloads_name ON downloads (category, name);",
        };

        private readonly string _connectionString;
        private readonly object _migrationLock = new object();
        private bool _migrated;

        public FileStore(string location)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(location)));
            _connectionString = new SqliteConnectionStringBuilder { DataSource = location }.ConnectionString;
            using var connection = Open();
        }

        public FileRecord Get(string guid)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT {Columns} FROM files WHERE guid = $guid";
            command.Parameters.AddWithValue("$guid", guid);
            using var reader = command.ExecuteReader();
            return reader.Read() ? Read(reader) : null;
        }

        public List<FileRecord> GetByStorage(string storage)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT {Columns} FROM files WHERE storage = $storage ORDER BY created_at";
            command.Parameters.AddWithValue("$storage", storage);
            return ReadAll(command);
        }

        public HashSet<string> GetGuids(string kind)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT guid FROM files WHERE kind = $kind";
            command.Parameters.AddWithValue("$kind", kind);
            var guids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var reader = command.ExecuteReader();
            while (reader.Read()) guids.Add(reader.GetString(0));
            return guids;
        }

        // Adds the file, or replaces the record of a file with the same guid
        public void Upsert(FileRecord record)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = $@"INSERT INTO files ({Columns}) VALUES ($guid, $kind, $storage, $storage_key, $file_name, $content_type, $size, $sha256, $uploaded_by, $created_at)
                ON CONFLICT (guid) DO UPDATE SET kind = excluded.kind, storage = excluded.storage, storage_key = excluded.storage_key, file_name = excluded.file_name,
                content_type = excluded.content_type, size = excluded.size, sha256 = excluded.sha256, uploaded_by = excluded.uploaded_by, created_at = excluded.created_at";
            command.Parameters.AddWithValue("$guid", record.Guid);
            command.Parameters.AddWithValue("$kind", record.Kind);
            command.Parameters.AddWithValue("$storage", record.Storage);
            command.Parameters.AddWithValue("$storage_key", record.StorageKey);
            command.Parameters.AddWithValue("$file_name", record.FileName ?? "");
            command.Parameters.AddWithValue("$content_type", record.ContentType ?? "application/octet-stream");
            command.Parameters.AddWithValue("$size", record.Size);
            command.Parameters.AddWithValue("$sha256", record.Sha256 ?? "");
            command.Parameters.AddWithValue("$uploaded_by", record.UploadedBy ?? "");
            command.Parameters.AddWithValue("$created_at", record.CreatedAt);
            command.ExecuteNonQuery();
        }

        public bool Delete(string guid)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM files WHERE guid = $guid";
            command.Parameters.AddWithValue("$guid", guid);
            return command.ExecuteNonQuery() > 0;
        }

        internal static List<FileRecord> ReadAll(SqliteCommand command)
        {
            var records = new List<FileRecord>();
            using var reader = command.ExecuteReader();
            while (reader.Read()) records.Add(Read(reader));
            return records;
        }

        internal static FileRecord Read(SqliteDataReader reader) => new FileRecord
        {
            Guid = reader.GetString(0),
            Kind = reader.GetString(1),
            Storage = reader.GetString(2),
            StorageKey = reader.GetString(3),
            FileName = reader.GetString(4),
            ContentType = reader.GetString(5),
            Size = reader.GetInt64(6),
            Sha256 = reader.GetString(7),
            UploadedBy = reader.GetString(8),
            CreatedAt = reader.GetInt64(9),
        };

        internal SqliteConnection Open()
        {
            var connection = new SqliteConnection(_connectionString);
            connection.Open();

            // Other connections may be writing, wait for them instead of failing straight away
            using (var timeout = connection.CreateCommand())
            {
                timeout.CommandText = "PRAGMA busy_timeout = 5000";
                timeout.ExecuteNonQuery();
            }

            Migrate(connection);
            return connection;
        }

        private void Migrate(SqliteConnection connection)
        {
            if (_migrated) return;

            lock (_migrationLock)
            {
                if (_migrated) return;

                using var transaction = connection.BeginTransaction();
                using (var create = connection.CreateCommand())
                {
                    create.Transaction = transaction;
                    create.CommandText = "CREATE TABLE IF NOT EXISTS file_migrations (version INTEGER PRIMARY KEY)";
                    create.ExecuteNonQuery();
                }

                long appliedVersion;
                using (var version = connection.CreateCommand())
                {
                    version.Transaction = transaction;
                    version.CommandText = "SELECT COALESCE(MAX(version), 0) FROM file_migrations";
                    appliedVersion = (long)version.ExecuteScalar();
                }

                for (var version = appliedVersion + 1; version <= Migrations.Length; version++)
                {
                    using (var migration = connection.CreateCommand())
                    {
                        migration.Transaction = transaction;
                        migration.CommandText = Migrations[version - 1];
                        migration.ExecuteNonQuery();
                    }
                    using (var record = connection.CreateCommand())
                    {
                        record.Transaction = transaction;
                        record.CommandText = "INSERT INTO file_migrations (version) VALUES ($version)";
                        record.Parameters.AddWithValue("$version", version);
                        record.ExecuteNonQuery();
                    }
                }

                transaction.Commit();
                _migrated = true;
            }
        }
    }
}
