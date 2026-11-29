using System.Diagnostics;
using System.Numerics;
using Microsoft.AspNetCore.SignalR;
using Myria.Lib.Core.Entities.Characters;
using Myria.Lib.Core.Services;
using Myria.Mono.Lib.Actions;
using Myria.Mono.Lib.Characters;
using Myria.Mono.Lib.Navigation;
using Myria.Mono.Lib.Net;
using Myria.Mono.Lib.Simulation;
using Myria.Mono.Lib.Spawning;
using Myria.Mono.Lib.Trading;
using Myria.Server.MonoRealm.Services;

namespace Myria.Server.MonoRealm.World;

/// <summary>
/// The realm's world (P2, option A): one authoritative <see cref="WorldSim"/> (Myria.Mono.Lib, the
/// same simulation offline Mono runs in-process), ticked <see cref="TickRate"/> times a second.
/// Players' intents arrive through <see cref="WorldHub"/>; every <see cref="SnapshotEvery"/> ticks
/// each player gets a <see cref="WorldSnapshot"/> of its face, events go out as they happen, and the
/// character itself is sent again whenever play changed it (kills, deaths). Characters are saved
/// every <see cref="SaveInterval"/> and when their player leaves.
///
/// The world never pauses (user decision 2026-11-28): menus or a dead player don't stop it.
/// One lock guards the sim; hub calls and the tick take it briefly, network sends and database
/// writes happen outside it.
/// </summary>
public sealed partial class WorldHost : BackgroundService
{
    public const int   TickRate      = 20;
    public const int   SnapshotEvery = 2;                // 10 snapshots a second
    public const float TickSeconds   = 1f / TickRate;
    public static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly NavMesh _mesh;
    private readonly WorldSim _sim;
    private readonly WorldClock _clock = new();
    private readonly Dictionary<int, Session> _sessions = new();
    private readonly Dictionary<string, Session> _byConnection = new();
    private int  _nextPlayerId;
    private long _tick;

    private readonly IHubContext<WorldHub> _hub;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<WorldHost> _log;

    public WorldHost(IHubContext<WorldHub> hub, IServiceScopeFactory scopes, ILogger<WorldHost> log)
    {
        _hub    = hub;
        _scopes = scopes;
        _log    = log;
        _mesh   = WorldData.LoadNavMesh();
        var layout = SpawnZoneLayout.Build(_mesh, roomId => RoomService.GetRoomById(roomId) is { Monsters.Count: > 0 });
        _sim = new WorldSim(_mesh, layout,
            roomById: RoomService.GetRoomById,
            canEnter: (c, room) => RoomService.CanEnterRoom(room, c),
            isNight:  () => _clock.IsNight,
            waypoints: Waypoints.Build(_mesh));
        _npcReach = new NpcReach(_mesh, RoomService.GetRoomById);
        _plots = GuildPlots.From(_mesh);
        _sim.CanEnterFace = MayEnterFace;   // guild interiors (MP7 slice 3); called under the lock
    }

    private readonly GuildPlots _plots;

    private readonly NpcReach _npcReach;

    /// <summary>For tests: the simulation and its lock.</summary>
    internal WorldSim Sim => _sim;
    internal object Gate => _gate;

    // ── Players ───────────────────────────────────────────────────────────────

    private sealed class Session(int playerId, string connectionId, string user, string name, HubCallerContext context)
    {
        public int    PlayerId     { get; } = playerId;
        public string ConnectionId { get; } = connectionId;
        public string User         { get; } = user;
        public string Name         { get; } = name;
        public HubCallerContext Context { get; } = context;
        public int    LastInputSeq;
        public DateTime NextSave = DateTime.UtcNow + SaveInterval;
        public readonly List<NetEvent> Outbox = new();
        public bool   CharacterChanged;
        /// <summary>When the last chat messages were sent (rate limit).</summary>
        public readonly Queue<DateTime> ChatTimes = new();
        /// <summary>The player's shop (MP6), stored with its character; null: none.</summary>
        public PlayerShop? Shop;
        /// <summary>The own shop's state must go out to the owner.</summary>
        public bool ShopChanged;
        /// <summary>Whether buyers saw the shop, and whether as a remote one, at the last tick.</summary>
        public (bool Open, bool Remote) ShopShown;
        /// <summary>The character's database id (guilds refer to it).</summary>
        public int CharacterId;
        /// <summary>The character's guild (MP7), kept in step with the database; null: none.</summary>
        public GuildMembership? Guild;
        /// <summary>Characters that block this one (MP8): its whispers, invites and trades don't reach them.</summary>
        public readonly HashSet<int> BlockedBy = new();
    }

