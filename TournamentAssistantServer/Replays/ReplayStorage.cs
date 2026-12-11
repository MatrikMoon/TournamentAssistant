using Npgsql;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using TournamentAssistantServer.Database;
using TournamentAssistantServer.FileStorage;
using TournamentAssistantShared;
using TournamentAssistantShared.Models;
using ReplayDatabaseModel = TournamentAssistantServer.Database.Models.Replay;

namespace TournamentAssistantServer.Replays
{
    // Keeps the metadata of submitted replays in a SQLite database (files/ReplayDatabase.db), just like tournaments
    // and users. The replays themselves live in object storage (the S3 bucket, or local disk without one), tracked
    // by the FileService. No Postgres is involved; a one-time import from an old Postgres replay database is
    // available through the --migrate-replays maintenance mode.
    public class ReplayStorage
    {
        private readonly DatabaseService _database;
        private readonly FileService _files;

        // Storage is always available now: the SQLite database is created on start, and files fall back to local disk
        public bool IsConfigured => true;

        public ReplayStorage(DatabaseService database, FileService files)
        {
            _database = database;
            _files = files;
        }

        public static TimeSpan RetentionPeriod(ReplayRetention retention)
        {
            switch (retention)
            {
                case ReplayRetention.NinetyDays: return TimeSpan.FromDays(90);
                case ReplayRetention.OneYear: return TimeSpan.FromDays(365);
                case ReplayRetention.ThreeYears: return TimeSpan.FromDays(3 * 365);
                default: return TimeSpan.FromDays(30);
            }
        }

        // Fills in the replay's guid, returns false when it couldn't be stored
        public async Task<bool> Store(ReplayRecording replay, byte[] data)
        {
            if (_files == null) return false;

            try
            {
                replay.Guid = Guid.NewGuid().ToString();

                // The file always goes to object storage (S3, or local disk without a bucket)
                var key = FileService.ReplayKey(replay.TournamentId, replay.Guid);
                var record = await _files.Save(FileKinds.Replay, replay.Guid, key, replay.FileName, "application/octet-stream", data, replay.PlatformId);

                try
                {
                    using var db = _database.NewReplayDatabaseContext();
                    db.Replays.Add(ToModel(replay, record.StorageKey));
                    db.SaveChanges();
                }
                catch
                {
                    // Don't leave the uploaded replay behind without anything pointing at it
                    await DeleteFile(replay.Guid);
                    throw;
                }
                return true;
            }
            catch (Exception e)
            {
                Logger.Error($"Could not store replay for tournament {replay.TournamentId}: {e.Message}");
                return false;
            }
        }

        // The newest replays come first. Available is always true; it is kept for callers that still check it
        public async Task<(List<ReplayRecording> Replays, int TotalCount, bool Available)> List(string tournamentId, int page, int pageSize)
        {
            return await Task.Run(() =>
            {
                try
                {
                    using var db = _database.NewReplayDatabaseContext();
                    var query = db.Replays.AsQueryable().Where(x => x.TournamentId == tournamentId);
                    var totalCount = query.Count();
                    var replays = query
                        .OrderByDescending(x => x.SubmittedAt)
                        .Skip(page * pageSize)
                        .Take(pageSize)
                        .ToList()
                        .Select(ToRecording)
                        .ToList();
                    return (replays, totalCount, true);
                }
                catch (Exception e)
                {
                    Logger.Warning($"Could not list replays for tournament {tournamentId}: {e.Message}");
                    return (new List<ReplayRecording>(), 0, false);
                }
            });
        }

        // Returns null when the replay doesn't exist or its file is gone
        public async Task<(ReplayRecording Replay, byte[] Data)?> Get(string tournamentId, string replayGuid)
        {
            if (!Guid.TryParse(replayGuid, out _)) return null;

            ReplayDatabaseModel model;
            using (var db = _database.NewReplayDatabaseContext())
            {
                model = db.Replays.FirstOrDefault(x => x.TournamentId == tournamentId && x.Guid == replayGuid);
            }
            if (model == null) return null;

            var stored = _files == null ? null : await _files.Open(model.Guid, FileKinds.Replay);
            if (stored == null)
            {
                Logger.Warning($"Replay {model.Guid} has no file in storage");
                return null;
            }

            using var contents = stored.Value.Contents;
            using var memory = new MemoryStream();
            await contents.CopyToAsync(memory);
            return (ToRecording(model), memory.ToArray());
        }

