using System.Numerics;
using Myria.Lib.Core.Services;
using Myria.Lib.Core.Services.Builder;
using Myria.Lib.Core.Services.Regestries;
using Myria.Mono.Lib.Characters;
using Myria.Mono.Lib.Guilds;
using Myria.Mono.Lib.Navigation;
using Myria.Mono.Lib.Net;
using Myria.Mono.Lib.Simulation;
using Myria.Server.MonoRealm.Services;

namespace Myria.Server.MonoRealm.World;

// Guild houses and bases (MP7 slice 3). The interiors are a fixed pool of plots in world.json
// (Mono.Lib GuildPlots); the database says which guild has which plot and where its door stands
// (GuildStore), and the world keeps a copy (_halls) for the per-tick checks: the face gate (unbuilt
// rooms, rank limits, other guilds' plots), the doors in snapshots, and taking out whoever may no
// longer be inside. A character that leaves the world inside is stored at its guild's door.
public sealed partial class WorldHost
{
    private readonly Dictionary<int, HallRecord> _halls = new();   // by guild id; under the lock
    private readonly SemaphoreSlim _hallsLoad = new(1, 1);
    private bool _hallsLoaded;

    // ── Requests ──────────────────────────────────────────────────────────────

    public Task BuyGuildHouseAsync(string connectionId) => AcquireHall(connectionId, GuildPropertyType.House);
    public Task FoundGuildBaseAsync(string connectionId) => AcquireHall(connectionId, GuildPropertyType.Base);

    private async Task AcquireHall(string connectionId, GuildPropertyType type)
    {
        await EnsureHallsAsync();
        Session? s;
        int plot = -1;
        Vector2 at = default;
        int? roomId = null;
        string? refusal = null;
        lock (_gate)
        {
            if (!_byConnection.TryGetValue(connectionId, out s) || _sim.GetPlayer(s.PlayerId) is not { } p) return;
            at = p.Position;
            roomId = p.Face >= 0 ? _mesh.Faces[p.Face].RoomId : null;
            bool inCity = roomId is int r && RoomService.GetRoomById(r) is { } room && CityRegistry.GetCityByRoom(room) is not null;
            if (p.Face < 0 || _plots.IsInterior(p.Face)) refusal = GuildReasons.NotTheWilds;
            else if (type == GuildPropertyType.House && !inCity) refusal = GuildReasons.NotACity;
            else if (type == GuildPropertyType.Base && inCity) refusal = GuildReasons.NotTheWilds;
            else if (_halls.Values.Any(h => Vector2.Distance(new(h.DoorX, h.DoorZ), at) < GuildHallRules.DoorSpacing))
                refusal = GuildReasons.DoorTooClose;
            else
            {
                var taken = _halls.Values.Select(h => h.Plot).ToHashSet();
                plot = Enumerable.Range(0, _plots.Count).FirstOrDefault(i => !taken.Contains(i), -1);
                if (plot < 0) refusal = GuildReasons.NoFreePlot;
            }
        }
        if (refusal is not null) { await DispatchAsync([Notice(s, ChatCodes.GuildRefused, refusal)]); return; }

        await GuildOp(connectionId, (g, me) => g.AcquireHallAsync(me.CharacterId, type, plot, at.X, at.Y, roomId),
            (me, r, sends) => ToGuild(r.GuildId, sends, ChatCodes.GuildHallAcquired, type.ToString()));
    }

    public async Task BuildGuildRoomAsync(string connectionId, GuildRoomType room)
    {
        await EnsureHallsAsync();
        Session? s;
        List<MaterialCost>? taken = null;
        lock (_gate)
        {
            if (!_byConnection.TryGetValue(connectionId, out s) || _sim.GetPlayer(s.PlayerId) is not { } p) return;
            // A base's rooms are built from the builder's materials: taken now, given back if refused.
            if (s.Guild is { Rank: >= GuildRank.Ward } g && _halls.TryGetValue(g.GuildId, out var hall)
                && hall.Type == GuildPropertyType.Base && !hall.Rooms.ContainsKey(room) && room != GuildRoomType.GatheringPlace)
            {
                var cost = GuildHallRules.BaseRoomCost(room);
                if (cost.Any(c => Held(p, c.ItemId) < c.Amount))
                {
                    _ = DispatchAsync([Notice(s, ChatCodes.GuildRefused, GuildReasons.MissingMaterials)]);
                    return;
                }
                foreach (var c in cost) TakeItems(p, c.ItemId, c.Amount);
                taken = cost.ToList();
            }
        }
        bool built = false;
        await GuildOp(connectionId, (g, me) => g.BuildRoomAsync(me.CharacterId, room, paidInMaterials: taken is not null),
            (me, r, sends) => { built = true; ToGuild(r.GuildId, sends, ChatCodes.GuildRoomBuilt, room.ToString()); });
        if (taken is null) return;
        lock (_gate)
        {
            if (_sim.GetPlayer(s.PlayerId) is not { } p) return;
            if (!built) foreach (var c in taken) GiveItems(p, c.ItemId, c.Amount);
            s.CharacterChanged = true;
            SaveSoon(s);
        }
    }

