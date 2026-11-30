using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Myria.Mono.Lib.Guilds;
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
/// <see cref="MaxMembers"/> members. Slice 2: rookies (invited by elites and up, below level
/// <see cref="RookieMaxLevel"/>, at most <see cref="MaxRookies"/>; officers make them members, elites
/// remove them; they get <see cref="RookieXpBonus"/> extra XP and <see cref="RookieCommission"/> of
/// their NPC purchases goes to the treasury), applications (officers approve or reject; wards and up
/// open or close them). Unlike the classic realm, nobody is made a rookie without accepting an invite.
/// </summary>
public partial class GuildStore(MonoRealmDbContext db)
{
    public const int MaxMembers = 50;
    public const int MaxRookies = 50;
    public const int RookieMaxLevel = 20;          // rookies are below this level when invited
    public const double RookieXpBonus = 0.07;      // the classic guild_config.json values
    public const double RookieCommission = 0.03;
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
        var key = NameKey.For(name);
        if (await db.Guilds.AnyAsync(g => g.Name == name || g.NameKey == key)) return GuildResult.Refused(GuildReasons.NameTaken);
        if (await db.Guilds.AnyAsync(g => g.Tag == tag))   return GuildResult.Refused(GuildReasons.TagTaken);

        var guild = new MonoGuild { Name = name, NameKey = key, Tag = tag };
        guild.Members.Add(new MonoGuildMember { CharacterId = characterId, Rank = GuildRank.Leader });
        db.Guilds.Add(guild);
        ClearPending(characterId);
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException) { return GuildResult.Refused(GuildReasons.NameTaken); }   // raced another create
        return new GuildResult(GuildId: guild.Id, GuildName: name, Tag: tag);
    }

    /// <param name="asRookie">Invite to join as a rookie: elites and up, invitee below level 20.</param>
    public async Task<GuildResult> InviteAsync(int inviterId, string inviterName, string inviteeName, bool asRookie = false)
    {
        var me = await Member(inviterId);
        if (me is null) return GuildResult.Refused(GuildReasons.NotInGuild);
        if (me.Rank < (asRookie ? GuildRank.Elite : GuildRank.Officer)) return GuildResult.Refused(GuildReasons.InsufficientRank);
        var target = await Character(inviteeName);
        if (target is null) return GuildResult.Refused(GuildReasons.NoSuchCharacter);
        if (target.Id == inviterId) return GuildResult.Refused(GuildReasons.Self);
        if (await db.GuildMembers.AnyAsync(m => m.CharacterId == target.Id)) return GuildResult.Refused(GuildReasons.TargetInGuild);
        if (asRookie && target.Level >= RookieMaxLevel) return GuildResult.Refused(GuildReasons.TooHighForRookie);
        if (Full(await Counts(me.GuildId), asRookie) is { } full) return GuildResult.Refused(full);

        var existing = await db.GuildInvites.FirstOrDefaultAsync(i => i.GuildId == me.GuildId && i.InviteeCharacterId == target.Id);
        if (existing is not null && existing.ExpiresAt > DateTime.UtcNow) return GuildResult.Refused(GuildReasons.AlreadyInvited);
        if (existing is not null) db.GuildInvites.Remove(existing);
        db.GuildInvites.Add(new MonoGuildInvite
        {
            GuildId = me.GuildId, InviteeCharacterId = target.Id, InviterName = inviterName,
            ExpiresAt = DateTime.UtcNow + InviteLifetime, AsRookie = asRookie,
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
        if (Full(await Counts(invite.GuildId), invite.AsRookie) is { } full) return GuildResult.Refused(full);

        db.GuildMembers.Add(new MonoGuildMember
        {
            CharacterId = characterId, GuildId = invite.GuildId,
            Rank = invite.AsRookie ? GuildRank.Rookie : GuildRank.Member,
        });
        ClearPending(characterId);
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
        // Rookies: elites and up may let them go; members: officers and up, lower ranks only.
        if (me!.Rank < (target!.Rank == GuildRank.Rookie ? GuildRank.Elite : GuildRank.Officer))
            return GuildResult.Refused(GuildReasons.InsufficientRank);
        if (target.Rank >= me.Rank) return GuildResult.Refused(GuildReasons.EqualOrHigherRank);
        var result = Done(me, target);
        db.GuildMembers.Remove(target);
        await db.SaveChangesAsync();
        return result;
    }

    /// <summary>One rank up: officers make rookies members and members elite; the leader promotes
    /// up to officer.</summary>
    public async Task<GuildResult> PromoteAsync(int byId, string targetName)
    {
        var (me, target, error) = await Pair(byId, targetName);
        if (error is not null) return GuildResult.Refused(error);
        if (me!.Rank < GuildRank.Officer) return GuildResult.Refused(GuildReasons.InsufficientRank);
        GuildRank next = target!.Rank + 1;
        if (me.Rank == GuildRank.Officer ? target.Rank > GuildRank.Member : next >= GuildRank.Leader)
            return GuildResult.Refused(GuildReasons.CantPromote);   // the leader's place is a hand-over
        if (target.Rank == GuildRank.Rookie && (await Counts(me.GuildId)).Members >= MaxMembers)
            return GuildResult.Refused(GuildReasons.GuildFull);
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
        if (target!.Rank is GuildRank.Rookie or GuildRank.Member or GuildRank.Leader) return GuildResult.Refused(GuildReasons.CantDemote);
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
        if (target!.Rank == GuildRank.Rookie) return GuildResult.Refused(GuildReasons.CantPromote);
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

    // ── Applications (slice 2) ────────────────────────────────────────────────

    /// <summary>Asks to join the guild with this tag (or name); it must take applications.</summary>
    public async Task<GuildResult> ApplyAsync(int characterId, string tagOrName, string? message)
    {
        tagOrName = (tagOrName ?? "").Trim();
        message = string.IsNullOrWhiteSpace(message) ? null : message.Trim();
        if (message?.Length > GuildStoreLimits.MessageLength) return GuildResult.Refused(GuildReasons.MessageTooLong);
        if (await db.GuildMembers.AnyAsync(m => m.CharacterId == characterId)) return GuildResult.Refused(GuildReasons.AlreadyInGuild);
        var guild = await db.Guilds.FirstOrDefaultAsync(g => g.Tag == tagOrName || g.Name == tagOrName);
        if (guild is null) return GuildResult.Refused(GuildReasons.NoSuchGuild);
        if (!guild.ApplicationsOpen) return GuildResult.Refused(GuildReasons.NotAccepting);
        if (await db.GuildApplications.AnyAsync(a => a.GuildId == guild.Id && a.ApplicantCharacterId == characterId))
            return GuildResult.Refused(GuildReasons.AlreadyApplied);
        db.GuildApplications.Add(new MonoGuildApplication { GuildId = guild.Id, ApplicantCharacterId = characterId, Message = message });
        await db.SaveChangesAsync();
        return new GuildResult(GuildId: guild.Id, GuildName: guild.Name, Tag: guild.Tag);
    }

    /// <summary>An officer takes an applicant in as a member.</summary>
    public async Task<GuildResult> ApproveAsync(int byId, int applicationId)
    {
        var (me, app, error) = await Application(byId, applicationId);
        if (error is not null) return GuildResult.Refused(error);
        int applicant = app!.ApplicantCharacterId;
        string name = app.Applicant.Name;
        if (await db.GuildMembers.AnyAsync(m => m.CharacterId == applicant))
        {
            db.GuildApplications.Remove(app);   // joined elsewhere meanwhile
            await db.SaveChangesAsync();
            return GuildResult.Refused(GuildReasons.TargetInGuild);
        }
        if ((await Counts(me!.GuildId)).Members >= MaxMembers) return GuildResult.Refused(GuildReasons.GuildFull);
        db.GuildMembers.Add(new MonoGuildMember { CharacterId = applicant, GuildId = me.GuildId });
        ClearPending(applicant);
        await db.SaveChangesAsync();
        return Done(me) with { TargetId = applicant, TargetName = name };
    }

    public async Task<GuildResult> RejectAsync(int byId, int applicationId)
    {
        var (me, app, error) = await Application(byId, applicationId);
        if (error is not null) return GuildResult.Refused(error);
        var result = Done(me!) with { TargetId = app!.ApplicantCharacterId, TargetName = app.Applicant.Name };
        db.GuildApplications.Remove(app);
        await db.SaveChangesAsync();
        return result;
    }

    /// <summary>Wards and up open the guild to applications, or make it invite only.</summary>
    public async Task<GuildResult> SetApplicationsOpenAsync(int byId, bool open)
    {
        var me = await Member(byId);
        if (me is null) return GuildResult.Refused(GuildReasons.NotInGuild);
        if (me.Rank < GuildRank.Ward) return GuildResult.Refused(GuildReasons.InsufficientRank);
        me.Guild.ApplicationsOpen = open;
        await db.SaveChangesAsync();
        return Done(me);
    }

    /// <summary>A rookie's NPC purchase: the commission goes to its guild's treasury. Returns it.</summary>
    public async Task<long> AddCommissionAsync(int rookieCharacterId, long spent)
    {
        long commission = (long)(spent * RookieCommission);
        if (commission <= 0) return 0;
        var guildId = await db.GuildMembers.Where(m => m.CharacterId == rookieCharacterId && m.Rank == GuildRank.Rookie)
                                           .Select(m => (int?)m.GuildId).FirstOrDefaultAsync();
        if (guildId is null) return 0;
        await db.Guilds.Where(g => g.Id == guildId).ExecuteUpdateAsync(s => s.SetProperty(g => g.Treasury, g => g.Treasury + commission));
        return commission;
    }

    // ── Houses and bases (slice 3) ────────────────────────────────────────────

    /// <summary>Every guild's house or base, for the world to keep (doors, plots, room ranks).</summary>
    public async Task<List<HallRecord>> HallsAsync()
        => (await db.GuildHalls.AsNoTracking().Include(h => h.Rooms).Include(h => h.Guild).ToListAsync()).Select(Record).ToList();

    public async Task<HallRecord?> HallAsync(int guildId)
        => await db.GuildHalls.AsNoTracking().Include(h => h.Rooms).Include(h => h.Guild).FirstOrDefaultAsync(h => h.GuildId == guildId)
            is { } hall ? Record(hall) : null;

    /// <summary>
    /// The leader takes a house (paid from the treasury) or base (free) on <paramref name="plot"/>,
    /// with its door where the leader stands. Where that may be, and which plot is free, is the
    /// world's to decide; this checks rank, one property per guild and the treasury.
    /// </summary>
    public async Task<GuildResult> AcquireHallAsync(int byId, GuildPropertyType type, int plot, float x, float z, int? roomId)
    {
        var me = await Member(byId);
        if (me is null) return GuildResult.Refused(GuildReasons.NotInGuild);
        if (me.Rank != GuildRank.Leader) return GuildResult.Refused(GuildReasons.InsufficientRank);
        if (await db.GuildHalls.AnyAsync(h => h.GuildId == me.GuildId)) return GuildResult.Refused(GuildReasons.HasProperty);
        if (await db.GuildHalls.AnyAsync(h => h.Plot == plot)) return GuildResult.Refused(GuildReasons.NoFreePlot);

        await using var tx = await db.Database.BeginTransactionAsync();
        long price = type == GuildPropertyType.House ? GuildHallRules.HousePrice : 0;
        if (!await Spend(me.GuildId, price)) return GuildResult.Refused(GuildReasons.NotEnoughInTreasury);
        db.GuildHalls.Add(new MonoGuildHall
        {
            GuildId = me.GuildId, Type = type, Plot = plot, DoorX = x, DoorZ = z, DoorRoomId = roomId,
            Rooms = [new MonoGuildHallRoom { Room = GuildRoomType.GatheringPlace, MinRank = GuildRank.Member }],
        });
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException) { return GuildResult.Refused(GuildReasons.NoFreePlot); }   // the transaction rolls back
        await tx.CommitAsync();
        return Done(me);
    }

    /// <summary>
    /// Wards and up add a room: a house's is paid from the treasury; a base's materials are the
    /// world's to take from the builder first (<paramref name="paidInMaterials"/>).
    /// </summary>
    public async Task<GuildResult> BuildRoomAsync(int byId, GuildRoomType room, bool paidInMaterials)
    {
        var me = await Member(byId);
        if (me is null) return GuildResult.Refused(GuildReasons.NotInGuild);
        if (me.Rank < GuildRank.Ward) return GuildResult.Refused(GuildReasons.InsufficientRank);
        var hall = await db.GuildHalls.Include(h => h.Rooms).FirstOrDefaultAsync(h => h.GuildId == me.GuildId);
        if (hall is null) return GuildResult.Refused(GuildReasons.NoProperty);
        if (hall.Rooms.Any(r => r.Room == room) || room == GuildRoomType.GatheringPlace) return GuildResult.Refused(GuildReasons.RoomBuilt);
        if (paidInMaterials != (hall.Type == GuildPropertyType.Base)) return GuildResult.Refused(GuildReasons.MissingMaterials);

        await using var tx = await db.Database.BeginTransactionAsync();
        if (hall.Type == GuildPropertyType.House && !await Spend(me.GuildId, GuildHallRules.HouseRoomPrice(room)))
            return GuildResult.Refused(GuildReasons.NotEnoughInTreasury);
        hall.Rooms.Add(new MonoGuildHallRoom { Room = room, MinRank = GuildHallRules.DefaultMinRank(room) });
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException) { return GuildResult.Refused(GuildReasons.RoomBuilt); }
        await tx.CommitAsync();
        return Done(me);
    }

    /// <summary>Wards and up set the lowest rank that may enter a built room.</summary>
    public async Task<GuildResult> SetRoomRankAsync(int byId, GuildRoomType room, GuildRank rank)
    {
        var me = await Member(byId);
        if (me is null) return GuildResult.Refused(GuildReasons.NotInGuild);
        if (me.Rank < GuildRank.Ward) return GuildResult.Refused(GuildReasons.InsufficientRank);
        if (!GuildHallRules.ValidMinRank(room, rank)) return GuildResult.Refused(GuildReasons.InvalidRank);
        var row = await db.GuildHallRooms.FirstOrDefaultAsync(r => r.GuildId == me.GuildId && r.Room == room);
        if (row is null) return GuildResult.Refused(GuildReasons.RoomNotBuilt);
        row.MinRank = rank;
        await db.SaveChangesAsync();
        return Done(me) with { Rank = rank };
    }

    /// <summary>A member's gift to the treasury (the world takes the coins from the character first).</summary>
    public async Task<GuildResult> DonateAsync(int characterId, long bronze)
    {
        var me = await Member(characterId);
        if (me is null) return GuildResult.Refused(GuildReasons.NotInGuild);
        if (bronze <= 0) return GuildResult.Refused(GuildReasons.NotEnoughMoney);
        await db.Guilds.Where(g => g.Id == me.GuildId).ExecuteUpdateAsync(s => s.SetProperty(g => g.Treasury, g => g.Treasury + bronze));
        return Done(me);
    }

    /// <summary>Takes <paramref name="bronze"/> from the treasury if it holds that much (atomic).</summary>
    private async Task<bool> Spend(int guildId, long bronze)
        => bronze <= 0 || await db.Guilds.Where(g => g.Id == guildId && g.Treasury >= bronze)
                                         .ExecuteUpdateAsync(s => s.SetProperty(g => g.Treasury, g => g.Treasury - bronze)) == 1;

    private static HallRecord Record(MonoGuildHall h)
        => new(h.GuildId, h.Guild.Tag, h.Guild.Name, h.Type, h.Plot, h.DoorX, h.DoorZ, h.DoorRoomId,
               h.Rooms.ToDictionary(r => r.Room, r => r.MinRank));

    /// <summary>The character's guild with its roster, and its pending invites; online tells which
    /// members are in the world.</summary>
    public async Task<GuildInfo> InfoAsync(int characterId, Func<string, bool> online)
    {
        var now = DateTime.UtcNow;
        var invites = await db.GuildInvites.AsNoTracking()
            .Where(i => i.InviteeCharacterId == characterId && i.ExpiresAt > now)
            .OrderByDescending(i => i.ExpiresAt)
            .Select(i => new GuildInviteState(i.Id, i.Guild.Name, i.Guild.Tag, i.InviterName, i.AsRookie))
            .ToListAsync();

        var me = await db.GuildMembers.AsNoTracking().Include(m => m.Guild).FirstOrDefaultAsync(m => m.CharacterId == characterId);
        if (me is null) return new GuildInfo(null, invites);
        var roster = await db.GuildMembers.AsNoTracking().Where(m => m.GuildId == me.GuildId)
            .Select(m => new { m.Character.Name, m.Rank, m.Character.Level, m.Character.Class, m.JoinedAt })
            .ToListAsync();
        var members = roster.OrderByDescending(m => m.Rank).ThenBy(m => m.JoinedAt)
            .Select(m => new GuildMemberState(m.Name, m.Rank, m.Level, m.Class, online(m.Name))).ToList();
        List<GuildApplicationState>? applications = null;
        if (me.Rank >= GuildRank.Officer)
            applications = (await db.GuildApplications.AsNoTracking().Where(a => a.GuildId == me.GuildId)
                .Select(a => new { a.Id, a.Applicant.Name, a.Applicant.Level, a.Applicant.Class, a.Message, a.CreatedAt })
                .ToListAsync())
                .OrderBy(a => a.CreatedAt).Select(a => new GuildApplicationState(a.Id, a.Name, a.Level, a.Class, a.Message)).ToList();
        GuildHallState? hallState = null;
        if (await HallAsync(me.GuildId) is { } hall)
            hallState = new GuildHallState(hall.Type, hall.DoorX, hall.DoorZ,
                hall.DoorRoomId is int r ? Myria.Lib.Core.Services.RoomService.GetRoomById(r)?.Name : null,
                Enum.GetValues<GuildRoomType>().Select(room => hall.Rooms.TryGetValue(room, out var min)
                    ? new GuildRoomState(room, true, min) : new GuildRoomState(room, false, GuildHallRules.DefaultMinRank(room))).ToList());
        return new GuildInfo(new GuildState(me.Guild.Name, me.Guild.Tag, me.Rank, members, me.Guild.Treasury,
                                            me.Guild.ApplicationsOpen, applications, hallState), invites);
    }

    /// <summary>The guild's officers and leader (they handle applications).</summary>
    public Task<List<int>> OfficerIdsAsync(int guildId)
        => db.GuildMembers.Where(m => m.GuildId == guildId && m.Rank >= GuildRank.Officer).Select(m => m.CharacterId).ToListAsync();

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

    private async Task<(int Members, int Rookies)> Counts(int guildId)
    {
        var ranks = await db.GuildMembers.Where(m => m.GuildId == guildId).Select(m => m.Rank).ToListAsync();
        return (ranks.Count(r => r != GuildRank.Rookie), ranks.Count(r => r == GuildRank.Rookie));
    }

    private static string? Full((int Members, int Rookies) counts, bool rookie)
        => rookie ? (counts.Rookies >= MaxRookies ? GuildReasons.RookiesFull : null)
                  : (counts.Members >= MaxMembers ? GuildReasons.GuildFull : null);

    /// <summary>Joining a guild: the character's other invites and applications are moot.</summary>
    private void ClearPending(int characterId)
    {
        db.GuildInvites.RemoveRange(db.GuildInvites.Where(i => i.InviteeCharacterId == characterId));
        db.GuildApplications.RemoveRange(db.GuildApplications.Where(a => a.ApplicantCharacterId == characterId));
    }

    /// <summary>An officer's membership and an application to its guild.</summary>
    private async Task<(MonoGuildMember? Me, MonoGuildApplication? App, string? Error)> Application(int byId, int applicationId)
    {
        var me = await Member(byId);
        if (me is null) return (null, null, GuildReasons.NotInGuild);
        if (me.Rank < GuildRank.Officer) return (me, null, GuildReasons.InsufficientRank);
        var app = await db.GuildApplications.Include(a => a.Applicant)
            .FirstOrDefaultAsync(a => a.Id == applicationId && a.GuildId == me.GuildId);
        return app is null ? (me, null, GuildReasons.NoApplication) : (me, app, null);
    }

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

/// <summary>Length limits shared with the database model.</summary>
public static class GuildStoreLimits
{
    public const int MessageLength = 300;
}

/// <summary>A guild's house or base as the world keeps it: whose, which plot, where the door is, and
/// the built rooms with the lowest rank each lets in.</summary>
public sealed record HallRecord(int GuildId, string Tag, string GuildName, GuildPropertyType Type, int Plot,
                                float DoorX, float DoorZ, int? DoorRoomId, IReadOnlyDictionary<GuildRoomType, GuildRank> Rooms);