        public async Task<bool> Delete(string tournamentId, string replayGuid)
        {
            if (!Guid.TryParse(replayGuid, out _)) return false;

            try
            {
                string guid = null;
                using (var db = _database.NewReplayDatabaseContext())
                {
                    var model = db.Replays.FirstOrDefault(x => x.TournamentId == tournamentId && x.Guid == replayGuid);
                    if (model == null) return false;
                    guid = model.Guid;
                    db.Replays.Remove(model);
                    db.SaveChanges();
                }
                await DeleteFile(guid);
                return true;
            }
            catch (Exception e)
            {
                Logger.Warning($"Could not delete replay {replayGuid}: {e.Message}");
                return false;
            }
        }

        public async Task<int> DeleteExpired(long now)
        {
            return await DeleteWhere(x => x.ExpiresAt > 0 && x.ExpiresAt <= now);
        }

        // Removes the replays of tournaments that no longer exist
        public async Task<int> DeleteOrphans(IEnumerable<string> existingTournamentIds)
        {
            var keep = new HashSet<string>(existingTournamentIds);
            return await DeleteWhere(x => !keep.Contains(x.TournamentId));
        }

        private async Task<int> DeleteWhere(Func<ReplayDatabaseModel, bool> predicate)
        {
            List<ReplayDatabaseModel> doomed;
            try
            {
                using var db = _database.NewReplayDatabaseContext();
                doomed = db.Replays.AsEnumerable().Where(predicate).ToList();
                if (doomed.Count == 0) return 0;
                db.Replays.RemoveRange(doomed);
                db.SaveChanges();
            }
            catch (Exception e)
            {
                Logger.Warning($"Could not delete replays: {e.Message}");
                return 0;
            }

            foreach (var model in doomed)
            {
                await DeleteFile(model.Guid);
            }
            return doomed.Count;
        }

        private async Task DeleteFile(string guid)
        {
            if (_files == null) return;
            try
            {
                await _files.Delete(guid);
            }
            catch (Exception e)
            {
                // The metadata row is gone either way. A file left behind only costs space
                Logger.Warning($"Could not delete the stored file of replay {guid}: {e.Message}");
            }
        }

        // One-time import of an old Postgres replay database (ta_replays) into the SQLite metadata database and the
        // bucket. Rows already in SQLite are skipped, so it is safe to run more than once. Invoked by --migrate-replays.
        public async Task ImportFromPostgres(string postgresUrl)
        {
            if (string.IsNullOrWhiteSpace(postgresUrl)) throw new ArgumentException("A Postgres URL is required");
            if (_files == null) throw new InvalidOperationException("File storage is not configured");

            var connectionString = ToConnectionString(postgresUrl);
            var imported = 0;
            var skipped = 0;

            using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();

                var rows = new List<(ReplayRecording Replay, byte[] Data, string StorageKey)>();
                using (var command = new NpgsqlCommand(
                    "SELECT guid, tournament_id, match_id, file_name, platform_id, player_name, map_hash, characteristic, difficulty, recorded_at, submitted_at, expires_at, size, data, storage_key FROM ta_replays",
                    connection))
                using (var reader = await command.ExecuteReaderAsync())
                {
                    while (await reader.ReadAsync())
                    {
                        var replay = new ReplayRecording
                        {
                            Guid = reader.GetGuid(0).ToString(),
                            TournamentId = reader.GetString(1),
                            MatchId = reader.GetString(2),
                            FileName = reader.GetString(3),
                            PlatformId = reader.GetString(4),
                            PlayerName = reader.GetString(5),
                            MapHash = reader.GetString(6),
                            Characteristic = reader.GetString(7),
                            Difficulty = reader.GetInt32(8),
                            RecordedAt = reader.GetInt64(9),
                            SubmittedAt = reader.GetInt64(10),
                            ExpiresAt = reader.GetInt64(11),
                            Size = reader.GetInt64(12),
                        };
                        var data = reader["data"] as byte[];
                        var storageKey = reader["storage_key"] as string;
                        rows.Add((replay, data, storageKey));
                    }
                }

                Logger.Info($"Found {rows.Count} replays in the Postgres database");

                foreach (var (replay, data, storageKey) in rows)
                {
                    using (var db = _database.NewReplayDatabaseContext())
                    {
                        if (db.Replays.Any(x => x.Guid == replay.Guid)) { skipped++; continue; }
                    }

                    string key = storageKey;
                    if (key != null)
                    {
                        // Already in the bucket (and in the file database) from the old server; keep the key
                    }
                    else if (data != null)
                    {
                        // Still a blob in Postgres; upload it now
                        key = FileService.ReplayKey(replay.TournamentId, replay.Guid);
                        var record = await _files.Save(FileKinds.Replay, replay.Guid, key, replay.FileName, "application/octet-stream", data, replay.PlatformId);
                        key = record.StorageKey;
                    }
                    else
                    {
                        Logger.Warning($"Replay {replay.Guid} has neither a stored file nor data in Postgres, skipping");
                        skipped++;
                        continue;
                    }

                    using (var db = _database.NewReplayDatabaseContext())
                    {
                        db.Replays.Add(ToModel(replay, key));
                        db.SaveChanges();
                    }
                    imported++;
                }
            }

