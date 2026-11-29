using Microsoft.EntityFrameworkCore;
using Myria.Mono.Lib.Net;
using Myria.Server.MonoRealm.Data;
using Myria.Server.MonoRealm.Models;

namespace Myria.Server.MonoRealm.Services;

/// <summary>What a friend or block change did: the refusal, or the other character.</summary>
public sealed record FriendResult(string? Error = null, int OtherId = 0, string OtherName = "")
{
    public static FriendResult Refused(string reason) => new(reason);
}

/// <summary>
/// Friends and blocks on the Mono realm (MP8), the classic realm's rules (FriendsController,
/// BlocksController): a request by name (also to an offline character) that the other accepts;
/// either side removes the friendship (or declines / withdraws the request). A character that
/// blocked you can't be found by your requests. Blocking also ends a friendship between the two (the
/// classic realm keeps it). At most <see cref="MaxFriends"/> friends and requests, and
/// <see cref="MaxBlocks"/> blocks.
/// </summary>
public class FriendStore(MonoRealmDbContext db)
{
    public const int MaxFriends = 100;
    public const int MaxBlocks = 100;

    public async Task<FriendResult> RequestAsync(int me, string name)
    {
        var other = await Character(name);
        if (other is null || await db.Blocks.AnyAsync(b => b.BlockerId == other.Id && b.BlockedId == me))
            return FriendResult.Refused(FriendReasons.NoSuchCharacter);
        if (other.Id == me) return FriendResult.Refused(FriendReasons.Self);
        if (await Between(me, other.Id) is not null) return FriendResult.Refused(FriendReasons.AlreadyFriends);
        if (await CountAsync(me) >= MaxFriends) return FriendResult.Refused(FriendReasons.TooMany);
        // Asking someone you block lifts the block: you clearly want to hear from them again.
        db.Blocks.RemoveRange(db.Blocks.Where(b => b.BlockerId == me && b.BlockedId == other.Id));
        db.Friendships.Add(new MonoFriendship { RequesterId = me, AddresseeId = other.Id });
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException) { return FriendResult.Refused(FriendReasons.AlreadyFriends); }   // they asked at the same time
        return new FriendResult(OtherId: other.Id, OtherName: other.Name);
    }

    public async Task<FriendResult> AcceptAsync(int me, string requesterName)
    {
        var other = await Character(requesterName);
        var row = other is null ? null
            : await db.Friendships.FirstOrDefaultAsync(f => f.RequesterId == other.Id && f.AddresseeId == me && !f.Accepted);
        if (row is null) return FriendResult.Refused(FriendReasons.NoRequest);
        if (await CountAsync(me, acceptedOnly: true) >= MaxFriends) return FriendResult.Refused(FriendReasons.TooMany);
        row.Accepted = true;
        await db.SaveChangesAsync();
        return new FriendResult(OtherId: other!.Id, OtherName: other.Name);
    }

    /// <summary>Ends a friendship, declines a request or withdraws one.</summary>
    public async Task<FriendResult> RemoveAsync(int me, string name)
    {
        var other = await Character(name);
        var row = other is null ? null : await Between(me, other.Id);
        if (row is null) return FriendResult.Refused(FriendReasons.NotFriends);
        db.Friendships.Remove(row);
        await db.SaveChangesAsync();
        return new FriendResult(OtherId: other!.Id, OtherName: other.Name);
    }

    public async Task<FriendResult> BlockAsync(int me, string name)
    {
        var other = await Character(name);
        if (other is null) return FriendResult.Refused(FriendReasons.NoSuchCharacter);
        if (other.Id == me) return FriendResult.Refused(FriendReasons.Self);
        if (await db.Blocks.AnyAsync(b => b.BlockerId == me && b.BlockedId == other.Id)) return FriendResult.Refused(FriendReasons.AlreadyBlocked);
        if (await db.Blocks.CountAsync(b => b.BlockerId == me) >= MaxBlocks) return FriendResult.Refused(FriendReasons.TooMany);
        db.Blocks.Add(new MonoBlock { BlockerId = me, BlockedId = other.Id });
        if (await Between(me, other.Id) is { } friendship) db.Friendships.Remove(friendship);
        await db.SaveChangesAsync();
        return new FriendResult(OtherId: other.Id, OtherName: other.Name);
    }

    public async Task<FriendResult> UnblockAsync(int me, string name)
    {
        var other = await Character(name);
        var row = other is null ? null : await db.Blocks.FirstOrDefaultAsync(b => b.BlockerId == me && b.BlockedId == other.Id);
        if (row is null) return FriendResult.Refused(FriendReasons.NotBlocked);
        db.Blocks.Remove(row);
        await db.SaveChangesAsync();
        return new FriendResult(OtherId: other!.Id, OtherName: other.Name);
    }

    /// <summary>The character's friends, requests and blocks; <paramref name="where"/> says where an
    /// online character is (null: offline).</summary>
    public async Task<FriendsInfo> InfoAsync(int me, Func<string, string?> where, Func<string, bool> online)
    {
        var rows = await db.Friendships.AsNoTracking().Where(f => f.RequesterId == me || f.AddresseeId == me)
            .Select(f => new
            {
                f.Accepted, Outgoing = f.RequesterId == me,
                Other = f.RequesterId == me ? f.Addressee : f.Requester,
            })
            .Select(x => new { x.Accepted, x.Outgoing, x.Other.Name, x.Other.Level, x.Other.Class })
            .ToListAsync();
        var friends = rows.Where(r => r.Accepted).OrderBy(r => r.Name)
            .Select(r => new FriendState(r.Name, r.Level, r.Class, online(r.Name), where(r.Name)))
            .OrderByDescending(f => f.Online).ToList();
        var blocked = await db.Blocks.AsNoTracking().Where(b => b.BlockerId == me).Select(b => b.Blocked.Name).OrderBy(n => n).ToListAsync();
        return new FriendsInfo(friends,
            rows.Where(r => !r.Accepted && !r.Outgoing).Select(r => r.Name).Order().ToList(),
            rows.Where(r => !r.Accepted && r.Outgoing).Select(r => r.Name).Order().ToList(),
            blocked);
    }

    /// <summary>The characters <paramref name="me"/> is friends with.</summary>
    public Task<List<int>> FriendIdsAsync(int me)
        => db.Friendships.Where(f => f.Accepted && (f.RequesterId == me || f.AddresseeId == me))
                         .Select(f => f.RequesterId == me ? f.AddresseeId : f.RequesterId).ToListAsync();

    /// <summary>The characters that block <paramref name="me"/>.</summary>
    public Task<List<int>> BlockedByAsync(int me)
        => db.Blocks.Where(b => b.BlockedId == me).Select(b => b.BlockerId).ToListAsync();

    private Task<MonoFriendship?> Between(int a, int b)
        => db.Friendships.FirstOrDefaultAsync(f => (f.RequesterId == a && f.AddresseeId == b) || (f.RequesterId == b && f.AddresseeId == a));

    private Task<int> CountAsync(int me, bool acceptedOnly = false)
        => db.Friendships.CountAsync(f => (f.RequesterId == me || f.AddresseeId == me) && (!acceptedOnly || f.Accepted));

    private Task<MonoCharacter?> Character(string name)
    {
        name = (name ?? "").Trim();
        return db.Characters.FirstOrDefaultAsync(c => c.Name == name);
    }
}
