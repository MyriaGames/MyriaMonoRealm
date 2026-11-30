using Microsoft.EntityFrameworkCore;
using Myria.Server.MonoRealm.Models;

namespace Myria.Server.MonoRealm.Data;

/// <summary>The realm's own SQLite database: Mono characters plus the security tables.</summary>
public class MonoRealmDbContext(DbContextOptions<MonoRealmDbContext> options) : DbContext(options)
{
    public DbSet<MonoCharacter> Characters => Set<MonoCharacter>();
    public DbSet<AccountBan> AccountBans => Set<AccountBan>();
    public DbSet<SessionRevocation> SessionRevocations => Set<SessionRevocation>();
    public DbSet<MonoGuild> Guilds => Set<MonoGuild>();
    public DbSet<MonoGuildMember> GuildMembers => Set<MonoGuildMember>();
    public DbSet<MonoGuildInvite> GuildInvites => Set<MonoGuildInvite>();
    public DbSet<MonoGuildApplication> GuildApplications => Set<MonoGuildApplication>();
    public DbSet<MonoGuildHall> GuildHalls => Set<MonoGuildHall>();
    public DbSet<MonoGuildHallRoom> GuildHallRooms => Set<MonoGuildHallRoom>();
    public DbSet<MonoFriendship> Friendships => Set<MonoFriendship>();
    public DbSet<MonoBlock> Blocks => Set<MonoBlock>();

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
            // NOCASE folds ASCII only: the key also makes "Émile" and "emile" one name.
            e.Property(c => c.NameKey).HasMaxLength(120);
            e.HasIndex(c => c.NameKey).IsUnique();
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

        // Guilds (MP7): deleting a guild or a character takes its memberships and invites with it.
        modelBuilder.Entity<MonoGuild>(e =>
        {
            e.Property(g => g.Name).HasMaxLength(30).UseCollation("NOCASE");
            e.HasIndex(g => g.Name).IsUnique();
            e.Property(g => g.NameKey).HasMaxLength(80);
            e.HasIndex(g => g.NameKey).IsUnique();
            e.Property(g => g.Tag).HasMaxLength(5).UseCollation("NOCASE");
            e.HasIndex(g => g.Tag).IsUnique();
        });
        modelBuilder.Entity<MonoGuildMember>(e =>
        {
            e.HasKey(m => m.CharacterId);
            e.HasOne(m => m.Character).WithOne().HasForeignKey<MonoGuildMember>(m => m.CharacterId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(m => m.Guild).WithMany(g => g.Members).HasForeignKey(m => m.GuildId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(m => m.GuildId);
        });
        modelBuilder.Entity<MonoGuildInvite>(e =>
        {
            e.HasOne(i => i.Guild).WithMany(g => g.Invites).HasForeignKey(i => i.GuildId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(i => i.Invitee).WithMany().HasForeignKey(i => i.InviteeCharacterId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(i => new { i.GuildId, i.InviteeCharacterId }).IsUnique();
            e.Property(i => i.InviterName).HasMaxLength(50);
        });
        // Friends and blocks (MP8): they go with either character.
        modelBuilder.Entity<MonoFriendship>(e =>
        {
            e.HasOne(f => f.Requester).WithMany().HasForeignKey(f => f.RequesterId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(f => f.Addressee).WithMany().HasForeignKey(f => f.AddresseeId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(f => new { f.RequesterId, f.AddresseeId }).IsUnique();
            e.HasIndex(f => f.AddresseeId);
        });
        modelBuilder.Entity<MonoBlock>(e =>
        {
            e.HasKey(b => new { b.BlockerId, b.BlockedId });
            e.HasOne(b => b.Blocker).WithMany().HasForeignKey(b => b.BlockerId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(b => b.Blocked).WithMany().HasForeignKey(b => b.BlockedId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(b => b.BlockedId);
        });
        modelBuilder.Entity<MonoGuildHall>(e =>
        {
            e.HasKey(h => h.GuildId);
            e.HasOne(h => h.Guild).WithOne(g => g.Hall).HasForeignKey<MonoGuildHall>(h => h.GuildId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(h => h.Plot).IsUnique();
        });
        modelBuilder.Entity<MonoGuildHallRoom>(e =>
        {
            e.HasKey(r => new { r.GuildId, r.Room });
            e.HasOne(r => r.Hall).WithMany(h => h.Rooms).HasForeignKey(r => r.GuildId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<MonoGuildApplication>(e =>
        {
            e.HasOne(a => a.Guild).WithMany(g => g.Applications).HasForeignKey(a => a.GuildId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(a => a.Applicant).WithMany().HasForeignKey(a => a.ApplicantCharacterId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(a => new { a.GuildId, a.ApplicantCharacterId }).IsUnique();
            e.Property(a => a.Message).HasMaxLength(Services.GuildStoreLimits.MessageLength);
        });

        modelBuilder.Entity<SessionRevocation>(e =>
        {
            e.HasKey(r => r.Username);
            e.Property(r => r.Username).HasMaxLength(50).UseCollation("NOCASE");
        });
    }
}