    public Task SetGuildRoomRankAsync(string connectionId, GuildRoomType room, GuildRank rank)
        => GuildOp(connectionId, (g, s) => g.SetRoomRankAsync(s.CharacterId, room, rank),
            (s, r, sends) => ToGuild(r.GuildId, sends, ChatCodes.GuildRoomRank, room.ToString(), rank.ToString()));

    /// <summary>A member gives coins to the treasury: taken from the character now, given back if
    /// the guild refuses.</summary>
    public async Task DonateToGuildAsync(string connectionId, long bronze)
    {
        Session? s;
        lock (_gate)
        {
            if (!_byConnection.TryGetValue(connectionId, out s) || _sim.GetPlayer(s.PlayerId) is not { } p) return;
            if (bronze <= 0 || !p.Character.Money.TrySpend(bronze))
            {
                _ = DispatchAsync([Notice(s, ChatCodes.GuildRefused, GuildReasons.NotEnoughMoney)]);
                return;
            }
        }
        bool given = false;
        await GuildOp(connectionId, (g, me) => g.DonateAsync(me.CharacterId, bronze),
            (me, r, sends) => { given = true; ToGuild(r.GuildId, sends, ChatCodes.GuildDonated, me.Name, bronze.ToString()); });
        lock (_gate)
        {
            if (_sim.GetPlayer(s.PlayerId) is not { } p) return;
            if (!given) p.Character.Money.TryAdd(bronze);
            s.CharacterChanged = true;
            // Saved at once: the treasury already has the coins.
            s.NextSave = DateTime.MinValue;
        }
    }

    /// <summary>Through the own guild's door nearby into its hall (members, not rookies).</summary>
    public async Task EnterGuildHallAsync(string connectionId)
    {
        await EnsureHallsAsync();
        lock (_gate)
        {
            if (!_byConnection.TryGetValue(connectionId, out var s) || _sim.GetPlayer(s.PlayerId) is not { IsDead: false } p) return;
            string? refusal = null;
            if (s.Guild is not { } g || !_halls.TryGetValue(g.GuildId, out var hall)) refusal = GuildReasons.NoProperty;
            else if (Vector2.Distance(p.Position, new(hall.DoorX, hall.DoorZ)) > GuildHallRules.DoorRange) refusal = GuildReasons.NotAtDoor;
            else if (!GuildHallRules.MayEnter(g.Rank, GuildRank.Member)) refusal = GuildReasons.InsufficientRank;
            else
            {
                _sim.Teleport(p.Id, _plots.EntrySpot(hall.Plot));
                return;
            }
            _ = DispatchAsync([Notice(s, ChatCodes.GuildRefused, refusal)]);
        }
    }

    /// <summary>Out through the hall's door, back to the guild's door in the world.</summary>
    public void LeaveGuildHall(string connectionId)
    {
        lock (_gate)
        {
            if (!_byConnection.TryGetValue(connectionId, out var s) || _sim.GetPlayer(s.PlayerId) is not { } p) return;
            if (_plots.RoomAt(p.Face) is not { Room: GuildRoomType.GatheringPlace, Plot: var plot }) return;
            if (Vector2.Distance(p.Position, _plots.ExitDoor(plot)) > GuildHallRules.DoorRange) return;
            PutOutside(p, plot);
        }
    }

    // ── Per tick, snapshots, saving ───────────────────────────────────────────

    /// <summary>The face gate the sim asks while walking: outside the interiors everything is open;
    /// inside, only the own guild's plot, built rooms, and rooms the rank may enter.</summary>
    private bool MayEnterFace(int playerId, int face)
    {
        if (_plots.RoomAt(face) is not { } at) return true;
        if (!_sessions.TryGetValue(playerId, out var s) || s.Guild is not { } g) return false;
        return _halls.TryGetValue(g.GuildId, out var hall) && hall.Plot == at.Plot
               && hall.Rooms.TryGetValue(at.Room, out var min) && GuildHallRules.MayEnter(g.Rank, min);
    }

