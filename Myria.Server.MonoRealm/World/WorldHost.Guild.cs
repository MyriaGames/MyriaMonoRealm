using Myria.Lib.Core.Services.Manager;
using Myria.Mono.Lib.Net;
using Myria.Mono.Lib.Simulation;
using Myria.Server.MonoRealm.Services;

namespace Myria.Server.MonoRealm.World;

// Guilds (MP7): the database (GuildStore) owns them; each session keeps its character's membership
// for guild chat and the tag over its name. After every change the members online, and whoever
// else it touched, get their GuildInfo again. Requests run outside the world's lock (they await the
// database); only reading and updating sessions takes it.
public sealed partial class WorldHost
{
    public Task CreateGuildAsync(string connectionId, string tag, string name)
        => GuildOp(connectionId, (g, s) => g.CreateAsync(s.CharacterId, tag, name),
            (s, r, sends) => sends.Add(Notice(s, ChatCodes.GuildCreated, r.GuildName, r.Tag)));

    public Task InviteToGuildAsync(string connectionId, string name)
        => GuildOp(connectionId, (g, s) => g.InviteAsync(s.CharacterId, s.Name, name),
            (s, r, sends) => sends.Add(Notice(s, ChatCodes.GuildInviteSent, r.TargetName!)));

    public Task AcceptGuildInviteAsync(string connectionId, int inviteId)
        => GuildOp(connectionId, (g, s) => g.AcceptAsync(s.CharacterId, inviteId),
            (s, r, sends) => ToGuild(r.GuildId, sends, ChatCodes.GuildJoined, s.Name, also: s));

    public Task DeclineGuildInviteAsync(string connectionId, int inviteId)
        => GuildOp(connectionId, (g, s) => g.DeclineAsync(s.CharacterId, inviteId), (s, r, sends) =>
        {
            if (ByName(r.TargetName) is { } inviter) sends.Add(Notice(inviter, ChatCodes.GuildInviteDeclined, s.Name));
        }, refreshGuild: false);

    public Task LeaveGuildAsync(string connectionId)
        => GuildOp(connectionId, (g, s) => g.LeaveAsync(s.CharacterId),
            (s, r, sends) => ToGuild(r.GuildId, sends, ChatCodes.GuildLeft, s.Name, also: s));

    public Task KickFromGuildAsync(string connectionId, string name)
        => GuildOp(connectionId, (g, s) => g.KickAsync(s.CharacterId, name), (s, r, sends) =>
        {
            ToGuild(r.GuildId, sends, ChatCodes.GuildKicked, r.TargetName!, skip: r.TargetId);
            if (OnlineCharacter(r.TargetId) is { } kicked) sends.Add(Notice(kicked, ChatCodes.GuildYouWereKicked, r.GuildName));
        });

    public Task PromoteInGuildAsync(string connectionId, string name)
        => GuildOp(connectionId, (g, s) => g.PromoteAsync(s.CharacterId, name),
            (s, r, sends) => ToGuild(r.GuildId, sends, ChatCodes.GuildRankChanged, r.TargetName!, r.Rank!.Value.ToString()));

    public Task DemoteInGuildAsync(string connectionId, string name)
        => GuildOp(connectionId, (g, s) => g.DemoteAsync(s.CharacterId, name),
            (s, r, sends) => ToGuild(r.GuildId, sends, ChatCodes.GuildRankChanged, r.TargetName!, r.Rank!.Value.ToString()));

    public Task TransferGuildLeaderAsync(string connectionId, string name)
        => GuildOp(connectionId, (g, s) => g.TransferLeadAsync(s.CharacterId, name),
            (s, r, sends) => ToGuild(r.GuildId, sends, ChatCodes.GuildNewLeader, r.TargetName!));

    public Task InviteRookieToGuildAsync(string connectionId, string name)
        => GuildOp(connectionId, (g, s) => g.InviteAsync(s.CharacterId, s.Name, name, asRookie: true),
            (s, r, sends) => sends.Add(Notice(s, ChatCodes.GuildInviteSent, r.TargetName!)));

    public Task ApplyToGuildAsync(string connectionId, string tagOrName, string? message)
        => GuildOp(connectionId, (g, s) => g.ApplyAsync(s.CharacterId, tagOrName, message), (s, r, sends) =>
        {
            sends.Add(Notice(s, ChatCodes.GuildApplied, r.GuildName));
            foreach (var other in _sessions.Values)
                if (other.Guild is { Rank: >= GuildRank.Officer } g && g.GuildId == r.GuildId)
                    sends.Add(Notice(other, ChatCodes.GuildApplication, s.Name));
        });

    public Task ApproveGuildApplicationAsync(string connectionId, int applicationId)
        => GuildOp(connectionId, (g, s) => g.ApproveAsync(s.CharacterId, applicationId),
            (s, r, sends) => ToGuild(r.GuildId, sends, ChatCodes.GuildJoined, r.TargetName!, also: OnlineCharacter(r.TargetId)));

    public Task RejectGuildApplicationAsync(string connectionId, int applicationId)
        => GuildOp(connectionId, (g, s) => g.RejectAsync(s.CharacterId, applicationId), (s, r, sends) =>
        {
            if (OnlineCharacter(r.TargetId) is { } applicant) sends.Add(Notice(applicant, ChatCodes.GuildApplicationRejected, r.GuildName));
        });

    public Task SetGuildApplicationsAsync(string connectionId, bool open)
        => GuildOp(connectionId, (g, s) => g.SetApplicationsOpenAsync(s.CharacterId, open),
            (s, r, sends) => ToGuild(r.GuildId, sends, ChatCodes.GuildApplications, open ? "open" : "closed"));

