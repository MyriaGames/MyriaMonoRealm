using System.Numerics;
using Myria.Lib.Core.Entities.Items;
using Myria.Lib.Core.Services;
using Myria.Mono.Lib.Actions;
using Myria.Mono.Lib.Characters;
using Myria.Mono.Lib.Net;
using Myria.Mono.Lib.Simulation;
using Myria.Mono.Lib.Trading;
using Myria.Server.MonoRealm.Services;

namespace Myria.Server.MonoRealm.World;

// Player shops (MP6): the classic realm's rules (Mono.Lib ShopRules) on a stall in the world. The
// shop lives with its owner's session and is stored in the owner's character row, so moving stock
// in or out never needs two writes; a sale changes two characters and saves both at once, like a
// trade. Buyers see a shop while its owner is online and in its room, or has a Merchant's Seal in it.
public sealed partial class WorldHost
{
    /// <summary>Who is browsing whose shop: viewer player id → owner player id.</summary>
    private readonly Dictionary<int, int> _browsing = new();

    public Task OpenShopAsync(string connectionId) => ShopAsync(connectionId, (s, me, sends, _) =>
    {
        if (s.Shop is not null) { sends.Add(Refused(s, ShopRules.AlreadyOpen)); return; }
        int? room = _sim.RoomOf(me.Id);
        if (!ShopRules.CanOpenIn(room is int r ? RoomService.GetRoomById(r) : null))
        { sends.Add(Refused(s, ShopRules.NotACity)); return; }

        s.Shop = new PlayerShop(room!.Value, me.Position);
        s.ShopChanged = true;
        SaveSoon(s);
        sends.Add(Notice(s, ChatCodes.ShopOpened));
        _log.LogInformation("{Character} opened a shop in room {Room}", s.Name, room);
    });

    public Task CloseShopAsync(string connectionId) => OwnShop(connectionId, (s, me, shop, sends) =>
    {
        if (ShopRules.Close(me.Character, shop) is { } error) { sends.Add(Refused(s, error)); return; }
        s.Shop = null;
        s.ShopChanged = true;
        SaveSoon(s);
        sends.Add(new(s.ConnectionId, WorldHubNames.Character, CharacterJson.Serialize(me.Character)));
        sends.Add(Notice(s, ChatCodes.ShopClosed));
        CloseBrowsers(s, sends);
    });

    public Task DepositShopItemAsync(string connectionId, ItemRef item, int quantity)
        => StockChange(connectionId, (me, shop) => ShopRules.Deposit(me.Character, shop, item, quantity));

    public Task WithdrawShopItemAsync(string connectionId, int index, string itemId, int quantity)
        => StockChange(connectionId, (me, shop) => ShopRules.Withdraw(me.Character, shop, index, itemId, quantity));

    /// <summary>Lists a stock line at <paramref name="price"/> bronze a unit; 0 takes it off sale.</summary>
    public Task SetShopPriceAsync(string connectionId, int index, string itemId, long price)
        => StockChange(connectionId, (_, shop) => ShopRules.SetPrice(shop, index, itemId, price == 0 ? null : price));

    public Task BrowseShopAsync(string connectionId, string ownerName) => ShopAsync(connectionId, (s, me, sends, _) =>
    {
        if (OpenShopNear(s, me, ownerName, sends) is not { } owner) return;
        _browsing[s.PlayerId] = owner.PlayerId;
        sends.Add(new(s.ConnectionId, WorldHubNames.ShopView, ViewOf(owner)));
    });

    public Task StopBrowsingShopAsync(string connectionId) => ShopAsync(connectionId, (s, _, _, _) => _browsing.Remove(s.PlayerId));