    /// <summary>Under the lock, every tick: whoever stands somewhere it may no longer be (left the
    /// guild, lost rank, the guild lost its hall) is moved to the hall, or out through the door.</summary>
    private void TickGuildHalls(List<(string Connection, string Method, object? Payload)> sends)
    {
        foreach (var s in _sessions.Values)
        {
            if (_sim.GetPlayer(s.PlayerId) is not { } p || _plots.RoomAt(p.Face) is not { } at) continue;
            if (MayEnterFace(p.Id, p.Face)) continue;
            if (MayEnterFace(p.Id, _plots.FaceOf(at.Plot, GuildRoomType.GatheringPlace)))
                _sim.Teleport(p.Id, _plots.EntrySpot(at.Plot));
            else
            {
                PutOutside(p, at.Plot);
                var notice = Notice(s, ChatCodes.GuildHallLeft);
                sends.Add((notice.Connection, notice.Method, notice.Payload));
            }
        }
    }

    /// <summary>To the plot's guild door, or (no such guild any more) the nearest known shrine.</summary>
    private void PutOutside(SimPlayer p, int plot)
    {
        if (_halls.Values.FirstOrDefault(h => h.Plot == plot) is { } hall)
            _sim.Teleport(p.Id, new Vector2(hall.DoorX, hall.DoorZ));
        else
            _sim.RespawnAtNearestWaypoint(p.Id);
    }

    /// <summary>Where a character is stored: inside an interior, its guild's door instead.</summary>
    private Vector2 StoredPosition(SimPlayer p)
    {
        if (_plots.RoomAt(p.Face) is not { } at) return p.Position;
        return _halls.Values.FirstOrDefault(h => h.Plot == at.Plot) is { } hall ? new Vector2(hall.DoorX, hall.DoorZ) : p.Position;
    }

    /// <summary>Guild doors within sight of <paramref name="p"/>.</summary>
    private List<GuildDoorState>? DoorsNear(SimPlayer p)
    {
        List<GuildDoorState>? doors = null;
        foreach (var h in _halls.Values)
            if (Vector2.Distance(p.Position, new(h.DoorX, h.DoorZ)) <= WorldMessages.PlayerInterestRadius)
                (doors ??= new()).Add(new GuildDoorState(h.Tag, h.GuildName, h.Type, h.DoorX, h.DoorZ));
        return doors;
    }

    /// <summary>Inside an interior: its rooms this player may not enter (prediction stops there too).</summary>
    private List<int>? LockedFacesFor(SimPlayer p)
    {
        if (_plots.RoomAt(p.Face) is not { } at) return null;
        var locked = Enum.GetValues<GuildRoomType>().Select(r => _plots.FaceOf(at.Plot, r)).Where(f => !MayEnterFace(p.Id, f)).ToList();
        return locked.Count > 0 ? locked : null;
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private async Task EnsureHallsAsync()
    {
        if (_hallsLoaded) return;
        await _hallsLoad.WaitAsync();
        try
        {
            if (_hallsLoaded) return;
            await using var scope = _scopes.CreateAsyncScope();
            var halls = await scope.ServiceProvider.GetRequiredService<GuildStore>().HallsAsync();
            lock (_gate)
            {
                foreach (var h in halls) _halls[h.GuildId] = h;
                _hallsLoaded = true;
            }
        }
        finally { _hallsLoad.Release(); }
    }

    /// <summary>After a guild change: the world's copy of that guild's hall (gone with a disband).</summary>
    private async Task ReloadHallAsync(GuildStore store, int guildId)
    {
        if (!_hallsLoaded || guildId == 0) return;
        var hall = await store.HallAsync(guildId);
        lock (_gate)
        {
            if (hall is null) _halls.Remove(guildId);
            else _halls[guildId] = hall;
        }
    }

    private static long Held(SimPlayer p, string itemId)
        => p.Character.Inventory.Items.Where(i => i.Id == itemId).Sum(i => (long)i.StackSize);

    private static void TakeItems(SimPlayer p, string itemId, int amount)
    {
        foreach (var stack in p.Character.Inventory.Items.Where(i => i.Id == itemId).OrderBy(i => i.StackSize).ToList())
        {
            if (amount <= 0) break;
            int take = Math.Min(stack.StackSize, amount);
            amount -= take;
            stack.StackSize -= take;
            if (stack.StackSize <= 0) p.Character.Inventory.RemoveItem(stack);
        }
    }

    private static void GiveItems(SimPlayer p, string itemId, int amount)
    {
        if (!ItemFactory.TryCreateItem(itemId, out var item) || item is null) return;
        item.StackSize = amount;
        p.Character.Inventory.AddItem(item, p.Character, "refund");
    }
}