    /// <summary>Who is in the world right now (the operator API's online list).</summary>
    public IReadOnlyList<(string User, string Character, int? RoomId)> Online()
    {
        lock (_gate)
            return _sessions.Values.Select(s =>
            {
                var p = _sim.GetPlayer(s.PlayerId);
                int? room = p is { Face: >= 0 } ? _mesh.Faces[p.Face].RoomId : null;
                return (s.User, s.Name, room);
            }).ToList();
    }

    public int PlayerCount { get { lock (_gate) return _sessions.Count; } }

    /// <summary>Puts the account's character into the world. One character per account at a time.</summary>
    public async Task<EnterWorldResult> EnterAsync(HubCallerContext context, string user, string characterName)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<CharacterStore>();
        var bans  = scope.ServiceProvider.GetRequiredService<BanService>();
        var guilds = scope.ServiceProvider.GetRequiredService<GuildStore>();

        if (await bans.GetActiveCharacterBanAsync(user, characterName) is not null)
            return EnterWorldResult.Fail(EnterWorldErrors.Banned);
        if (await store.LoadForWorldAsync(user, characterName) is not { } stored
            || CharacterJson.Deserialize(stored.Json) is not { } character)
            return EnterWorldResult.Fail(EnterWorldErrors.NotFound);
        var membership = await guilds.MembershipAsync(stored.Id);
        await EnsureHallsAsync();