    public Task BuyFromShopAsync(string connectionId, string ownerName, int index, string itemId, int quantity)
        => ShopAsync(connectionId, (s, me, sends, saves) =>
    {
        if (OpenShopNear(s, me, ownerName, sends) is not { Shop: { } shop } owner
            || _sim.GetPlayer(owner.PlayerId) is not { } seller) return;

        bool remote = ShopRules.IsRemote(shop, _sim.RoomOf(owner.PlayerId));
        var (sale, error) = ShopRules.Buy(me.Character, seller.Character, shop, index, itemId, quantity, remote);
        if (sale is null) { sends.Add(Refused(s, error!)); return; }

        _log.LogInformation("{Buyer} bought {Quantity}x {Item} from {Seller} for {Total} bronze (fee {Fee})",
            s.Name, sale.Quantity, sale.ItemId, owner.Name, sale.Total, sale.Fee);
        owner.ShopChanged = true;
        foreach (var (session, player) in new[] { (s, me), (owner, seller) })
        {
            sends.Add(new(session.ConnectionId, WorldHubNames.Character, CharacterJson.Serialize(player.Character)));
            // Both saved right away: the stock left one character and the gold the other.
            if (SaveOf(session) is { } save) { saves.Add((session.User, save)); session.NextSave = DateTime.UtcNow + SaveInterval; }
        }
        sends.Add(Notice(s, ChatCodes.ShopBought, sale.ItemName, sale.Quantity.ToString(), sale.Total.ToString(), owner.Name));
        sends.Add(Notice(owner, ChatCodes.ShopSold, s.Name, sale.ItemName, sale.Quantity.ToString(),
                         sale.Total.ToString(), sale.Fee.ToString()));
        RefreshBrowsers(owner, sends);
    });

    // ── Per tick, entering and leaving ────────────────────────────────────────

    /// <summary>Shop stalls <paramref name="p"/> can see: open ones within sight, and its own.</summary>
    private List<ShopSpotState>? ShopsNear(SimPlayer p)
    {
        List<ShopSpotState>? spots = null;
        foreach (var owner in _sessions.Values)
        {
            if (owner.Shop is not { } shop) continue;
            bool open = ShopRules.IsOpen(shop, _sim.RoomOf(owner.PlayerId));
            bool own = owner.PlayerId == p.Id;
            if (!open && !own) continue;
            if (Vector2.Distance(p.Position, shop.Position) > WorldMessages.PlayerInterestRadius) continue;
            (spots ??= new()).Add(new ShopSpotState(owner.Name, shop.Position.X, shop.Position.Y, open));
        }
        return spots;
    }

    /// <summary>Under the lock, every tick: owners hear when their shop opens or closes to buyers
    /// (they walked in or out of its room), browsers of a shop that closed are sent away, and the
    /// own shop's state goes out when it changed.</summary>
    private void TickShops(List<(string Connection, string Method, object? Payload)> sends)
    {
        var shopSends = new List<Send>();
        foreach (var s in _sessions.Values)
        {
            if (s.Shop is { } shop)
            {
                int? room = _sim.RoomOf(s.PlayerId);
                var shown = (ShopRules.IsOpen(shop, room), ShopRules.IsRemote(shop, room));
                if (shown != s.ShopShown)
                {
                    if (!shown.Item1) CloseBrowsers(s, shopSends);
                    s.ShopShown = shown;
                    s.ShopChanged = true;
                }
            }
            if (!s.ShopChanged) continue;
            s.ShopChanged = false;
            shopSends.Add(new(s.ConnectionId, WorldHubNames.MyShop, ShopStateOf(s)));
        }
        sends.AddRange(shopSends.Select(x => (x.Connection, x.Method, x.Payload)));
    }

