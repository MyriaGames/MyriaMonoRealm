using System.Numerics;
using Myria.Mono.Lib.Actions;
using Myria.Mono.Lib.Characters;
using Myria.Mono.Lib.Net;
using Myria.Mono.Lib.Trading;
using Myria.Server.MonoRealm.Services;

namespace Myria.Server.MonoRealm.World;

// Trading (MP5): the classic realm's flow (propose, accept, offer, both ready, swap) with Mono.Lib's
// TradeRules. Everything runs under the world's lock, so nothing can change between "both ready"
// and the swap, and a trade can't run twice; both characters are saved right after it.
public sealed partial class WorldHost
{
    /// <summary>How close two players must stand to trade (proposing, accepting, completing).</summary>
    public const float TradeRange = 15f;
    public static readonly TimeSpan TradeInviteLifetime = TimeSpan.FromSeconds(60);

    private sealed class TradeSession(int a, int b)
    {
        public int A { get; } = a;
        public int B { get; } = b;
        public TradeOffer OfferA { get; } = new();
        public TradeOffer OfferB { get; } = new();
        public bool ReadyA { get; set; }
        public bool ReadyB { get; set; }

        public int PartnerOf(int id) => id == A ? B : A;
        public TradeOffer OfferOf(int id) => id == A ? OfferA : OfferB;
        public void Changed() { ReadyA = false; ReadyB = false; }
    }

    /// <summary>Open proposals: target player id → (proposer id, expiry).</summary>
    private readonly Dictionary<int, (int From, DateTime Expires)> _tradeInvites = new();
    /// <summary>Running trades, under both players' ids.</summary>
    private readonly Dictionary<int, TradeSession> _trades = new();

    public Task ProposeTradeAsync(string connectionId, string targetName) => TradeAsync(connectionId, (s, sends) =>
    {
        if (ByName(targetName) is not { } to) { sends.Add(Notice(s, ChatCodes.NotOnline, targetName?.Trim() ?? "")); return; }
        if (to == s)                          { sends.Add(Notice(s, ChatCodes.CantTargetSelf)); return; }
        if (_trades.ContainsKey(s.PlayerId))  { sends.Add(Notice(s, ChatCodes.TradeSelfBusy)); return; }
        if (_trades.ContainsKey(to.PlayerId)) { sends.Add(Notice(s, ChatCodes.TradeBusy, to.Name)); return; }
        if (!InTradeRange(s, to))             { sends.Add(Notice(s, ChatCodes.TradeTooFar, to.Name)); return; }
        // MP8: a proposal to someone who blocks you looks sent, and goes nowhere (the classic party rule).
        if (Blocks(to, s)) { sends.Add(Notice(s, ChatCodes.TradeInviteSent, to.Name)); return; }

        _tradeInvites[to.PlayerId] = (s.PlayerId, DateTime.UtcNow + TradeInviteLifetime);
        sends.Add(new(to.ConnectionId, WorldHubNames.TradeInvite, s.Name));
        sends.Add(Notice(s, ChatCodes.TradeInviteSent, to.Name));
    });

    public Task AcceptTradeAsync(string connectionId) => TradeAsync(connectionId, (s, sends) =>
    {
        if (!_tradeInvites.Remove(s.PlayerId, out var invite) || invite.Expires < DateTime.UtcNow
            || !_sessions.TryGetValue(invite.From, out var from))
        { sends.Add(Notice(s, ChatCodes.TradeNoInvite)); return; }
        if (_trades.ContainsKey(s.PlayerId))    { sends.Add(Notice(s, ChatCodes.TradeSelfBusy)); return; }
        if (_trades.ContainsKey(from.PlayerId)) { sends.Add(Notice(s, ChatCodes.TradeBusy, from.Name)); return; }
        if (!InTradeRange(s, from))             { sends.Add(Notice(s, ChatCodes.TradeTooFar, from.Name)); return; }

        var trade = new TradeSession(from.PlayerId, s.PlayerId);
        _trades[from.PlayerId] = trade;
        _trades[s.PlayerId]    = trade;
        SendTradeStates(trade, sends);
    });

    public Task DeclineTradeAsync(string connectionId) => TradeAsync(connectionId, (s, sends) =>
    {
        if (_tradeInvites.Remove(s.PlayerId, out var invite) && _sessions.TryGetValue(invite.From, out var from))
            sends.Add(Notice(from, ChatCodes.TradeDeclined, s.Name));
    });

