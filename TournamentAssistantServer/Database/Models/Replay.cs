using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace TournamentAssistantServer.Database.Models
{
    // The metadata of a stored replay. The .tarf file itself lives in object storage (S3, or local disk without
    // a bucket), tracked by the FileService/FileStore; only the details that lists and lookups need are kept here.
    [Table("Replays")]
    public class Replay
    {
        [Column("ID")]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        [Key]
        public ulong ID { get; set; }

        [Column("Guid")]
        public string Guid { get; set; }

        [Column("TournamentId")]
        public string TournamentId { get; set; }

        [Column("MatchId")]
        public string MatchId { get; set; }

        [Column("FileName")]
        public string FileName { get; set; }

        [Column("PlatformId")]
        public string PlatformId { get; set; }

        [Column("PlayerName")]
        public string PlayerName { get; set; }

        [Column("MapHash")]
        public string MapHash { get; set; }

        [Column("Characteristic")]
        public string Characteristic { get; set; }

        [Column("Difficulty")]
        public int Difficulty { get; set; }

        [Column("RecordedAt")]
        public long RecordedAt { get; set; }

        [Column("SubmittedAt")]
        public long SubmittedAt { get; set; }

        [Column("ExpiresAt")]
        public long ExpiresAt { get; set; }

        [Column("Size")]
        public long Size { get; set; }

        // The object-storage key of the .tarf file (e.g. replays/{tournamentId}/{guid}.tarf)
        [Column("StorageKey")]
        public string StorageKey { get; set; }
    }
}