    /// <summary>A player leaving the world: its shop's browsers are sent away (the shop stays stored
    /// with the character), and it stops browsing. Under the lock.</summary>
    private List<Send> LeaveShopOnExit(Session s)
    {
        var sends = new List<Send>();
        _browsing.Remove(s.PlayerId);
        if (s.Shop is not null) CloseBrowsers(s, sends);
        return sends;
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>The owner named, if its shop is open and <paramref name="me"/> stands at the stall;
    /// otherwise the reason goes to <paramref name="s"/>.</summary>
    private Session? OpenShopNear(Session s, SimPlayer me, string ownerName, List<Send> sends)
    {
        var owner = ByName(ownerName);
        if (owner?.Shop is not { } shop || !ShopRules.IsOpen(shop, _sim.RoomOf(owner.PlayerId)))
        {
            _browsing.Remove(s.PlayerId);
            sends.Add(new(s.ConnectionId, WorldHubNames.ShopView, NoView));
            sends.Add(Notice(s, ChatCodes.ShopGone, ownerName?.Trim() ?? ""));
            return null;
        }
        if (owner == s) { sends.Add(Refused(s, ShopRules.OwnShop)); return null; }
        if (Vector2.Distance(me.Position, shop.Position) > ShopRules.BrowseRange)
        { sends.Add(Refused(s, ShopRules.TooFar)); return null; }
        return owner;
    }

    private Task StockChange(string connectionId, Func<SimPlayer, PlayerShop, string?> change)
        => OwnShop(connectionId, (s, me, shop, sends) =>
        {
            if (change(me, shop) is { } error) { sends.Add(Refused(s, error)); return; }
            s.ShopChanged = true;
            SaveSoon(s);
            sends.Add(new(s.ConnectionId, WorldHubNames.Character, CharacterJson.Serialize(me.Character)));
            RefreshBrowsers(s, sends);
        });

    private void RefreshBrowsers(Session owner, List<Send> sends)
    {
        var view = ViewOf(owner);
        foreach (var (viewer, ownerId) in _browsing)
            if (ownerId == owner.PlayerId && _sessions.TryGetValue(viewer, out var to))
                sends.Add(new(to.ConnectionId, WorldHubNames.ShopView, view));
    }

    private void CloseBrowsers(Session owner, List<Send> sends)
    {
        foreach (var viewer in _browsing.Where(kv => kv.Value == owner.PlayerId).Select(kv => kv.Key).ToList())
        {
            _browsing.Remove(viewer);
            if (!_sessions.TryGetValue(viewer, out var to)) continue;
            sends.Add(new(to.ConnectionId, WorldHubNames.ShopView, NoView));
            sends.Add(Notice(to, ChatCodes.ShopGone, owner.Name));
        }
    }

    /// <summary>A null ShopView: the client closes the shop window.</summary>
    private static readonly ShopView? NoView = null;

    private ShopState? ShopStateOf(Session s)
    {
        if (s.Shop is not { } shop) return null;
        int? room = _sim.RoomOf(s.PlayerId);
        return new ShopState(shop.RoomId, shop.Position.X, shop.Position.Y, Lines(shop, listedOnly: false),
                             ShopRules.IsOpen(shop, room), ShopRules.IsRemote(shop, room));
    }

    private static ShopView? ViewOf(Session owner)
        => owner.Shop is { } shop ? new ShopView(owner.Name, Lines(shop, listedOnly: true)) : null;

    private static List<ShopLineState> Lines(PlayerShop shop, bool listedOnly)
        => shop.Stock.Select((l, i) => (l, i))
            .Where(x => !listedOnly || x.l.Price is not null)
            .Select(x => x.l.Item is EquipmentItem piece
                ? new ShopLineState(x.i, piece.Id, piece.Name, 1, x.l.Price, piece.UpgradeLevel, piece.CraftQuality)
                : new ShopLineState(x.i, x.l.Item.Id, x.l.Item.Name, x.l.Item.StackSize, x.l.Price))
            .ToList();

    private static Send Refused(Session s, string reason) => Notice(s, ChatCodes.ShopRefused, reason);

    private static void SaveSoon(Session s)
    {
        var soon = DateTime.UtcNow + ActionSaveDelay;
        if (s.NextSave > soon) s.NextSave = soon;
    }

    private async Task ShopAsync(string connectionId, Action<Session, SimPlayer, List<Send>, List<(string User, WorldSave Save)>> act)
    {
        var sends = new List<Send>();
        var saves = new List<(string User, WorldSave Save)>();
        lock (_gate)
        {
            if (!_byConnection.TryGetValue(connectionId, out var s) || _sim.GetPlayer(s.PlayerId) is not { } me) return;
            act(s, me, sends, saves);
        }
        await DispatchAsync(sends);
        foreach (var (user, save) in saves) await SaveAsync(user, save);
    }

    private Task OwnShop(string connectionId, Action<Session, SimPlayer, PlayerShop, List<Send>> act)
        => ShopAsync(connectionId, (s, me, sends, _) =>
        {
            if (s.Shop is not { } shop) { sends.Add(Refused(s, ShopRules.NoShop)); return; }
            act(s, me, shop, sends);
        });
}