    public Task OfferTradeItemAsync(string connectionId, ItemRef item, int quantity) => InTrade(connectionId, (s, me, trade, sends) =>
    {
        var offer = trade.OfferOf(s.PlayerId);
        var (line, error) = TradeRules.Line(me.Character, offer, item, quantity);
        if (line is null) { sends.Add(Notice(s, ChatCodes.TradeRefused, error!)); return; }
        TradeRules.Add(offer, line);
        trade.Changed();
        SendTradeStates(trade, sends);
    });

    public Task RemoveTradeLineAsync(string connectionId, int index) => InTrade(connectionId, (s, _, trade, sends) =>
    {
        var offer = trade.OfferOf(s.PlayerId);
        if (index < 0 || index >= offer.Lines.Count) return;
        offer.Lines.RemoveAt(index);
        trade.Changed();
        SendTradeStates(trade, sends);
    });

    public Task SetTradeGoldAsync(string connectionId, long amount) => InTrade(connectionId, (s, me, trade, sends) =>
    {
        if (amount < 0) return;
        if (!me.Character.Money.CanAfford(amount)) { sends.Add(Notice(s, ChatCodes.TradeRefused, TradeRules.GoldNotOwned)); return; }
        trade.OfferOf(s.PlayerId).Gold = amount;
        trade.Changed();
        SendTradeStates(trade, sends);
    });

    public async Task ReadyTradeAsync(string connectionId)
    {
        var sends = new List<Send>();
        var saves = new List<(string User, WorldSave Save)>();
        lock (_gate)
        {
            if (!_byConnection.TryGetValue(connectionId, out var s) || !_trades.TryGetValue(s.PlayerId, out var trade)) return;
            if (s.PlayerId == trade.A) trade.ReadyA = true; else trade.ReadyB = true;
            if (!(trade.ReadyA && trade.ReadyB)) { SendTradeStates(trade, sends); }
            else CompleteTrade(trade, sends, saves);
        }
        await DispatchAsync(sends);
        foreach (var (user, save) in saves) await SaveAsync(user, save);
    }

    public Task CancelTradeAsync(string connectionId) => TradeAsync(connectionId, (s, sends) =>
    {
        if (_trades.ContainsKey(s.PlayerId)) EndTrade(s.PlayerId, ChatCodes.TradeCancelled, s.Name, sends);
    });

    /// <summary>Both are ready: the swap, if the rules still allow it. Under the lock.</summary>
    private void CompleteTrade(TradeSession trade, List<Send> sends, List<(string, WorldSave)> saves)
    {
        if (!_sessions.TryGetValue(trade.A, out var sa) || !_sessions.TryGetValue(trade.B, out var sb)
            || _sim.GetPlayer(trade.A) is not { } a || _sim.GetPlayer(trade.B) is not { } b)
            return;   // a side is leaving; LeaveAsync ends the trade
        if (!InTradeRange(sa, sb)) { EndTrade(trade.A, ChatCodes.TradeTooFar, null, sends, both: (sa.Name, sb.Name)); return; }
        if (TradeRules.Problem(a.Character, trade.OfferA, b.Character, trade.OfferB) is { } problem)
        { EndTrade(trade.A, ChatCodes.TradeFailed, problem, sends); return; }

        TradeRules.Execute(a.Character, trade.OfferA, b.Character, trade.OfferB);
        _log.LogInformation("Trade between {A} and {B} ({AGold}/{BGold} bronze, {ALines}/{BLines} lines)",
            sa.Name, sb.Name, trade.OfferA.Gold, trade.OfferB.Gold, trade.OfferA.Lines.Count, trade.OfferB.Lines.Count);
        _trades.Remove(trade.A);
        _trades.Remove(trade.B);

        // Both saved right away: an unsaved side could otherwise lose what the other side keeps
        // (the classic realm's duplication fix).
        foreach (var (session, player, partner) in new[] { (sa, a, sb), (sb, b, sa) })
        {
            sends.Add(new(session.ConnectionId, WorldHubNames.Character, CharacterJson.Serialize(player.Character)));
            sends.Add(new(session.ConnectionId, WorldHubNames.Trade, NoTrade));
            sends.Add(Notice(session, ChatCodes.TradeDone, partner.Name));
            if (SaveOf(session) is { } save) { saves.Add((session.User, save)); session.NextSave = DateTime.UtcNow + SaveInterval; }
        }
    }