    /// <summary>A rookie's gathering, crafting, upgrading or NPC purchase (slice 2): the job XP
    /// bonus right away, and the commission on what it spent goes to the guild's treasury. Under the
    /// lock; the treasury is written afterwards.</summary>
    private void RookieGains(Session s, SimPlayer p, string? jobId, long jobXp, long spent)
    {
        if (s.Guild?.Rank != GuildRank.Rookie) return;
        long bonus = (long)(jobXp * GuildStore.RookieXpBonus);
        if (!string.IsNullOrEmpty(jobId) && bonus > 0) JobManager.GrantSkillXp(p.Character, jobId, bonus);
        if (spent <= 0) return;
        int characterId = s.CharacterId;
        _ = Task.Run(async () =>
        {
            try
            {
                await using var scope = _scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<GuildStore>().AddCommissionAsync(characterId, spent);
            }
            catch (Exception ex) { _log.LogWarning(ex, "Rookie commission failed (the purchase itself went through)"); }
        });
    }

    public Task DisbandGuildAsync(string connectionId)
        => GuildOp(connectionId, (g, s) => g.DisbandAsync(s.CharacterId), (s, r, sends) =>
        {
            foreach (var other in _sessions.Values)
                if (r.Former?.Contains(other.CharacterId) == true)
                    sends.Add(Notice(other, ChatCodes.GuildDisbanded, r.GuildName));
        });

    // ── Entering and leaving ──────────────────────────────────────────────────

    /// <summary>After a character entered or left the world: it gets its guild info (entering), and
    /// its guild's members see it come online or go.</summary>
    private async Task GuildPresenceAsync(int characterId, int? guildId, bool entering)
    {
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<GuildStore>();
            var ids = guildId is int g ? await store.MemberIdsAsync(g) : [];
            if (entering) ids.Add(characterId);
            else ids.Remove(characterId);
            await RefreshGuildInfoAsync(store, ids);
        }
        catch (Exception ex) { _log.LogError(ex, "Guild presence update failed"); }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private async Task GuildOp(string connectionId, Func<GuildStore, Session, Task<GuildResult>> op,
                               Action<Session, GuildResult, List<Send>> done, bool refreshGuild = true)
    {
        Session? s;
        lock (_gate) _byConnection.TryGetValue(connectionId, out s);
        if (s is null) return;

        await using var scope = _scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<GuildStore>();
        var result = await op(store, s);
        var sends = new List<Send>();
        if (result.Error is { } error)
        {
            sends.Add(Notice(s, ChatCodes.GuildRefused, error));
            await DispatchAsync(sends);
            return;
        }
        lock (_gate) done(s, result, sends);
        await DispatchAsync(sends);
        await ReloadHallAsync(store, result.GuildId);

        var ids = refreshGuild && result.Former is null ? await store.MemberIdsAsync(result.GuildId) : [];
        ids.Add(s.CharacterId);
        if (result.TargetId is int target) ids.Add(target);
        if (result.Former is { } former) ids.AddRange(former);
        await RefreshGuildInfoAsync(store, ids);
    }

    /// <summary>Sends the characters among <paramref name="characterIds"/> who are online their guild
    /// info, and updates their sessions' membership.</summary>
    private async Task RefreshGuildInfoAsync(GuildStore store, IEnumerable<int> characterIds)
    {
        List<Session> online;
        HashSet<string> names;
        var wanted = characterIds.ToHashSet();
        lock (_gate)
        {
            online = _sessions.Values.Where(x => wanted.Contains(x.CharacterId)).ToList();
            names = _sessions.Values.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        var sends = new List<Send>();
        foreach (var session in online)
        {
            var membership = await store.MembershipAsync(session.CharacterId);
            var info = await store.InfoAsync(session.CharacterId, names.Contains);
            lock (_gate) SetGuild(session, membership);
            sends.Add(new(session.ConnectionId, WorldHubNames.Guild, info));
        }
        await DispatchAsync(sends);
    }

    /// <summary>A notice to every online member of the guild (by the sessions' membership, before
    /// the refresh), plus <paramref name="also"/>, minus <paramref name="skip"/>. Under the lock.</summary>
    private void ToGuild(int guildId, List<Send> sends, string code, string arg0, string? arg1 = null,
                         Session? also = null, int? skip = null)
    {
        var args = arg1 is null ? new[] { arg0 } : new[] { arg0, arg1 };
        foreach (var other in _sessions.Values)
            if ((other.Guild?.GuildId == guildId || other == also) && other.CharacterId != skip)
                sends.Add(Notice(other, code, args));
    }

    /// <summary>Updates the session's membership and what it means in the sim (a rookie's XP
    /// bonus). Under the lock.</summary>
    private void SetGuild(Session s, GuildMembership? membership)
    {
        s.Guild = membership;
        if (_sim.GetPlayer(s.PlayerId) is { } p)
            p.XpBonus = membership?.Rank == GuildRank.Rookie ? GuildStore.RookieXpBonus : 0;
    }

    private Session? OnlineCharacter(int? characterId)
        => characterId is int id ? _sessions.Values.FirstOrDefault(x => x.CharacterId == id) : null;

    /// <summary>The guild tag of a player in the world, for the others' snapshots.</summary>
    private string? GuildTagOf(int playerId) => _sessions.TryGetValue(playerId, out var s) ? s.Guild?.Tag : null;
}
