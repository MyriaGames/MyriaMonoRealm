using Myria.Mono.Lib.Net;

namespace Myria.Server.MonoRealm.Models;

/// <summary>A guild on the Mono realm (MP7). Name and tag are unique (case-insensitive).</summary>
public class MonoGuild
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    /// <summary><see cref="Services.NameKey"/> of <see cref="Name"/>, unique (accents and case ignored).</summary>
    public string? NameKey { get; set; }
    /// <summary>1–5 letters or digits, upper case; shown before members' names.</summary>
    public string Tag { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    /// <summary>Whether players may apply (the classic ApplicationMode: false is invite only).</summary>
    public bool ApplicationsOpen { get; set; } = true;
    /// <summary>Bronze in the guild's treasury (rookies' purchase commissions so far).</summary>
    public long Treasury { get; set; }

    public List<MonoGuildMember> Members { get; set; } = new();
    public List<MonoGuildInvite> Invites { get; set; } = new();
    public List<MonoGuildApplication> Applications { get; set; } = new();
    /// <summary>The guild's house or base (slice 3), or null.</summary>
    public MonoGuildHall? Hall { get; set; }
}

/// <summary>A guild's house or base (MP7 slice 3): one interior plot of world.json (unique), and its
/// door in the world. Goes with the guild.</summary>
public class MonoGuildHall
{
    public int GuildId { get; set; }
    public MonoGuild Guild { get; set; } = null!;
    public GuildPropertyType Type { get; set; }
    /// <summary>The interior plot (Mono.Lib <c>GuildPlots</c>), unique across guilds.</summary>
    public int Plot { get; set; }
    public float DoorX { get; set; }
    public float DoorZ { get; set; }
    /// <summary>The room the door stands in (for showing where it is), or null.</summary>
    public int? DoorRoomId { get; set; }
    public DateTime AcquiredAt { get; set; } = DateTime.UtcNow;
    public List<MonoGuildHallRoom> Rooms { get; set; } = new();
}

/// <summary>A built room of a guild's house or base, and the lowest rank that may enter it.</summary>
public class MonoGuildHallRoom
{
    public int GuildId { get; set; }
    public MonoGuildHall Hall { get; set; } = null!;
    public GuildRoomType Room { get; set; }
    public GuildRank MinRank { get; set; }
}

/// <summary>A character's membership; one guild per character (the key is the character).</summary>
public class MonoGuildMember
{
    public int CharacterId { get; set; }
    public MonoCharacter Character { get; set; } = null!;
    public int GuildId { get; set; }
    public MonoGuild Guild { get; set; } = null!;
    public GuildRank Rank { get; set; } = GuildRank.Member;
    public DateTime JoinedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>An invite to a guild, waiting for the invitee (who may be offline) for 7 days.</summary>
public class MonoGuildInvite
{
    public int Id { get; set; }
    public int GuildId { get; set; }
    public MonoGuild Guild { get; set; } = null!;
    public int InviteeCharacterId { get; set; }
    public MonoCharacter Invitee { get; set; } = null!;
    public string InviterName { get; set; } = string.Empty;
    public DateTime ExpiresAt { get; set; }
    /// <summary>Joins as a rookie rather than a member.</summary>
    public bool AsRookie { get; set; }
}

/// <summary>A character asking to join a guild, waiting for an officer.</summary>
public class MonoGuildApplication
{
    public int Id { get; set; }
    public int GuildId { get; set; }
    public MonoGuild Guild { get; set; } = null!;
    public int ApplicantCharacterId { get; set; }
    public MonoCharacter Applicant { get; set; } = null!;
    public string? Message { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