    /// <summary>
    /// Ends <paramref name="playerId"/>'s trade: both windows close, both sides hear why. With
    /// <paramref name="both"/>, each side's notice names the other (too far apart). Under the lock.
    /// </summary>
    private void EndTrade(int playerId, string code, string? arg, List<Send> sends, (string A, string B)? both = null)
    {
        if (!_trades.TryGetValue(playerId, out var trade)) return;
        _trades.Remove(trade.A);
        _trades.Remove(trade.B);
        foreach (int id in new[] { trade.A, trade.B })
        {
            if (!_sessions.TryGetValue(id, out var to)) continue;
            sends.Add(new(to.ConnectionId, WorldHubNames.Trade, NoTrade));
            string text = both is { } names ? (id == trade.A ? names.B : names.A) : arg ?? "";
            sends.Add(Notice(to, code, text));
        }
    }

    /// <summary>A player leaving the world cancels its trade and its proposals. Under the lock.</summary>
    private List<Send> LeaveTradeOnExit(Session s)
    {
        var sends = new List<Send>();
        _tradeInvites.Remove(s.PlayerId);
        foreach (var target in _tradeInvites.Where(kv => kv.Value.From == s.PlayerId).Select(kv => kv.Key).ToList())
            _tradeInvites.Remove(target);
        if (_trades.TryGetValue(s.PlayerId, out var trade))
        {
            int partner = trade.PartnerOf(s.PlayerId);
            _trades.Remove(trade.A);
            _trades.Remove(trade.B);
            if (_sessions.TryGetValue(partner, out var to))
            {
                sends.Add(new(to.ConnectionId, WorldHubNames.Trade, NoTrade));
                sends.Add(Notice(to, ChatCodes.TradeCancelled, s.Name));
            }
        }
        return sends;
    }

    /// <summary>A null TradeState: the client closes its trade window.</summary>
    private static readonly TradeState? NoTrade = null;

    private void SendTradeStates(TradeSession trade, List<Send> sends)
    {
        foreach (int id in new[] { trade.A, trade.B })
            if (_sessions.TryGetValue(id, out var to) && TradeStateFor(trade, id) is { } state)
                sends.Add(new(to.ConnectionId, WorldHubNames.Trade, state));
    }

    private TradeState? TradeStateFor(TradeSession trade, int viewer)
    {
        int partner = trade.PartnerOf(viewer);
        if (_sim.GetPlayer(viewer) is not { } me || _sim.GetPlayer(partner) is not { } them) return null;
        return new TradeState(NameOf(partner),
            Lines(me.Character, trade.OfferOf(viewer)), Lines(them.Character, trade.OfferOf(partner)),
            trade.OfferOf(viewer).Gold, trade.OfferOf(partner).Gold,
            viewer == trade.A ? trade.ReadyA : trade.ReadyB,
            viewer == trade.A ? trade.ReadyB : trade.ReadyA);
    }

    private static List<TradeLineState> Lines(Myria.Lib.Core.Entities.Characters.Character owner, TradeOffer offer)
        => offer.Lines.Select(l => l.Piece is { } piece
            ? new TradeLineState(piece.Id, piece.Name, 1, piece.UpgradeLevel, piece.CraftQuality)
            : new TradeLineState(l.ItemId, owner.Inventory.Items.FirstOrDefault(i => i.Id == l.ItemId)?.Name ?? l.ItemId, l.Quantity))
          .ToList();

    private bool InTradeRange(Session a, Session b)
        => _sim.GetPlayer(a.PlayerId) is { } pa && _sim.GetPlayer(b.PlayerId) is { } pb
           && Vector2.Distance(pa.Position, pb.Position) <= TradeRange;

    private async Task TradeAsync(string connectionId, Action<Session, List<Send>> act)
    {
        var sends = new List<Send>();
        lock (_gate)
        {
            if (!_byConnection.TryGetValue(connectionId, out var s)) return;
            act(s, sends);
        }
        await DispatchAsync(sends);
    }

    private Task InTrade(string connectionId, Action<Session, Myria.Mono.Lib.Simulation.SimPlayer, TradeSession, List<Send>> act)
        => TradeAsync(connectionId, (s, sends) =>
        {
            if (_trades.TryGetValue(s.PlayerId, out var trade) && _sim.GetPlayer(s.PlayerId) is { } me) act(s, me, trade, sends);
        });
}
