using Microsoft.EntityFrameworkCore;
using Myria.Server.MonoRealm.Models;

namespace Myria.Server.MonoRealm.Data;

/// <summary>The realm's own SQLite database: Mono characters plus the security tables.</summary>
public class MonoRealmDbContext(DbContextOptions<MonoRealmDbContext> options) : DbContext(options)
{
    public DbSet<MonoCharacter> Characters => Set<MonoCharacter>();
    public DbSet<AccountBan> AccountBans => Set<AccountBan>();
    public DbSet<SessionRevocation> SessionRevocations => Set<SessionRevocation>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<MonoCharacter>(e =>
        {
            // Binary collation, like the classic realm and Auth's own unique username index.
            e.Property(c => c.UserId).HasMaxLength(50);
            e.HasIndex(c => c.UserId);
            // Globally unique and case-insensitive: once players can whisper, trade or invite by
            // name, one account must not register a name that collides with another's.
            e.Property(c => c.Name).HasMaxLength(50).UseCollation("NOCASE");
            e.HasIndex(c => c.Name).IsUnique();
            e.Property(c => c.Race).HasMaxLength(50);
            e.Property(c => c.Class).HasMaxLength(50);
            e.Property(c => c.BanReason).HasMaxLength(500);
        });

        // Binary on purpose: banning "Alice" must not ban "alice".
        modelBuilder.Entity<AccountBan>(e =>
        {
            e.Property(b => b.Username).HasMaxLength(50);
            e.HasIndex(b => b.Username).IsUnique();
            e.Property(b => b.Reason).HasMaxLength(500);
        });

        modelBuilder.Entity<SessionRevocation>(e =>
        {
            e.HasKey(r => r.Username);
            e.Property(r => r.Username).HasMaxLength(50).UseCollation("NOCASE");
        });
    }
}
