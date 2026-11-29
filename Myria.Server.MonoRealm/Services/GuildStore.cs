using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Myria.Mono.Lib.Net;
using Myria.Server.MonoRealm.Data;
using Myria.Server.MonoRealm.Models;

namespace Myria.Server.MonoRealm.Services;

/// <summary>What a guild change did: the refusal (<see cref="Error"/>), or the guild it touched, the
/// other character involved and, for rank changes, the new rank. <see cref="Former"/>: characters
/// that were in the guild before (a disband, so they can be told).</summary>
public sealed record GuildResult(string? Error = null, int GuildId = 0, string GuildName = "", string Tag = "",
                                 int? TargetId = null, string? TargetName = null, GuildRank? Rank = null,
                                 IReadOnlyList<int>? Former = null)
{
    public static GuildResult Refused(string reason) => new(reason);
}

/// <summary>A character's guild, as the world keeps it per session.</summary>
public sealed record GuildMembership(int GuildId, string Name, string Tag, GuildRank Rank);

/// <summary>
/// Guilds on the Mono realm (MP7), the classic realm's rules (Server.ClassicRealm GuildService):
/// creating is free; officers invite (invites wait 7 days, also for offline characters) and kick
/// lower ranks; officers promote members to elite, the leader promotes up to officer and demotes;
/// the leader hands over the lead (dropping to officer) or disbands, and can't just leave. At most
/// <see cref="MaxMembers"/>. Rookies, applications, the treasury, the deposit and guild houses are
/// later slices.
/// </summary>
public partial class GuildStore(MonoRealmDbContext db)
{
    public const int MaxMembers = 50;
    public static readonly TimeSpan InviteLifetime = TimeSpan.FromDays(7);

    [GeneratedRegex(@"^[\p{L}\p{N}][\p{L}\p{N} '\-]{1,28}[\p{L}\p{N}]$")]
    private static partial Regex NamePattern();
    [GeneratedRegex(@"^[A-Za-z0-9]{1,5}$")]
    private static partial Regex TagPattern();

    /// <summary>3–30 letters, digits, spaces, apostrophes or dashes, starting and ending with a
    /// letter or digit, no double spaces.</summary>
    public static bool ValidName(string? name) => name is not null && NamePattern().IsMatch(name) && !name.Contains("  ");

    public static bool ValidTag(string? tag) => tag is not null && TagPattern().IsMatch(tag);

    public async Task<GuildMembership?> MembershipAsync(int characterId)
        => await db.GuildMembers.AsNoTracking().Where(m => m.CharacterId == characterId)
            .Select(m => new GuildMembership(m.GuildId, m.Guild.Name, m.Guild.Tag, m.Rank)).FirstOrDefaultAsync();

