using Myria.Mono.Lib.Net;

namespace Myria.Server.MonoRealm.Models;

/// <summary>A guild on the Mono realm (MP7). Name and tag are unique (case-insensitive).</summary>
public class MonoGuild
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    /// <summary>1–5 letters or digits, upper case; shown before members' names.</summary>
    public string Tag { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public List<MonoGuildMember> Members { get; set; } = new();
    public List<MonoGuildInvite> Invites { get; set; } = new();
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
}
