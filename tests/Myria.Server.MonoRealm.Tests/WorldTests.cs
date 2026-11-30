using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Myria.Lib.Core.Entities.Characters;
using Myria.Lib.Core.Models.Dto;
using Myria.Mono.Lib.Actions;
using Myria.Mono.Lib.Characters;
using Myria.Mono.Lib.Net;
using Myria.Mono.Lib.Simulation;
using Myria.Mono.Lib.Trading;
using Myria.Server.MonoRealm.Models;
using Myria.Server.MonoRealm.Services;
using Xunit;

namespace Myria.Server.MonoRealm.Tests;

/// <summary>
/// P2: the game connection. A real SignalR client against the in-memory realm: entering the world,
/// snapshots, movement input, leaving (and saving), and the operator API seeing and kicking players.
/// </summary>
public class WorldTests : IAsyncLifetime
{
    private readonly RealmFactory _realm = new();
    private readonly List<HubConnection> _connections = new();

    public async Task InitializeAsync()
    {
        var alice = _realm.ClientFor("alice");   // starts the realm (game data, world host)
        var (race, cls) = ValidPair();
        (await alice.PostAsJsonAsync("/api/characters",
            new CreateCharacterRequest { Name = "Aria", Race = race, Class = cls })).EnsureSuccessStatusCode();
    }

    public async Task DisposeAsync()
    {
        foreach (var c in _connections) await c.DisposeAsync();
        _realm.Dispose();
    }

    private static (string Race, string Class) ValidPair()
    {
        foreach (var race in RaceProfile.All.Keys)
            foreach (var cls in ClassProfile.All.Keys)
                if (CharacterCreation.IsSelectableClass(race, cls))
                    return (race, cls);
        throw new InvalidOperationException("No selectable race/class pair in the game data.");
    }

