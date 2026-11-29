using Myria.Mono.Lib.Net;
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
            lock (_gate) session.Guild = membership;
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

    private Session? OnlineCharacter(int? characterId)
        => characterId is int id ? _sessions.Values.FirstOrDefault(x => x.CharacterId == id) : null;

    /// <summary>The guild tag of a player in the world, for the others' snapshots.</summary>
    private string? GuildTagOf(int playerId) => _sessions.TryGetValue(playerId, out var s) ? s.Guild?.Tag : null;
}