        EnterWorldResult entered;
        lock (_gate)
        {
            if (_sessions.Values.Any(s => s.User == user))
                return EnterWorldResult.Fail(EnterWorldErrors.AlreadyInWorld);

            Vector2? saved = stored.X is { } x && stored.Z is { } z ? new Vector2(x, z) : null;
            var start = SpawnLocator.ResolveStart(_mesh, saved, character.CurrentRoomId, CanEnterRoom(character));

            var session = new Session(++_nextPlayerId, context.ConnectionId, user, stored.Name, context);
            session.Shop = ShopRules.Deserialize(stored.Shop);
            session.CharacterId = stored.Id;
            session.ShopChanged = session.Shop is not null;
            var player = _sim.AddPlayer(session.PlayerId, character, start, stored.Waypoints, stored.Faces);
            _sessions[session.PlayerId] = session;
            _byConnection[context.ConnectionId] = session;
            SetGuild(session, membership);
            _log.LogInformation("{User} entered the world as {Character}", user, stored.Name);
            entered = new EnterWorldResult(true, null, CharacterJson.Serialize(character), start.X, start.Y, _clock.TimeOfDay,
                                           player.VisitedFaces.Order().ToList());
        }
        await GuildPresenceAsync(stored.Id, membership?.GuildId, entering: true);
        Session? entering;
        lock (_gate) _byConnection.TryGetValue(context.ConnectionId, out entering);
        if (entering is not null) await FriendPresenceAsync(entering, entering: true);
        return entered;
    }

    /// <summary>Removes the connection's character from the world and saves it.</summary>
    public async Task LeaveAsync(string connectionId)
    {
        WorldSave? save;
        string? user;
        List<Send> exitNotices;
        (int CharacterId, int? GuildId) guild;
        Session? leaving;
        lock (_gate)
        {
            if (!_byConnection.Remove(connectionId, out var session)) return;
            exitNotices = LeavePartyOnExit(session);
            exitNotices.AddRange(LeaveTradeOnExit(session));
            exitNotices.AddRange(LeaveShopOnExit(session));
            _sessions.Remove(session.PlayerId);
            save = SaveOf(session);
            user = session.User;
            guild = (session.CharacterId, session.Guild?.GuildId);
            leaving = session;
            _sim.RemovePlayer(session.PlayerId);
            _log.LogInformation("{User} left the world ({Character})", session.User, session.Name);
        }
        await DispatchAsync(exitNotices);
        if (save is not null) await SaveAsync(user, save);
        if (guild.GuildId is not null) await GuildPresenceAsync(guild.CharacterId, guild.GuildId, entering: false);
        await FriendPresenceAsync(leaving, entering: false);
    }

    /// <summary>Throws the account's character out of the world (operator kick, account deletion or
    /// rename). True if it was in the world.</summary>
    public async Task<bool> KickAsync(string user, string reason)
    {
        string? connectionId;
        HubCallerContext? context;
        lock (_gate)
        {
            var session = _sessions.Values.FirstOrDefault(s => s.User == user);
            connectionId = session?.ConnectionId;
            context      = session?.Context;
        }
        if (connectionId is null) return false;

        try { await _hub.Clients.Client(connectionId).SendAsync(WorldHubNames.Kicked, reason); }
        catch (Exception ex) { _log.LogDebug(ex, "Kick notice to {User} failed", user); }
        await LeaveAsync(connectionId);
        context?.Abort();
        return true;
    }

    /// <summary>Runs an intent for the connection's player under the world's lock (ignored if the
    /// connection isn't in the world: then <paramref name="notInWorld"/>).</summary>
    public T With<T>(string connectionId, T notInWorld, Func<WorldSim, int, T> intent)
    {
        lock (_gate)
            return _byConnection.TryGetValue(connectionId, out var s) ? intent(_sim, s.PlayerId) : notInWorld;
    }

    public void Input(string connectionId, InputMessage input)
    {
        var dir = new Vector2(input.DirX, input.DirZ);
        if (!float.IsFinite(dir.X) || !float.IsFinite(dir.Y)) return;
        lock (_gate)
        {
            if (!_byConnection.TryGetValue(connectionId, out var s)) return;
            if (input.Seq <= s.LastInputSeq) return;        // stale or replayed
            s.LastInputSeq = input.Seq;
            _sim.SetMoveDirection(s.PlayerId, dir);         // normalized by the sim
        }
    }

    /// <summary>After a successful action, the character is saved within this time (purchases,
    /// crafts and quest rewards are worth not losing to a crash).</summary>
    public static readonly TimeSpan ActionSaveDelay = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Runs a non-combat action (P4) on the connection's character with the shared rules
    /// (<see cref="CharacterActions"/>, the same ones offline Mono runs), under the world's lock. The
    /// realm's own answers to the rules' questions: the room is the player's face's, "is the NPC
    /// here" is <see cref="NpcReach"/>, combat is a monster after the player. On success the reply
    /// carries the changed character, and a save follows within <see cref="ActionSaveDelay"/>.
    /// </summary>
    /// <param name="rookie">What a success earned or cost, for a guild rookie's job XP bonus and
    /// its guild's commission (job id, job XP, bronze spent).</param>
    public ActionReply<T> Act<T>(string connectionId, T notInWorld, Func<CharacterActions, T> action, Func<T, bool> succeeded,
                                 Func<T, (string? JobId, long JobXp, long Spent)>? rookie = null)
        => ActOn(connectionId, notInWorld, p => action(new CharacterActions(p.Character,
                currentRoomId: () => _sim.RoomOf(p.Id),
                isNpcHere:     npcId => _npcReach.IsNear(npcId, p.Position),
                isInCombat:    () => _sim.IsInCombat(p.Id))), succeeded,
                rookie is null ? null : (s, p, r) => { var (job, xp, spent) = rookie(r); RookieGains(s, p, job, xp, spent); });

    /// <summary>Picks up the player's loot within reach (P4; the sim's rule, offline's too).</summary>
    public ActionReply<PickupResult> PickUpLoot(string connectionId)
        => ActOn(connectionId, PickupResult.Nothing, p => _sim.PickUpLoot(p.Id), r => r.PickedUp.Count > 0);

    private ActionReply<T> ActOn<T>(string connectionId, T notInWorld, Func<SimPlayer, T> action, Func<T, bool> succeeded,
                                    Action<Session, SimPlayer, T>? after = null)
    {
        lock (_gate)
        {
            if (!_byConnection.TryGetValue(connectionId, out var s) || _sim.GetPlayer(s.PlayerId) is not { } p)
                return new ActionReply<T>(notInWorld, null);

            var result = action(p);
            if (!succeeded(result)) return new ActionReply<T>(result, null);
            after?.Invoke(s, p, result);

            var soon = DateTime.UtcNow + ActionSaveDelay;
            if (s.NextSave > soon) s.NextSave = soon;
            return new ActionReply<T>(result, CharacterJson.Serialize(p.Character));
        }
    }

    /// <summary>Respawns a dead player at the nearest waypoint it has discovered (the realm's
    /// record, so it can be trusted), else the world origin.</summary>
    public void Respawn(string connectionId)
    {
        lock (_gate)
        {
            if (!_byConnection.TryGetValue(connectionId, out var s)) return;
            if (_sim.GetPlayer(s.PlayerId) is not { IsDead: true }) return;
            _sim.RespawnAtNearestWaypoint(s.PlayerId);
            s.CharacterChanged = true;
        }
    }

    private static Func<int?, bool> CanEnterRoom(Character c) => roomId =>
        roomId is not int id || RoomService.GetRoomById(id) is not { } room || RoomService.CanEnterRoom(room, c);

    // ── Tick ──────────────────────────────────────────────────────────────────

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(TickSeconds));
        var clock = Stopwatch.StartNew();
        double last = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                // Real elapsed time, capped so a stall doesn't teleport everything.
                double now = clock.Elapsed.TotalSeconds;
                float dt = (float)Math.Min(now - last, 0.25);
                last = now;
                try { await StepAsync(dt); }
                catch (Exception ex) { _log.LogError(ex, "World tick failed"); }
            }
        }
        catch (OperationCanceledException) { }
        await SaveEveryoneAsync();
    }

    /// <summary>One tick: advance the world, then send and save outside the lock.</summary>
    internal async Task StepAsync(float dt)
    {
        var sends = new List<(string Connection, string Method, object? Payload)>();
        var saves = new List<(string User, WorldSave Save)>();

        lock (_gate)
        {
            _tick++;
            _clock.Advance(dt);
            _sim.Tick(dt);

            foreach (var e in _sim.DrainEvents())
            {
                if (!_sessions.TryGetValue(e.PlayerId, out var s)) continue;
                if (WorldMessages.Event(e) is { } net) s.Outbox.Add(net);
                if (WorldMessages.ChangesCharacter(e)) s.CharacterChanged = true;
                if (WorldMessages.WorthSaving(e)) s.NextSave = DateTime.MinValue;   // save this tick
            }

            TickShops(sends);
            TickGuildHalls(sends);

            bool snapshotTick = _tick % SnapshotEvery == 0;
            var now = DateTime.UtcNow;
            foreach (var s in _sessions.Values)
            {
                if (_sim.GetPlayer(s.PlayerId) is not { } p) continue;
                if (s.Outbox.Count > 0)
                {
                    sends.Add((s.ConnectionId, WorldHubNames.Events, s.Outbox.ToArray()));
                    s.Outbox.Clear();
                }
                if (s.CharacterChanged)
                {
                    sends.Add((s.ConnectionId, WorldHubNames.Character, CharacterJson.Serialize(p.Character)));
                    s.CharacterChanged = false;
                }
                if (snapshotTick)
                    sends.Add((s.ConnectionId, WorldHubNames.Snapshot, SnapshotFor(s, p)));
                if (now >= s.NextSave && SaveOf(s) is { } save)
                {
                    saves.Add((s.User, save));
                    s.NextSave = now + SaveInterval;
                }
            }
        }

        foreach (var (connection, method, payload) in sends)
        {
            try { await _hub.Clients.Client(connection).SendAsync(method, payload); }
            catch (Exception ex) { _log.LogDebug(ex, "Send {Method} failed", method); }
        }
        foreach (var (user, save) in saves) await SaveAsync(user, save);
    }

    /// <summary>The player's snapshot with what the realm adds to the sim's: party, shop stalls and
    /// the others' guild tags. Under the lock.</summary>
    private WorldSnapshot SnapshotFor(Session s, Myria.Mono.Lib.Simulation.SimPlayer p)
    {
        var snap = WorldMessages.Snapshot(_sim, p, _tick, _clock.TimeOfDay, s.LastInputSeq);
        return snap with
        {
            Party   = PartyStateFor(p),
            Shops   = ShopsNear(p),
            GuildDoors  = DoorsNear(p),
            LockedFaces = LockedFacesFor(p),
            Players = snap.Players.Select(o => GuildTagOf(o.Id) is { } tag ? o with { GuildTag = tag } : o).ToList(),
        };
    }

    /// <summary>The session's character as it should be stored (serialized under the lock).</summary>
    private WorldSave? SaveOf(Session s)
    {
        if (_sim.GetPlayer(s.PlayerId) is not { } p) return null;
        var c = p.Character;
        var at = StoredPosition(p);
        return new WorldSave(s.Name, c.Race, c.Class, c.Level, CharacterJson.Serialize(c), at.X, at.Y,
                             p.DiscoveredWaypoints.ToList(), p.VisitedFaces.ToList(),
                             s.Shop is { } shop ? ShopRules.Serialize(shop) : null);
    }

    private async Task SaveAsync(string user, WorldSave save)
    {
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<CharacterStore>();
            if (!await store.SaveFromWorldAsync(user, save))
                _log.LogWarning("Could not save {Character} of {User}: it no longer exists", save.Name, user);
        }
        catch (Exception ex) { _log.LogError(ex, "Saving {Character} of {User} failed", save.Name, user); }
    }

    private async Task SaveEveryoneAsync()
    {
        List<(string User, WorldSave Save)> saves;
        lock (_gate)
            saves = _sessions.Values.Select(s => (s.User, Save: SaveOf(s)))
                                    .Where(x => x.Save is not null)
                                    .Select(x => (x.User, x.Save!)).ToList();
        foreach (var (user, save) in saves) await SaveAsync(user, save);
    }
}