    public async Task<GuildResult> CreateAsync(int characterId, string tag, string name)
    {
        name = (name ?? "").Trim();
        tag  = (tag ?? "").Trim().ToUpperInvariant();
        if (await db.GuildMembers.AnyAsync(m => m.CharacterId == characterId)) return GuildResult.Refused(GuildReasons.AlreadyInGuild);
        if (!ValidTag(tag))   return GuildResult.Refused(GuildReasons.InvalidTag);
        if (!ValidName(name)) return GuildResult.Refused(GuildReasons.InvalidName);
        if (await db.Guilds.AnyAsync(g => g.Name == name)) return GuildResult.Refused(GuildReasons.NameTaken);
        if (await db.Guilds.AnyAsync(g => g.Tag == tag))   return GuildResult.Refused(GuildReasons.TagTaken);

        var guild = new MonoGuild { Name = name, Tag = tag };
        guild.Members.Add(new MonoGuildMember { CharacterId = characterId, Rank = GuildRank.Leader });
        db.Guilds.Add(guild);
        // Accepting it means every other invite is moot.
        db.GuildInvites.RemoveRange(db.GuildInvites.Where(i => i.InviteeCharacterId == characterId));
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException) { return GuildResult.Refused(GuildReasons.NameTaken); }   // raced another create
        return new GuildResult(GuildId: guild.Id, GuildName: name, Tag: tag);
    }

    public async Task<GuildResult> InviteAsync(int inviterId, string inviterName, string inviteeName)
    {
        var me = await Member(inviterId);
        if (me is null) return GuildResult.Refused(GuildReasons.NotInGuild);
        if (me.Rank < GuildRank.Officer) return GuildResult.Refused(GuildReasons.InsufficientRank);
        var target = await Character(inviteeName);
        if (target is null) return GuildResult.Refused(GuildReasons.NoSuchCharacter);
        if (target.Id == inviterId) return GuildResult.Refused(GuildReasons.Self);
        if (await db.GuildMembers.AnyAsync(m => m.CharacterId == target.Id)) return GuildResult.Refused(GuildReasons.TargetInGuild);
        if (await db.GuildMembers.CountAsync(m => m.GuildId == me.GuildId) >= MaxMembers) return GuildResult.Refused(GuildReasons.GuildFull);

        var existing = await db.GuildInvites.FirstOrDefaultAsync(i => i.GuildId == me.GuildId && i.InviteeCharacterId == target.Id);
        if (existing is not null && existing.ExpiresAt > DateTime.UtcNow) return GuildResult.Refused(GuildReasons.AlreadyInvited);
        if (existing is not null) db.GuildInvites.Remove(existing);
        db.GuildInvites.Add(new MonoGuildInvite
        {
            GuildId = me.GuildId, InviteeCharacterId = target.Id, InviterName = inviterName,
            ExpiresAt = DateTime.UtcNow + InviteLifetime,
        });
        await db.SaveChangesAsync();
        return new GuildResult(GuildId: me.GuildId, GuildName: me.Guild.Name, Tag: me.Guild.Tag, TargetId: target.Id, TargetName: target.Name);
    }

    public async Task<GuildResult> AcceptAsync(int characterId, int inviteId)
    {
        var invite = await db.GuildInvites.Include(i => i.Guild).FirstOrDefaultAsync(i => i.Id == inviteId && i.InviteeCharacterId == characterId);
        if (invite is null) return GuildResult.Refused(GuildReasons.NoInvite);
        if (invite.ExpiresAt < DateTime.UtcNow)
        {
            db.GuildInvites.Remove(invite);
            await db.SaveChangesAsync();
            return GuildResult.Refused(GuildReasons.InviteExpired);
        }
        if (await db.GuildMembers.AnyAsync(m => m.CharacterId == characterId)) return GuildResult.Refused(GuildReasons.AlreadyInGuild);
        if (await db.GuildMembers.CountAsync(m => m.GuildId == invite.GuildId) >= MaxMembers) return GuildResult.Refused(GuildReasons.GuildFull);

        db.GuildMembers.Add(new MonoGuildMember { CharacterId = characterId, GuildId = invite.GuildId });
        db.GuildInvites.RemoveRange(db.GuildInvites.Where(i => i.InviteeCharacterId == characterId));
        await db.SaveChangesAsync();
        return new GuildResult(GuildId: invite.GuildId, GuildName: invite.Guild.Name, Tag: invite.Guild.Tag);
    }

    /// <summary>Declines an invite; the result names who sent it (to tell them).</summary>
    public async Task<GuildResult> DeclineAsync(int characterId, int inviteId)
    {
        var invite = await db.GuildInvites.Include(i => i.Guild).FirstOrDefaultAsync(i => i.Id == inviteId && i.InviteeCharacterId == characterId);
        if (invite is null) return GuildResult.Refused(GuildReasons.NoInvite);
        db.GuildInvites.Remove(invite);
        await db.SaveChangesAsync();
        return new GuildResult(GuildId: invite.GuildId, GuildName: invite.Guild.Name, Tag: invite.Guild.Tag, TargetName: invite.InviterName);
    }

    public async Task<GuildResult> LeaveAsync(int characterId)
    {
        var me = await Member(characterId);
        if (me is null) return GuildResult.Refused(GuildReasons.NotInGuild);
        if (me.Rank == GuildRank.Leader) return GuildResult.Refused(GuildReasons.LeaderMustTransfer);
        var result = Done(me);
        db.GuildMembers.Remove(me);
        await db.SaveChangesAsync();
        return result;
    }

    public async Task<GuildResult> KickAsync(int byId, string targetName)
    {
        var (me, target, error) = await Pair(byId, targetName);
        if (error is not null) return GuildResult.Refused(error);
        if (me!.Rank < GuildRank.Officer) return GuildResult.Refused(GuildReasons.InsufficientRank);
        if (target!.Rank >= me.Rank) return GuildResult.Refused(GuildReasons.EqualOrHigherRank);
        var result = Done(me, target);
        db.GuildMembers.Remove(target);
        await db.SaveChangesAsync();
        return result;
    }

    /// <summary>One rank up: officers make members elite; the leader promotes up to officer.</summary>
    public async Task<GuildResult> PromoteAsync(int byId, string targetName)
    {
        var (me, target, error) = await Pair(byId, targetName);
        if (error is not null) return GuildResult.Refused(error);
        if (me!.Rank < GuildRank.Officer) return GuildResult.Refused(GuildReasons.InsufficientRank);
        GuildRank next;
        if (me.Rank == GuildRank.Officer)
        {
            if (target!.Rank != GuildRank.Member) return GuildResult.Refused(GuildReasons.CantPromote);
            next = GuildRank.Elite;
        }
        else
        {
            next = target!.Rank + 1;
            if (next >= GuildRank.Leader) return GuildResult.Refused(GuildReasons.CantPromote);   // that's a hand-over
        }
        target.Rank = next;
        await db.SaveChangesAsync();
        return Done(me, target) with { Rank = next };
    }

    /// <summary>One rank down; the leader only, not below member.</summary>
    public async Task<GuildResult> DemoteAsync(int byId, string targetName)
    {
        var (me, target, error) = await Pair(byId, targetName);
        if (error is not null) return GuildResult.Refused(error);
        if (me!.Rank != GuildRank.Leader) return GuildResult.Refused(GuildReasons.InsufficientRank);
        if (target!.Rank is GuildRank.Member or GuildRank.Leader) return GuildResult.Refused(GuildReasons.CantDemote);
        target.Rank -= 1;
        await db.SaveChangesAsync();
        return Done(me, target) with { Rank = target.Rank };
    }

    /// <summary>The leader hands the lead to a member and becomes an officer.</summary>
    public async Task<GuildResult> TransferLeadAsync(int byId, string targetName)
    {
        var (me, target, error) = await Pair(byId, targetName);
        if (error is not null) return GuildResult.Refused(error);
        if (me!.Rank != GuildRank.Leader) return GuildResult.Refused(GuildReasons.InsufficientRank);
        me.Rank = GuildRank.Officer;
        target!.Rank = GuildRank.Leader;
        await db.SaveChangesAsync();
        return Done(me, target) with { Rank = GuildRank.Leader };
    }

    public async Task<GuildResult> DisbandAsync(int byId)
    {
        var me = await Member(byId);
        if (me is null) return GuildResult.Refused(GuildReasons.NotInGuild);
        if (me.Rank != GuildRank.Leader) return GuildResult.Refused(GuildReasons.InsufficientRank);
        var former = await db.GuildMembers.Where(m => m.GuildId == me.GuildId).Select(m => m.CharacterId).ToListAsync();
        var result = Done(me) with { Former = former };   // before the delete clears the navigation
        db.Guilds.Remove(me.Guild);
        await db.SaveChangesAsync();
        return result;
    }

    /// <summary>The character's guild with its roster, and its pending invites; online tells which
    /// members are in the world.</summary>
    public async Task<GuildInfo> InfoAsync(int characterId, Func<string, bool> online)
    {
        var now = DateTime.UtcNow;
        var invites = await db.GuildInvites.AsNoTracking()
            .Where(i => i.InviteeCharacterId == characterId && i.ExpiresAt > now)
            .OrderByDescending(i => i.ExpiresAt)
            .Select(i => new GuildInviteState(i.Id, i.Guild.Name, i.Guild.Tag, i.InviterName))
            .ToListAsync();

        var me = await db.GuildMembers.AsNoTracking().Include(m => m.Guild).FirstOrDefaultAsync(m => m.CharacterId == characterId);
        if (me is null) return new GuildInfo(null, invites);
        var roster = await db.GuildMembers.AsNoTracking().Where(m => m.GuildId == me.GuildId)
            .Select(m => new { m.Character.Name, m.Rank, m.Character.Level, m.Character.Class, m.JoinedAt })
            .ToListAsync();
        var members = roster.OrderByDescending(m => m.Rank).ThenBy(m => m.JoinedAt)
            .Select(m => new GuildMemberState(m.Name, m.Rank, m.Level, m.Class, online(m.Name))).ToList();
        return new GuildInfo(new GuildState(me.Guild.Name, me.Guild.Tag, me.Rank, members), invites);
    }

    public Task<List<int>> MemberIdsAsync(int guildId)
        => db.GuildMembers.Where(m => m.GuildId == guildId).Select(m => m.CharacterId).ToListAsync();

    /// <summary>
    /// Before characters are deleted: a guild they lead goes to its highest-ranked, longest-serving
    /// other member, or is disbanded when nobody is left. (The memberships themselves go with the
    /// characters.)
    /// </summary>
    public async Task HandOverLeadsAsync(IReadOnlyCollection<int> characterIds)
    {
        var led = await db.GuildMembers.Where(m => characterIds.Contains(m.CharacterId) && m.Rank == GuildRank.Leader)
                                       .Include(m => m.Guild).ToListAsync();
        foreach (var leader in led)
        {
            var heir = await db.GuildMembers
                .Where(m => m.GuildId == leader.GuildId && !characterIds.Contains(m.CharacterId))
                .OrderByDescending(m => m.Rank).ThenBy(m => m.JoinedAt).FirstOrDefaultAsync();
            if (heir is null) db.Guilds.Remove(leader.Guild);
            else heir.Rank = GuildRank.Leader;
        }
        if (led.Count > 0) await db.SaveChangesAsync();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private Task<MonoGuildMember?> Member(int characterId)
        => db.GuildMembers.Include(m => m.Guild).FirstOrDefaultAsync(m => m.CharacterId == characterId);

    private Task<MonoCharacter?> Character(string name)
    {
        name = (name ?? "").Trim();
        return db.Characters.FirstOrDefaultAsync(c => c.Name == name);   // NOCASE column
    }

    /// <summary>The caller's membership and a fellow member's, by name.</summary>
    private async Task<(MonoGuildMember? Me, MonoGuildMember? Target, string? Error)> Pair(int byId, string targetName)
    {
        var me = await Member(byId);
        if (me is null) return (null, null, GuildReasons.NotInGuild);
        var character = await Character(targetName);
        if (character is null) return (me, null, GuildReasons.NoSuchCharacter);
        if (character.Id == byId) return (me, null, GuildReasons.Self);
        var target = await db.GuildMembers.Include(m => m.Character)
            .FirstOrDefaultAsync(m => m.CharacterId == character.Id && m.GuildId == me.GuildId);
        return target is null ? (me, null, GuildReasons.NotAMember) : (me, target, null);
    }

    private static GuildResult Done(MonoGuildMember me, MonoGuildMember? target = null)
        => new(GuildId: me.GuildId, GuildName: me.Guild.Name, Tag: me.Guild.Tag,
               TargetId: target?.CharacterId, TargetName: target?.Character?.Name);
}
