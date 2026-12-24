using Microsoft.Data.Sqlite;
using System.Collections.Generic;
using System.Linq;
using TournamentAssistantServer.FileStorage;

namespace TournamentAssistantServer.Downloads
{
    public class Download
    {
        public FileRecord File { get; set; }
        public string Category { get; set; }
        public string Name { get; set; }
        public string Version { get; set; }
        public bool Latest { get; set; }
    }

    // Every version of every download. They live in the file database, next to the files themselves
    public class DownloadStore
    {
        private static readonly string Select =
            $"SELECT {string.Join(", ", FileStore.Columns.Split(", ").Select(column => "f." + column))}, d.category, d.name, d.version, d.latest " +
            "FROM downloads d JOIN files f ON f.guid = d.guid";

        private readonly FileStore _files;

        public DownloadStore(FileStore files)
        {
            _files = files;
        }

        // Newest first within each download
        public List<Download> All()
        {
            using var connection = _files.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"{Select} ORDER BY d.category, d.name, f.created_at DESC";
            return ReadAll(command);
        }

        public List<Download> Versions(string category, string name)
        {
            using var connection = _files.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"{Select} WHERE d.category = $category AND d.name = $name ORDER BY f.created_at DESC";
            command.Parameters.AddWithValue("$category", category);
            command.Parameters.AddWithValue("$name", name);
            return ReadAll(command);
        }

        public Download Latest(string category, string name) =>
            Versions(category, name).FirstOrDefault(download => download.Latest);

        public Download Get(string guid)
        {
            using var connection = _files.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"{Select} WHERE d.guid = $guid";
            command.Parameters.AddWithValue("$guid", guid);
            return ReadAll(command).FirstOrDefault();
        }

        // Adds a new latest version. The one it replaces stays, as history
        public void Add(Download download)
        {
            using var connection = _files.Open();
            using var transaction = connection.BeginTransaction();

            using (var replace = connection.CreateCommand())
            {
                replace.Transaction = transaction;
                replace.CommandText = "UPDATE downloads SET latest = 0 WHERE category = $category AND name = $name";
                replace.Parameters.AddWithValue("$category", download.Category);
                replace.Parameters.AddWithValue("$name", download.Name);
                replace.ExecuteNonQuery();
            }

            using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = "INSERT INTO downloads (guid, category, name, version, latest) VALUES ($guid, $category, $name, $version, 1)";
                insert.Parameters.AddWithValue("$guid", download.File.Guid);
                insert.Parameters.AddWithValue("$category", download.Category);
                insert.Parameters.AddWithValue("$name", download.Name);
                insert.Parameters.AddWithValue("$version", download.Version ?? "");
                insert.ExecuteNonQuery();
            }

            transaction.Commit();
            download.Latest = true;
        }

        private static List<Download> ReadAll(SqliteCommand command)
        {
            var downloads = new List<Download>();
            using var reader = command.ExecuteReader();

            while (reader.Read())
            {
                downloads.Add(new Download
                {
                    File = FileStore.Read(reader),
                    Category = reader.GetString(10),
                    Name = reader.GetString(11),
                    Version = reader.GetString(12),
                    Latest = reader.GetInt64(13) == 1,
                });
            }

            return downloads;
        }
    }
}
