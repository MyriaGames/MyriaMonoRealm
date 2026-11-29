using Myria.Lib.Core.Services;
using Myria.Mono.Lib.Net;
using Myria.Server.MonoRealm.Services;

namespace Myria.Server.MonoRealm.World;

// Friends and blocks (MP8): the database (FriendStore) owns them. Each session keeps who blocks its
// character (BlockedBy), so whispers, party invites and trade proposals to them can be stopped
// without a query. After every change both characters, if online, get their FriendsInfo again;
// friends hear when one comes online or goes.
public sealed partial class WorldHost
{
    public Task RequestFriendAsync(string connectionId, string name)
        => FriendOp(connectionId, (f, s) => f.RequestAsync(s.CharacterId, name), (s, r, other, sends) =>
        {
            sends.Add(Notice(s, ChatCodes.FriendRequestSent, r.OtherName));
            if (other is not null) sends.Add(Notice(other, ChatCodes.FriendRequested, s.Name));
        });

    public Task AcceptFriendAsync(string connectionId, string name)
        => FriendOp(connectionId, (f, s) => f.AcceptAsync(s.CharacterId, name), (s, r, other, sends) =>
        {
            sends.Add(Notice(s, ChatCodes.FriendAdded, r.OtherName));
            if (other is not null) sends.Add(Notice(other, ChatCodes.FriendAdded, s.Name));
        });

    public Task RemoveFriendAsync(string connectionId, string name)
        => FriendOp(connectionId, (f, s) => f.RemoveAsync(s.CharacterId, name),
            (s, r, _, sends) => sends.Add(Notice(s, ChatCodes.FriendRemoved, r.OtherName)));

    public Task BlockCharacterAsync(string connectionId, string name)
        => FriendOp(connectionId, (f, s) => f.BlockAsync(s.CharacterId, name), (s, r, other, sends) =>
        {
            other?.BlockedBy.Add(s.CharacterId);
            sends.Add(Notice(s, ChatCodes.Blocked, r.OtherName));
        });

    public Task UnblockCharacterAsync(string connectionId, string name)
        => FriendOp(connectionId, (f, s) => f.UnblockAsync(s.CharacterId, name), (s, r, other, sends) =>
        {
            other?.BlockedBy.Remove(s.CharacterId);
            sends.Add(Notice(s, ChatCodes.Unblocked, r.OtherName));
        });

    /// <summary>Whether <paramref name="target"/> blocks <paramref name="from"/>. Under the lock.</summary>
    private static bool Blocks(Session target, Session from) => from.BlockedBy.Contains(target.CharacterId);

    // ── Entering and leaving ──────────────────────────────────────────────────

    /// <summary>A character entered or left: on entering it learns who blocks it and gets its
    /// friends list; its online friends hear about it and see it come or go in theirs.</summary>
    private async Task FriendPresenceAsync(Session s, bool entering)
    {
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<FriendStore>();
            if (entering)
            {
                var blockedBy = await store.BlockedByAsync(s.CharacterId);
                lock (_gate) s.BlockedBy.UnionWith(blockedBy);
            }
            var friends = await store.FriendIdsAsync(s.CharacterId);
            var sends = new List<Send>();
            lock (_gate)
                foreach (var other in _sessions.Values.Where(x => friends.Contains(x.CharacterId)))
                    sends.Add(Notice(other, entering ? ChatCodes.FriendOnline : ChatCodes.FriendOffline, s.Name));
            await DispatchAsync(sends);
            var ids = friends.ToList();
            if (entering) ids.Add(s.CharacterId);
            await RefreshFriendsAsync(store, ids);
        }
        catch (Exception ex) { _log.LogError(ex, "Friends presence update failed"); }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private async Task FriendOp(string connectionId, Func<FriendStore, Session, Task<FriendResult>> op,
                                Action<Session, FriendResult, Session?, List<Send>> done)
    {
        Session? s;
        lock (_gate) _byConnection.TryGetValue(connectionId, out s);
        if (s is null) return;

        await using var scope = _scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<FriendStore>();
        var result = await op(store, s);
        var sends = new List<Send>();
        if (result.Error is { } error)
        {
            sends.Add(Notice(s, ChatCodes.FriendRefused, error));
            await DispatchAsync(sends);
            return;
        }
        lock (_gate) done(s, result, OnlineCharacter(result.OtherId), sends);
        await DispatchAsync(sends);
        await RefreshFriendsAsync(store, [s.CharacterId, result.OtherId]);
    }

    /// <summary>Sends the online characters among <paramref name="characterIds"/> their friends list.</summary>
    private async Task RefreshFriendsAsync(FriendStore store, IEnumerable<int> characterIds)
    {
        var wanted = characterIds.ToHashSet();
        List<Session> online;
        Dictionary<string, string?> places;
        lock (_gate)
        {
            online = _sessions.Values.Where(x => wanted.Contains(x.CharacterId)).ToList();
            places = _sessions.Values.ToDictionary(x => x.Name, PlaceOf, StringComparer.OrdinalIgnoreCase);
        }
        var sends = new List<Send>();
        foreach (var session in online)
        {
            var info = await store.InfoAsync(session.CharacterId, n => places.GetValueOrDefault(n), places.ContainsKey);
            sends.Add(new(session.ConnectionId, WorldHubNames.Friends, info));
        }
        await DispatchAsync(sends);
    }

    /// <summary>Where a player in the world is, for its friends' list. Under the lock.</summary>
    private string? PlaceOf(Session s)
    {
        if (_sim.GetPlayer(s.PlayerId) is not { Face: >= 0 } p) return null;
        var face = _mesh.Faces[p.Face];
        return face.RoomId is int r && RoomService.GetRoomById(r) is { } room ? room.Name : face.RoomName.Trim();
    }
}