    /// <summary>A game connection as <paramref name="user"/>, with what the realm sends collected.</summary>
    private async Task<Player> Connect(string user)
    {
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(_realm.Server.BaseAddress, WorldHubNames.Path.TrimStart('/')), o =>
            {
                o.HttpMessageHandlerFactory = _ => _realm.Server.CreateHandler();
                o.Transports = HttpTransportType.LongPolling;
                o.AccessTokenProvider = () => Task.FromResult<string?>(RealmFactory.Token(user));
            })
            .Build();
        var player = new Player(connection);
        connection.On<WorldSnapshot>(WorldHubNames.Snapshot, s => player.Snapshots.Enqueue(s));
        connection.On<NetEvent[]>(WorldHubNames.Events, e => { foreach (var x in e) player.Events.Enqueue(x); });
        connection.On<string>(WorldHubNames.Character, json => player.Characters.Enqueue(json));
        connection.On<string>(WorldHubNames.Kicked, reason => player.Kicked.TrySetResult(reason));
        connection.On<ChatLine>(WorldHubNames.Chat, line => player.Chat.Enqueue(line));
        connection.On<string>(WorldHubNames.PartyInvite, from => player.Invites.Enqueue(from));
        connection.On<string>(WorldHubNames.TradeInvite, from => player.TradeInvites.Enqueue(from));
        connection.On<TradeState?>(WorldHubNames.Trade, state => player.Trades.Enqueue(state));
        connection.On<ShopState?>(WorldHubNames.MyShop, state => player.MyShops.Enqueue(state));
        connection.On<ShopView?>(WorldHubNames.ShopView, view => player.ShopViews.Enqueue(view));
        connection.On<GuildInfo>(WorldHubNames.Guild, info => player.Guilds.Enqueue(info));
        connection.On<FriendsInfo>(WorldHubNames.Friends, info => player.Friends.Enqueue(info));
        await connection.StartAsync();
        _connections.Add(connection);
        return player;
    }

    private sealed class Player(HubConnection connection)
    {
        public HubConnection Connection { get; } = connection;
        public ConcurrentQueue<WorldSnapshot> Snapshots { get; } = new();
        public ConcurrentQueue<NetEvent> Events { get; } = new();
        public ConcurrentQueue<string> Characters { get; } = new();
        public ConcurrentQueue<ChatLine> Chat { get; } = new();
        public ConcurrentQueue<string> Invites { get; } = new();
        public ConcurrentQueue<string> TradeInvites { get; } = new();
        public ConcurrentQueue<TradeState?> Trades { get; } = new();
        public ConcurrentQueue<ShopState?> MyShops { get; } = new();
        public ConcurrentQueue<ShopView?> ShopViews { get; } = new();
        public ConcurrentQueue<GuildInfo> Guilds { get; } = new();
        public ConcurrentQueue<FriendsInfo> Friends { get; } = new();

        /// <summary>The next trade window update that matches (null: the window closed).</summary>
        public async Task<TradeState?> NextTrade(Func<TradeState?, bool> match)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                while (Trades.TryDequeue(out var t))
                    if (match(t)) return t;
                await Task.Delay(20);
            }
            throw new TimeoutException("No matching trade update.");
        }
        public TaskCompletionSource<string> Kicked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<EnterWorldResult> Enter(string name) =>
            Connection.InvokeAsync<EnterWorldResult>(WorldHubNames.EnterWorld, name);

        public async Task<WorldSnapshot> NextSnapshot(Func<WorldSnapshot, bool>? until = null, int timeoutMs = 5000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                while (Snapshots.TryDequeue(out var s))
                    if (until is null || until(s)) return s;
                await Task.Delay(20);
            }
            throw new TimeoutException("No matching snapshot.");
        }
    }

    private async Task<int> PlayerCount()
    {
        using var doc = JsonDocument.Parse(await _realm.CreateClient().GetStringAsync("/api/status"));
        return doc.RootElement.GetProperty("playerCount").GetInt32();
    }

    // ── Entering ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Enter_PlacesTheCharacter_AndSnapshotsFollow()
    {
        var p = await Connect("alice");
        var result = await p.Enter("Aria");

        Assert.True(result.Ok, result.Error);
        Assert.Equal("Aria", CharacterJson.Deserialize(result.CharacterJson!)!.Name);
        Assert.InRange(result.TimeOfDay, 0f, 1f);

        var snap = await p.NextSnapshot();
        Assert.Equal(result.X, snap.Self.X, 2);
        Assert.Equal(result.Z, snap.Self.Z, 2);
        Assert.True(snap.Self.Hp > 0 && snap.Self.Hp <= snap.Self.MaxHp);
        Assert.False(snap.Self.Dead);
        Assert.Equal(1, await PlayerCount());
    }

    [Fact]
    public async Task ACharacterInTheWorld_CantBeDeleted_UntilItLeaves()
    {
        var p = await Connect("alice");
        Assert.True((await p.Enter("Aria")).Ok);

        var api = _realm.ClientFor("alice");
        var refused = await api.DeleteAsync("/api/characters/Aria");
        Assert.Equal(System.Net.HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("in_play", await refused.Content.ReadAsStringAsync());

        await p.Connection.InvokeAsync(WorldHubNames.LeaveWorld);
        Assert.Equal(System.Net.HttpStatusCode.NoContent, (await api.DeleteAsync("/api/characters/Aria")).StatusCode);
    }

    [Fact]
    public async Task Enter_SomeoneElsesOrAMissingCharacter_IsRefused()
    {
        var bob = await Connect("bob");
        Assert.Equal(EnterWorldErrors.NotFound, (await bob.Enter("Aria")).Error);
        Assert.Equal(EnterWorldErrors.NotFound, (await bob.Enter("Nobody")).Error);
        Assert.Equal(0, await PlayerCount());
    }

    [Fact]
    public async Task Enter_TwiceForOneAccount_IsRefused()
    {
        Assert.True((await (await Connect("alice")).Enter("Aria")).Ok);
        var second = await (await Connect("alice")).Enter("Aria");
        Assert.Equal(EnterWorldErrors.AlreadyInWorld, second.Error);
    }

    [Fact]
    public async Task Connecting_WithoutAToken_Fails()
    {
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(_realm.Server.BaseAddress, WorldHubNames.Path.TrimStart('/')), o =>
            {
                o.HttpMessageHandlerFactory = _ => _realm.Server.CreateHandler();
                o.Transports = HttpTransportType.LongPolling;
            })
            .Build();
        _connections.Add(connection);
        await Assert.ThrowsAnyAsync<Exception>(() => connection.StartAsync());
    }

    // ── Playing ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Input_MovesThePlayer_AndSnapshotsAcknowledgeIt()
    {
        var p = await Connect("alice");
        var start = await p.Enter("Aria");

        await p.Connection.InvokeAsync(WorldHubNames.Input, new InputMessage(1, 1f, 0f));
        var moved = await p.NextSnapshot(s => s.LastInputSeq == 1
            && (Math.Abs(s.Self.X - start.X) > 0.5f || Math.Abs(s.Self.Z - start.Z) > 0.5f));
        Assert.Equal(1, moved.LastInputSeq);

        // An old input number is ignored.
        await p.Connection.InvokeAsync(WorldHubNames.Input, new InputMessage(1, 0f, 0f));
        await p.Connection.InvokeAsync(WorldHubNames.Input, new InputMessage(2, 0f, 0f));
        var stopped = await p.NextSnapshot(s => s.LastInputSeq == 2);
        await Task.Delay(300);
        var later = await p.NextSnapshot();
        Assert.Equal(stopped.Self.X, later.Self.X, 2);
        Assert.Equal(stopped.Self.Z, later.Self.Z, 2);
    }

    [Fact]
    public async Task UseSkill_UnknownOrNotInWorld_IsUnavailable()
    {
        var p = await Connect("alice");
        Assert.Equal("Unavailable", await p.Connection.InvokeAsync<string>(WorldHubNames.UseSkill, "anything"));
        await p.Enter("Aria");
        Assert.Equal("Unavailable", await p.Connection.InvokeAsync<string>(WorldHubNames.UseSkill, "no_such_skill"));
    }

    [Fact]
    public async Task Leaving_SavesWhereTheCharacterStood()
    {
        var p = await Connect("alice");
        await p.Enter("Aria");
        await p.Connection.InvokeAsync(WorldHubNames.Input, new InputMessage(1, 0f, 1f));
        var snap = await p.NextSnapshot(s => s.LastInputSeq == 1);
        await Task.Delay(200);
        await p.Connection.InvokeAsync(WorldHubNames.LeaveWorld);

        using var scope = _realm.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<CharacterStore>().LoadForWorldAsync("alice", "Aria");
        Assert.NotNull(stored!.X);
        Assert.NotNull(stored.Z);
        Assert.Equal(0, await PlayerCount());

        // Entering again puts it back there.
        var again = await p.Enter("Aria");
        Assert.Equal(stored.X!.Value, again.X, 2);
        Assert.Equal(stored.Z!.Value, again.Z, 2);
    }

    [Fact]
    public async Task Waypoints_AreTheRealms_AndSurviveLeaving()
    {
        var p = await Connect("alice");
        await p.Enter("Aria");
        var snap = await p.NextSnapshot();

        // Travel is checked by the realm: nowhere near a shrine, or to one never discovered, it refuses.
        string travel = await p.Connection.InvokeAsync<string>(WorldHubNames.TravelTo, 99999);
        Assert.Contains(travel, new[] { "NotAtWaypoint", "NotDiscovered" });

        await p.Connection.InvokeAsync(WorldHubNames.LeaveWorld);
        using var scope = _realm.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<CharacterStore>().LoadForWorldAsync("alice", "Aria");
        Assert.Equal(snap.Self.Waypoints.Order(), stored!.Waypoints.Order());
    }

    [Fact]
    public async Task TheMapsExploredFaces_AreTheRealms_AndComeBackOnEntering()
    {
        var p = await Connect("alice");
        var first = await p.Enter("Aria");
        var snap = await p.NextSnapshot();
        Assert.Contains(snap.Self.Face, first.VisitedFaces!);           // where it stands counts at once

        await p.Connection.InvokeAsync(WorldHubNames.LeaveWorld);
        using var scope = _realm.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<CharacterStore>().LoadForWorldAsync("alice", "Aria");
        Assert.Contains(snap.Self.Face, stored!.Faces);

        var again = await p.Enter("Aria");
        Assert.Contains(snap.Self.Face, again.VisitedFaces!);
    }

    [Fact]
    public async Task PickingUpLoot_WithNoneNearby_FindsNothing_AndSnapshotsCarryNoDrops()
    {
        var p = await Connect("alice");
        var outside = await p.Connection.InvokeAsync<ActionReply<PickupResult>>(WorldHubNames.PickUpLoot);
        Assert.False(outside.Result.Nearby);

        await p.Enter("Aria");
        var snap = await p.NextSnapshot();
        Assert.Empty(snap.Drops!);
        var none = await p.Connection.InvokeAsync<ActionReply<PickupResult>>(WorldHubNames.PickUpLoot);
        Assert.False(none.Result.Nearby);
        Assert.Null(none.CharacterJson);
    }

    [Fact]
    public async Task Killing_AMonster_ComesBackAsEvents_AndAnUpdatedCharacter()
    {
        var p = await Connect("alice");
        var entered = await p.Enter("Aria");
        long xpBefore = CharacterJson.Deserialize(entered.CharacterJson!)!.Experience
                      + CharacterJson.Deserialize(entered.CharacterJson!)!.Level * 1_000_000L;

        // Put the player next to a monster with 1 HP (test setup through the world's own lock).
        var world = _realm.Services.GetRequiredService<World.WorldHost>();
        int monsterId;
        lock (world.Gate)
        {
            var player = world.Sim.Players.Single();
            var face = Enumerable.Range(0, world.Sim.Mesh.Faces.Length)
                .First(f => world.Sim.MonstersOnFace(f).Count > 0);
            var monster = world.Sim.MonstersOnFace(face)[0];
            world.Sim.Teleport(player.Id, monster.Position + new System.Numerics.Vector2(0.5f, 0f));
            monster.Data.CurrentHealth = 1;
            monster.Data.Stats.Dexterity = 0;   // no dodging the test's swing
            monsterId = monster.Id;
        }

        await p.Connection.InvokeAsync(WorldHubNames.SetTarget, (int?)monsterId);
        await p.Connection.InvokeAsync(WorldHubNames.StartAutoAttack);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        NetEvent? kill = null;
        while (kill is null && DateTime.UtcNow < deadline)
        {
            while (p.Events.TryDequeue(out var e))
                if (e.Kind == NetEventKind.MonsterKilled && e.MonsterId == monsterId) kill = e;
            await Task.Delay(20);
        }
        Assert.NotNull(kill);
        Assert.True(kill!.Amount > 0);                           // XP

        string? json = null;
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (json is null && DateTime.UtcNow < deadline)
        {
            p.Characters.TryDequeue(out json);
            await Task.Delay(20);
        }
        var after = CharacterJson.Deserialize(json!)!;
        Assert.True(after.Experience + after.Level * 1_000_000L > xpBefore);
    }

    // ── Several players (P3) ──────────────────────────────────────────────────

    [Fact]
    public async Task TwoPlayers_SeeEachOther_FightOneMonster_AndBothArePaid()
    {
        var (race, cls) = ValidPair();
        (await _realm.ClientFor("bob").PostAsJsonAsync("/api/characters",
            new CreateCharacterRequest { Name = "Brom", Race = race, Class = cls })).EnsureSuccessStatusCode();
        var alice = await Connect("alice");
        var bob   = await Connect("bob");
        Assert.True((await alice.Enter("Aria")).Ok);
        Assert.True((await bob.Enter("Brom")).Ok);

        // Both next to one monster; each has hit it once already (threat), it has 1 HP left.
        var world = _realm.Services.GetRequiredService<World.WorldHost>();
        int monsterId;
        lock (world.Gate)
        {
            var face = Enumerable.Range(0, world.Sim.Mesh.Faces.Length)
                .First(f => world.Sim.MonstersOnFace(f).Count > 0);
            var monster = world.Sim.MonstersOnFace(face)[0];
            foreach (var (player, dx) in world.Sim.Players.Zip(new[] { 0.5f, -0.5f }))
            {
                world.Sim.Teleport(player.Id, monster.Position + new System.Numerics.Vector2(dx, 0f));
                monster.AddThreat(player.Id, 1f);
            }
            monster.Data.CurrentHealth = 1;
            monster.Data.Stats.Dexterity = 0;
            monsterId = monster.Id;
        }

        // Each sees the other, by name, in its snapshots.
        var seen = await alice.NextSnapshot(s => s.Players.Any(o => o.Name == "Brom"));
        Assert.DoesNotContain(seen.Players, o => o.Name == "Aria");
        Assert.Contains((await bob.NextSnapshot(s => s.Players.Count > 0)).Players, o => o.Name == "Aria");

        await alice.Connection.InvokeAsync(WorldHubNames.SetTarget, (int?)monsterId);
        await alice.Connection.InvokeAsync(WorldHubNames.StartAutoAttack);

        async Task<NetEvent> KillFor(Player p)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                while (p.Events.TryDequeue(out var e))
                    if (e.Kind == NetEventKind.MonsterKilled && e.MonsterId == monsterId) return e;
                await Task.Delay(20);
            }
            throw new TimeoutException("No kill event.");
        }
        Assert.True((await KillFor(alice)).Amount > 0);
        Assert.True((await KillFor(bob)).Amount > 0);      // Bob fought it too: full XP as well
    }

    // ── Non-combat actions (P4) ───────────────────────────────────────────────

    [Fact]
    public async Task Buying_FromAShopNpc_WorksNearby_ComesBackWithTheCharacter_AndIsRefusedFromAfar()
    {
        var p = await Connect("alice");
        Assert.True((await p.Enter("Aria")).Ok);

        // A shop NPC's room on the map; stand in the middle of its face with money to spend.
        var world = _realm.Services.GetRequiredService<World.WorldHost>();
        string npcId, itemId;
        int shopFace;
        lock (world.Gate)
        {
            var mesh = world.Sim.Mesh;
            (shopFace, var npc) = Enumerable.Range(0, mesh.Faces.Length)
                .SelectMany(f => (mesh.Faces[f].RoomId is int r ? Myria.Lib.Core.Services.RoomService.GetRoomById(r)?.NpcRefs : null)
                                 ?.Select(n => (f, n)) ?? [])
                .First(x => x.n.ItemRefs.Count > 0);
            npcId  = npc.Id;
            itemId = npc.ItemRefs[0].Id;
            var player = world.Sim.Players.Single();
            world.Sim.Teleport(player.Id, Centroid(mesh, shopFace));
            player.Character.Money.SetBalance(200_000);   // the purse holds 300,000
        }

        var bought = await p.Connection.InvokeAsync<ActionReply<NpcShopBuyResult>>(WorldHubNames.Buy, npcId, itemId, 1);
        Assert.True(bought.Result.Success, bought.Result.Reason);
        var after = CharacterJson.Deserialize(bought.CharacterJson!)!;
        Assert.Contains(after.Inventory.Items, i => string.Equals(i.Id, itemId, StringComparison.OrdinalIgnoreCase));

        // Far away (the face farthest from the shop): the realm refuses, and sends no character.
        lock (world.Gate)
        {
            var mesh = world.Sim.Mesh;
            var shop = Centroid(mesh, shopFace);
            int far = Enumerable.Range(0, mesh.Faces.Length).MaxBy(f => System.Numerics.Vector2.Distance(Centroid(mesh, f), shop));
            world.Sim.Teleport(world.Sim.Players.Single().Id, Centroid(mesh, far));
        }
        var refused = await p.Connection.InvokeAsync<ActionReply<NpcShopBuyResult>>(WorldHubNames.Buy, npcId, itemId, 1);
        Assert.Equal("npc_not_here", refused.Result.Reason);
        Assert.Null(refused.CharacterJson);
    }

    [Fact]
    public async Task AbandoningAQuest_RemovesItOnTheRealm_NotJustInTheClient()
    {
        var p = await Connect("alice");
        Assert.True((await p.Enter("Aria")).Ok);
        var world = _realm.Services.GetRequiredService<World.WorldHost>();
        string questId;
        lock (world.Gate)
        {
            var c = world.Sim.Players.Single().Character;
            var quest = Myria.Lib.Core.Services.Manager.QuestManager.GetAvailableForCharacter(c).First(q => !q.IsDynamic);
            questId = Myria.Lib.Core.Services.Manager.QuestManager.StartQuest(c, quest).Id;
        }

        var reply = await p.Connection.InvokeAsync<ActionReply<GameActionResult>>(WorldHubNames.AbandonQuest, questId);
        Assert.True(reply.Result.Success, reply.Result.Reason);
        Assert.DoesNotContain(CharacterJson.Deserialize(reply.CharacterJson!)!.ActiveQuests, q => q.Id == questId);
        lock (world.Gate) Assert.DoesNotContain(world.Sim.Players.Single().Character.ActiveQuests, q => q.Id == questId);

        var again = await p.Connection.InvokeAsync<ActionReply<GameActionResult>>(WorldHubNames.AbandonQuest, questId);
        Assert.Equal("not_active", again.Result.Reason);
        Assert.Null(again.CharacterJson);
    }

    [Fact]
    public async Task Actions_OutsideTheWorld_OrOnMissingItems_AreRefused()
    {
        var p = await Connect("alice");
        var outside = await p.Connection.InvokeAsync<ActionReply<EquipItemResult>>(WorldHubNames.Equip, new ItemRef("anything"), (string?)null);
        Assert.Equal(World.WorldHub.NotInWorld, outside.Result.Reason);

        await p.Enter("Aria");
        var missing = await p.Connection.InvokeAsync<ActionReply<EquipItemResult>>(WorldHubNames.Equip, new ItemRef("no_such_item"), (string?)null);
        Assert.Equal("item_not_found", missing.Result.Reason);
        var empty = await p.Connection.InvokeAsync<ActionReply<GameActionResult>>(WorldHubNames.Unequip, "Ring6");   // new characters wear a starting set, but one ring
        Assert.False(empty.Result.Success);
    }

    // ── Chat and parties (P4) ─────────────────────────────────────────────────

    /// <summary>Alice (Aria) and Bob (Brom) in the world, standing side by side.</summary>
    private async Task<(Player Alice, Player Bob)> TwoInTheWorld()
    {
        var (race, cls) = ValidPair();
        (await _realm.ClientFor("bob").PostAsJsonAsync("/api/characters",
            new CreateCharacterRequest { Name = "Brom", Race = race, Class = cls })).EnsureSuccessStatusCode();
        var alice = await Connect("alice");
        var bob   = await Connect("bob");
        Assert.True((await alice.Enter("Aria")).Ok);
        Assert.True((await bob.Enter("Brom")).Ok);
        var world = _realm.Services.GetRequiredService<World.WorldHost>();
        lock (world.Gate)
        {
            var players = world.Sim.Players.ToList();
            world.Sim.Teleport(players[1].Id, players[0].Position + new System.Numerics.Vector2(1f, 0f));
        }
        return (alice, bob);
    }

    private static async Task<T> Next<T>(ConcurrentQueue<T> queue, Func<T, bool> match)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            while (queue.TryDequeue(out var x))
                if (match(x)) return x;
            await Task.Delay(20);
        }
        throw new TimeoutException($"No matching {typeof(T).Name}.");
    }

    [Fact]
    public async Task PlayerShop_OpensInACity_IsStocked_Browsed_AndBoughtFrom_AndBothAreSaved()
    {
        var (alice, bob) = await TwoInTheWorld();
        var world = _realm.Services.GetRequiredService<World.WorldHost>();
        System.Numerics.Vector2 stall;
        lock (world.Gate)
        {
            var mesh = world.Sim.Mesh;
            bool IsCity(int f) => ShopRules.CanOpenIn(mesh.Faces[f].RoomId is int r ? Myria.Lib.Core.Services.RoomService.GetRoomById(r) : null);
            int wild = Enumerable.Range(0, mesh.Faces.Length).First(f => !IsCity(f));
            int city = Enumerable.Range(0, mesh.Faces.Length).First(IsCity);
            var players = world.Sim.Players.ToList();
            world.Sim.Teleport(players[0].Id, Centroid(mesh, wild));
            stall = Centroid(mesh, city);
            world.Sim.Teleport(players[1].Id, stall + new System.Numerics.Vector2(1f, 0f));
            var fangs = Myria.Lib.Core.Services.Builder.ItemFactory.CreateItem("beast_fang")!;
            fangs.StackSize = 5;
            players[0].Character.Inventory.AddItem(fangs, players[0].Character);
            players[1].Character.Money.SetBalance(10_000);
        }

        await alice.Connection.InvokeAsync(WorldHubNames.OpenShop);
        var refused = await NextChat(alice, l => l.Code == ChatCodes.ShopRefused);
        Assert.Equal(ShopRules.NotACity, refused.Args![0]);

        lock (world.Gate) world.Sim.Teleport(world.Sim.Players.First().Id, stall);
        await alice.Connection.InvokeAsync(WorldHubNames.OpenShop);
        Assert.True((await Next(alice.MyShops, s => s is not null))!.Open);
        await alice.Connection.InvokeAsync(WorldHubNames.DepositShopItem, new ItemRef("beast_fang"), 5);
        await Next(alice.MyShops, s => s is { Stock.Count: 1 });
        await alice.Connection.InvokeAsync(WorldHubNames.SetShopPrice, 0, "beast_fang", 100L);
        await Next(alice.MyShops, s => s is { Stock: [{ Price: 100 }] });

        await bob.NextSnapshot(s => s.Shops?.Any(x => x.Owner == "Aria") == true);
        await bob.Connection.InvokeAsync(WorldHubNames.BrowseShop, "aria");
        var view = await Next(bob.ShopViews, v => v is not null);
        Assert.Equal(new ShopLineState(0, "beast_fang", view!.Listings[0].Name, 5, 100), view.Listings.Single());

        await bob.Connection.InvokeAsync(WorldHubNames.BuyFromShop, "Aria", 0, "beast_fang", 2);
        Assert.Equal("200", (await NextChat(bob, l => l.Code == ChatCodes.ShopBought)).Args![2]);
        Assert.Equal("Brom", (await NextChat(alice, l => l.Code == ChatCodes.ShopSold)).Args![0]);
        await Next(bob.ShopViews, v => v is { Listings: [{ Quantity: 3 }] });

        // Both characters are stored at once: the stock left Aria's row, the gold Brom's.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            using var scope = _realm.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<Data.MonoRealmDbContext>();
            var aria = db.Characters.Single(c => c.Name == "Aria");
            var brom = CharacterJson.Deserialize(db.Characters.Single(c => c.Name == "Brom").Data)!;
            var shop = ShopRules.Deserialize(aria.Shop);
            if (shop?.Stock.SingleOrDefault()?.Item.StackSize == 3 && brom.Money.Balance.BronzeTotal == 9_800)
            {
                Assert.Equal(200, CharacterJson.Deserialize(aria.Data)!.Money.Balance.BronzeTotal);
                Assert.Equal(2, brom.Inventory.Items.Where(i => i.Id == "beast_fang").Sum(i => i.StackSize));
                break;
            }
            Assert.True(DateTime.UtcNow < deadline, "The sale was not saved.");
            await Task.Delay(50);
        }

        // Closing hands the stock back; Bob's window closes.
        await alice.Connection.InvokeAsync(WorldHubNames.CloseShop);
        await Next(alice.MyShops, s => s is null);
        await Next(bob.ShopViews, v => v is null);
    }

    [Fact]
    public async Task Guild_FoundInviteJoin_GuildChat_TagsInSnapshots_AndRanks()
    {
        var (alice, bob) = await TwoInTheWorld();
        await Next(alice.Guilds, i => i.Guild is null);                     // sent on entering

        await alice.Connection.InvokeAsync(WorldHubNames.CreateGuild, "irw", "Iron Wolves");
        Assert.Equal(["Iron Wolves", "IRW"], (await NextChat(alice, l => l.Code == ChatCodes.GuildCreated)).Args);
        await Next(alice.Guilds, i => i.Guild is { Tag: "IRW", MyRank: GuildRank.Leader });

        await bob.Connection.InvokeAsync(WorldHubNames.CreateGuild, "IRW", "Stone Bears");
        Assert.Equal(GuildReasons.TagTaken, (await NextChat(bob, l => l.Code == ChatCodes.GuildRefused)).Args![0]);

        await alice.Connection.InvokeAsync(WorldHubNames.InviteToGuild, "brom");
        var invited = await Next(bob.Guilds, i => i.Invites.Count == 1);
        Assert.Equal(("Iron Wolves", "IRW", "Aria"), (invited.Invites[0].GuildName, invited.Invites[0].Tag, invited.Invites[0].Inviter));
        await bob.Connection.InvokeAsync(WorldHubNames.AcceptGuildInvite, invited.Invites[0].Id);
        Assert.Equal("Brom", (await NextChat(alice, l => l.Code == ChatCodes.GuildJoined)).Args![0]);
        var roster = await Next(alice.Guilds, i => i.Guild?.Members.Count == 2);
        Assert.All(roster.Guild!.Members, m => Assert.True(m.Online));

        await bob.Connection.InvokeAsync(WorldHubNames.SendChat, ChatChannels.Guild, "for the wolves", null);
        var said = await NextChat(alice, l => l.Channel == ChatChannels.Guild);
        Assert.Equal(("Brom", "for the wolves"), (said.From, said.Text));
        await alice.NextSnapshot(s => s.Players.Any(p => p.Name == "Brom" && p.GuildTag == "IRW"));

        await alice.Connection.InvokeAsync(WorldHubNames.PromoteInGuild, "Brom");
        var promoted = await NextChat(bob, l => l.Code == ChatCodes.GuildRankChanged);
        Assert.Equal(["Brom", nameof(GuildRank.Elite)], promoted.Args);
        await alice.Connection.InvokeAsync(WorldHubNames.KickFromGuild, "Brom");
        Assert.Equal("Iron Wolves", (await NextChat(bob, l => l.Code == ChatCodes.GuildYouWereKicked)).Args![0]);
        await Next(bob.Guilds, i => i.Guild is null);
        await bob.Connection.InvokeAsync(WorldHubNames.SendChat, ChatChannels.Guild, "hello?", null);
        await NextChat(bob, l => l.Code == ChatCodes.NotInGuild);
    }

    [Fact]
    public async Task GuildHouse_BoughtInACity_HasADoor_MembersWalkIn_LockedRoomsStayShut_AndOut()
    {
        var (alice, bob) = await TwoInTheWorld();
        await alice.Connection.InvokeAsync(WorldHubNames.CreateGuild, "IRW", "Iron Wolves");
        await Next(alice.Guilds, i => i.Guild is not null);

        var world = _realm.Services.GetRequiredService<World.WorldHost>();
        var plots = Myria.Mono.Lib.Navigation.GuildPlots.From(world.Sim.Mesh);
        System.Numerics.Vector2 spot;
        int aliceId;
        lock (world.Gate)
        {
            var mesh = world.Sim.Mesh;
            int city = Enumerable.Range(0, plots.FirstFace).First(f => mesh.Faces[f].RoomId is int r
                && Myria.Lib.Core.Services.RoomService.GetRoomById(r) is { } room
                && Myria.Lib.Core.Services.Regestries.CityRegistry.GetCityByRoom(room) is not null);
            spot = Centroid(mesh, city);
            var alicePlayer = world.Sim.Players.First();
            aliceId = alicePlayer.Id;
            world.Sim.Teleport(aliceId, spot);
            world.Sim.Teleport(world.Sim.Players.Last().Id, spot + new System.Numerics.Vector2(1f, 0f));
            alicePlayer.Character.Money.SetBalance(250_000);
        }

        await alice.Connection.InvokeAsync(WorldHubNames.BuyGuildHouse);
        Assert.Equal(GuildReasons.NotEnoughInTreasury, (await NextChat(alice, l => l.Code == ChatCodes.GuildRefused)).Args![0]);
        await alice.Connection.InvokeAsync(WorldHubNames.DonateToGuild, 200_000L);
        await NextChat(alice, l => l.Code == ChatCodes.GuildDonated);
        await alice.Connection.InvokeAsync(WorldHubNames.BuyGuildHouse);
        await NextChat(alice, l => l.Code == ChatCodes.GuildHallAcquired);
        var withHall = await Next(alice.Guilds, i => i.Guild?.Hall is not null);
        Assert.Equal(0, withHall.Guild!.Treasury);
        await bob.NextSnapshot(s => s.GuildDoors?.Any(d => d.Tag == "IRW") == true);   // everyone sees the door

        await bob.Connection.InvokeAsync(WorldHubNames.EnterGuildHall);                 // not a member
        Assert.Equal(GuildReasons.NoProperty, (await NextChat(bob, l => l.Code == ChatCodes.GuildRefused)).Args![0]);

        await alice.Connection.InvokeAsync(WorldHubNames.EnterGuildHall);
        var inside = await alice.NextSnapshot(s => plots.RoomAt(s.Self.Face) is not null);
        var plot = plots.RoomAt(inside.Self.Face)!.Value.Plot;
        Assert.Contains(plots.FaceOf(plot, GuildRoomType.Deposit), inside.LockedFaces!);   // not built yet
        Assert.DoesNotContain(plots.FaceOf(plot, GuildRoomType.GatheringPlace), inside.LockedFaces!);

        lock (world.Gate) world.Sim.Teleport(aliceId, plots.ExitDoor(plot));
        await alice.Connection.InvokeAsync(WorldHubNames.LeaveGuildHall);
        var outside = await alice.NextSnapshot(s => plots.RoomAt(s.Self.Face) is null);
        Assert.True(System.Numerics.Vector2.Distance(new(outside.Self.X, outside.Self.Z), spot) < 0.5f);
    }

    [Fact]
    public async Task Friends_RequestAccept_ShowOnline_AndABlockStopsWhispersInvitesAndTrades()
    {
        var (alice, bob) = await TwoInTheWorld();
        await alice.Connection.InvokeAsync(WorldHubNames.RequestFriend, "brom");
        Assert.Equal("Aria", (await NextChat(bob, l => l.Code == ChatCodes.FriendRequested)).Args![0]);
        await Next(bob.Friends, f => f.Incoming.Contains("Aria"));
        await bob.Connection.InvokeAsync(WorldHubNames.AcceptFriend, "Aria");
        await NextChat(alice, l => l.Code == ChatCodes.FriendAdded);
        var list = await Next(alice.Friends, f => f.Friends.Count == 1);
        Assert.True(list.Friends[0] is { Name: "Brom", Online: true, Place: not null });

        await alice.Connection.InvokeAsync(WorldHubNames.BlockCharacter, "Brom");
        await Next(alice.Friends, f => f.Blocked.Contains("Brom") && f.Friends.Count == 0);
        await bob.Connection.InvokeAsync(WorldHubNames.SendChat, ChatChannels.Whisper, "hello?", "Aria");
        Assert.Equal("Aria", (await NextChat(bob, l => l.Code == ChatCodes.CantMessage)).Args![0]);

        await bob.Connection.InvokeAsync(WorldHubNames.InviteToParty, "Aria");
        await NextChat(bob, l => l.Code == ChatCodes.InviteSent);        // looks sent ...
        await bob.Connection.InvokeAsync(WorldHubNames.ProposeTrade, "Aria");
        await NextChat(bob, l => l.Code == ChatCodes.TradeInviteSent);
        await Task.Delay(300);
        Assert.Empty(alice.Invites);                                      // ... and never arrives
        Assert.Empty(alice.TradeInvites);
        Assert.DoesNotContain(alice.Chat, l => l.Channel == ChatChannels.Whisper);
    }

    private static async Task<ChatLine> NextChat(Player p, Func<ChatLine, bool> match)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            while (p.Chat.TryDequeue(out var line))
                if (match(line)) return line;
            await Task.Delay(20);
        }
        throw new TimeoutException("No matching chat line.");
    }

    [Fact]
    public async Task Chat_Say_AndWhisper_ReachTheRightPlayers()
    {
        var (alice, bob) = await TwoInTheWorld();

        await alice.Connection.InvokeAsync(WorldHubNames.SendChat, ChatChannels.Say, "  hello\nthere ", null);
        var heard = await NextChat(bob, l => l.Channel == ChatChannels.Say);
        Assert.Equal(("Aria", "hellothere"), (heard.From, heard.Text));      // control characters dropped
        await NextChat(alice, l => l.Channel == ChatChannels.Say);           // the speaker sees it too

        await bob.Connection.InvokeAsync(WorldHubNames.SendChat, ChatChannels.Whisper, "psst", "aria");
        var whisper = await NextChat(alice, l => l.Channel == ChatChannels.Whisper);
        Assert.Equal(("Brom", "psst", (string?)null), (whisper.From, whisper.Text, whisper.To));
        Assert.Equal("Aria", (await NextChat(bob, l => l.Channel == ChatChannels.Whisper)).To);

        await bob.Connection.InvokeAsync(WorldHubNames.SendChat, ChatChannels.Whisper, "hi", "Nobody");
        Assert.Equal(ChatCodes.NotOnline, (await NextChat(bob, l => l.Channel == ChatChannels.System)).Code);
    }

    [Fact]
    public async Task Chat_TooManyMessages_AreRefused()
    {
        var (alice, _) = await TwoInTheWorld();
        for (int i = 0; i <= World.WorldHost.ChatBurst; i++)
            await alice.Connection.InvokeAsync(WorldHubNames.SendChat, ChatChannels.Global, $"spam {i}", null);
        Assert.Equal(ChatCodes.TooFast, (await NextChat(alice, l => l.Channel == ChatChannels.System)).Code);
    }

    [Fact]
    public async Task Party_InviteAccept_ShowsInSnapshots_PartyChat_AndBreaksUpWhenOneLeaves()
    {
        var (alice, bob) = await TwoInTheWorld();

        await alice.Connection.InvokeAsync(WorldHubNames.InviteToParty, "brom");
        var deadline = DateTime.UtcNow.AddSeconds(5);
        string? from = null;
        while (from is null && DateTime.UtcNow < deadline) { bob.Invites.TryDequeue(out from); await Task.Delay(20); }
        Assert.Equal("Aria", from);

        await bob.Connection.InvokeAsync(WorldHubNames.AcceptPartyInvite);
        Assert.Equal("Brom", (await NextChat(alice, l => l.Code == ChatCodes.Joined)).Args![0]);
        var snap = await alice.NextSnapshot(s => s.Party is { Members.Count: 2 });
        Assert.Equal("Aria", snap.Party!.Leader);
        Assert.Contains(snap.Party.Members, m => m.Name == "Brom" && m.Near && m.Hp > 0);

        await alice.Connection.InvokeAsync(WorldHubNames.SetLootMaster, "brom");
        Assert.Equal("Brom", (await NextChat(bob, l => l.Code == ChatCodes.LootMasterSet)).Args![0]);
        await bob.NextSnapshot(s => s.Party is { LootMaster: "Brom" });

        await alice.Connection.InvokeAsync(WorldHubNames.SendChat, ChatChannels.Party, "pull the boar", null);
        Assert.Equal("pull the boar", (await NextChat(bob, l => l.Channel == ChatChannels.Party)).Text);

        await bob.Connection.InvokeAsync(WorldHubNames.LeaveWorld);
        Assert.Equal(ChatCodes.Disbanded, (await NextChat(alice, l => l.Code == ChatCodes.Disbanded)).Code);
        await alice.NextSnapshot(s => s.Party is null);
    }

    // ── Trading (MP5) ─────────────────────────────────────────────────────────

    /// <summary>Alice proposes, Bob accepts: both have the trade window open.</summary>
    private async Task<(Player Alice, Player Bob)> Trading()
    {
        var (alice, bob) = await TwoInTheWorld();
        await alice.Connection.InvokeAsync(WorldHubNames.ProposeTrade, "brom");
        Assert.Equal("Brom", (await NextChat(alice, l => l.Code == ChatCodes.TradeInviteSent)).Args![0]);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        string? from = null;
        while (from is null && DateTime.UtcNow < deadline) { bob.TradeInvites.TryDequeue(out from); await Task.Delay(20); }
        Assert.Equal("Aria", from);
        await bob.Connection.InvokeAsync(WorldHubNames.AcceptTrade);
        Assert.Equal("Brom", (await alice.NextTrade(t => t is not null))!.Partner);
        Assert.Equal("Aria", (await bob.NextTrade(t => t is not null))!.Partner);
        return (alice, bob);
    }

    private T InWorld<T>(string name, Func<Character, T> read)
    {
        var world = _realm.Services.GetRequiredService<World.WorldHost>();
        lock (world.Gate) return read(world.Sim.Players.Single(p => p.Character.Name == name).Character);
    }

    [Fact]
    public async Task Trade_UpgradedSwordAndCoins_ChangeHands_BothAreSaved()
    {
        var (alice, bob) = await Trading();
        InWorld("Aria", c =>
        {
            var sword = (Myria.Lib.Core.Entities.Items.EquipmentItem)Myria.Lib.Core.Services.Builder.ItemFactory.CreateItem("iron_sword")!;
            sword.UpgradeLevel = 3;
            c.Inventory.Items.Clear();
            c.Inventory.AddItem(sword, c);
            c.Money.SetBalance(5_000);
            return 0;
        });
        long bobCoins = InWorld("Brom", c => c.Money.Balance.BronzeTotal);

        await alice.Connection.InvokeAsync(WorldHubNames.OfferTradeItem, new ItemRef("iron_sword", 0), 1);
        await alice.Connection.InvokeAsync(WorldHubNames.SetTradeGold, 2_000L);
        var seen = await bob.NextTrade(t => t is { TheirGold: 2_000 });
        Assert.Equal(3, Assert.Single(seen!.Theirs).UpgradeLevel);

        // Ready marks clear when an offer changes.
        await bob.Connection.InvokeAsync(WorldHubNames.ReadyTrade);
        await alice.NextTrade(t => t is { TheyAreReady: true });
        await alice.Connection.InvokeAsync(WorldHubNames.SetTradeGold, 1_000L);
        await alice.NextTrade(t => t is { TheyAreReady: false, MyGold: 1_000 });

        await bob.Connection.InvokeAsync(WorldHubNames.ReadyTrade);
        await alice.Connection.InvokeAsync(WorldHubNames.ReadyTrade);
        Assert.Equal("Brom", (await NextChat(alice, l => l.Code == ChatCodes.TradeDone)).Args![0]);
        Assert.Null(await bob.NextTrade(t => t is null));

        Assert.Equal(4_000, InWorld("Aria", c => c.Money.Balance.BronzeTotal));
        Assert.Equal(bobCoins + 1_000, InWorld("Brom", c => c.Money.Balance.BronzeTotal));
        Assert.Equal(3, InWorld("Brom", c => c.Inventory.Items.OfType<Myria.Lib.Core.Entities.Items.EquipmentItem>().Single(i => i.Id == "iron_sword").UpgradeLevel));

        using var scope = _realm.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<CharacterStore>().LoadForWorldAsync("bob", "Brom");
        var saved = Myria.Mono.Lib.Characters.CharacterJson.Deserialize(stored!.Json)!;
        Assert.Contains(saved.Inventory.Items, i => i is Myria.Lib.Core.Entities.Items.EquipmentItem { Id: "iron_sword", UpgradeLevel: 3 });
        Assert.Equal(bobCoins + 1_000, saved.Money.Balance.BronzeTotal);
    }

    [Fact]
    public async Task Trade_TooFarApart_OrAPartnerLeaving_EndsIt()
    {
        var (alice, bob) = await TwoInTheWorld();
        var world = _realm.Services.GetRequiredService<World.WorldHost>();
        lock (world.Gate)
        {
            var players = world.Sim.Players.ToList();
            world.Sim.Teleport(players[1].Id, players[0].Position + new System.Numerics.Vector2(World.WorldHost.TradeRange + 5f, 0f));
        }
        await alice.Connection.InvokeAsync(WorldHubNames.ProposeTrade, "Brom");
        Assert.Equal(ChatCodes.TradeTooFar, (await NextChat(alice, l => l.Code is ChatCodes.TradeTooFar or ChatCodes.TradeInviteSent)).Code);

        lock (world.Gate)
        {
            var players = world.Sim.Players.ToList();
            world.Sim.Teleport(players[1].Id, players[0].Position + new System.Numerics.Vector2(1f, 0f));
        }
        await alice.Connection.InvokeAsync(WorldHubNames.ProposeTrade, "Brom");
        await NextChat(alice, l => l.Code == ChatCodes.TradeInviteSent);
        await bob.Connection.InvokeAsync(WorldHubNames.AcceptTrade);
        await alice.NextTrade(t => t is not null);

        await bob.Connection.InvokeAsync(WorldHubNames.LeaveWorld);
        Assert.Equal("Brom", (await NextChat(alice, l => l.Code == ChatCodes.TradeCancelled)).Args![0]);
        Assert.Null(await alice.NextTrade(t => t is null));
    }

    [Fact]
    public async Task Trade_OfferingWhatYouDontHave_IsRefused()
    {
        var (alice, _) = await Trading();
        await alice.Connection.InvokeAsync(WorldHubNames.OfferTradeItem, new ItemRef("no_such_item", 0), 1);
        Assert.Equal(TradeRules.NotOwned, (await NextChat(alice, l => l.Code == ChatCodes.TradeRefused)).Args![0]);
        await alice.Connection.InvokeAsync(WorldHubNames.SetTradeGold, 999_999_999L);
        Assert.Equal(TradeRules.GoldNotOwned, (await NextChat(alice, l => l.Code == ChatCodes.TradeRefused)).Args![0]);
    }

    private static System.Numerics.Vector2 Centroid(Myria.Mono.Lib.Navigation.NavMesh mesh, int face)
    {
        var idx = mesh.Faces[face].VertexIndices;
        var sum = System.Numerics.Vector2.Zero;
        foreach (int i in idx) sum += mesh.Vertices[i];
        return sum / idx.Length;
    }

    // ── Operator API ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Admin_SeesWhoIsOnline_AndCanKickThem()
    {
        var p = await Connect("alice");
        await p.Enter("Aria");
        var admin = _realm.AdminClient();

        var online = await admin.GetFromJsonAsync<List<OnlinePlayer>>("/api/admin/online");
        Assert.Equal([new OnlinePlayer("alice", "Aria")], online);

        var kick = await admin.PostAsync("/api/admin/accounts/alice/kick", null);
        using (var doc = JsonDocument.Parse(await kick.Content.ReadAsStringAsync()))
            Assert.True(doc.RootElement.GetProperty("kicked").GetBoolean());

        Assert.Equal(KickReasons.Kicked, await p.Kicked.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, await PlayerCount());
        Assert.Empty((await admin.GetFromJsonAsync<List<OnlinePlayer>>("/api/admin/online"))!);
    }

    [Fact]
    public async Task Admin_BanningTheAccount_KicksIt_AndItCantReconnect()
    {
        var p = await Connect("alice");
        await p.Enter("Aria");

        var ban = await _realm.AdminClient().PutAsJsonAsync("/api/admin/accounts/alice/ban", new BanRequest { Reason = "test" });
        using (var doc = JsonDocument.Parse(await ban.Content.ReadAsStringAsync()))
            Assert.True(doc.RootElement.GetProperty("kicked").GetBoolean());
        Assert.Equal(KickReasons.Banned, await p.Kicked.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        // The hub refuses the banned account at connect (the connection is aborted right away).
        var again = await Connect("alice");
        await Assert.ThrowsAnyAsync<Exception>(() => again.Enter("Aria"));
    }
}
