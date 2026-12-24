using Microsoft.EntityFrameworkCore;
using ReplayDatabaseModel = TournamentAssistantServer.Database.Models.Replay;

namespace TournamentAssistantServer.Database.Contexts
{
    // Replay metadata, kept in SQLite just like tournaments and users. The replay files themselves are in
    // object storage (S3, or local disk without a bucket). No Postgres is involved.
    public class ReplayDatabaseContext : DatabaseContext
    {
        public ReplayDatabaseContext() : base("files/ReplayDatabase.db") { }

        public DbSet<ReplayDatabaseModel> Replays { get; set; }
    }
}