            Logger.Success($"Imported {imported} replays from Postgres ({skipped} skipped)");
        }

        private static ReplayDatabaseModel ToModel(ReplayRecording replay, string storageKey)
        {
            return new ReplayDatabaseModel
            {
                Guid = replay.Guid,
                TournamentId = replay.TournamentId,
                MatchId = replay.MatchId ?? "",
                FileName = replay.FileName ?? "",
                PlatformId = replay.PlatformId ?? "",
                PlayerName = replay.PlayerName ?? "",
                MapHash = replay.MapHash ?? "",
                Characteristic = replay.Characteristic ?? "",
                Difficulty = replay.Difficulty,
                RecordedAt = replay.RecordedAt,
                SubmittedAt = replay.SubmittedAt,
                ExpiresAt = replay.ExpiresAt,
                Size = replay.Size,
                StorageKey = storageKey,
            };
        }

        private static ReplayRecording ToRecording(ReplayDatabaseModel model)
        {
            return new ReplayRecording
            {
                Guid = model.Guid,
                TournamentId = model.TournamentId,
                MatchId = model.MatchId,
                FileName = model.FileName,
                PlatformId = model.PlatformId,
                PlayerName = model.PlayerName,
                MapHash = model.MapHash,
                Characteristic = model.Characteristic,
                Difficulty = model.Difficulty,
                RecordedAt = model.RecordedAt,
                SubmittedAt = model.SubmittedAt,
                ExpiresAt = model.ExpiresAt,
                Size = model.Size,
            };
        }

        // Accepts both postgres://user:password@host:port/database?sslmode=require URLs and regular Npgsql connection strings
        private static string ToConnectionString(string databaseUrl)
        {
            var builder = new NpgsqlConnectionStringBuilder();
            if (databaseUrl.StartsWith("postgres://") || databaseUrl.StartsWith("postgresql://"))
            {
                var uri = new Uri(databaseUrl);
                var userInfo = uri.UserInfo.Split(new[] { ':' }, 2);
                builder.Host = uri.Host;
                builder.Port = uri.Port > 0 ? uri.Port : 5432;
                builder.Database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
                builder.Username = Uri.UnescapeDataString(userInfo[0]);
                if (userInfo.Length > 1) builder.Password = Uri.UnescapeDataString(userInfo[1]);

                foreach (var parameter in uri.Query.TrimStart('?').Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var keyValue = parameter.Split(new[] { '=' }, 2);
                    builder[Uri.UnescapeDataString(keyValue[0])] = keyValue.Length > 1 ? Uri.UnescapeDataString(keyValue[1]) : "";
                }
            }
            else
            {
                builder.ConnectionString = databaseUrl;
            }
            return builder.ConnectionString;
        }
    }
}
