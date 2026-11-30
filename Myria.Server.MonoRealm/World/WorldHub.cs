using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Myria.Lib.Core.Models.Dto;
using Myria.Mono.Lib.Actions;
using Myria.Mono.Lib.Net;
using Myria.Mono.Lib.Simulation;
using Myria.Server.MonoRealm.Services;

namespace Myria.Server.MonoRealm.World;

/// <summary>
/// The game connection (P2): the client sends intents, <see cref="WorldHost"/> runs them on the
/// world and sends snapshots, events and character updates back. Method names are the shared
/// <see cref="WorldHubNames"/>. Authenticated with the Auth server's JWT (as <c>?access_token=</c>,
/// accepted on /hubs only); banned accounts are refused at connect.
/// </summary>
[Authorize]
public class WorldHub(WorldHost world, BanService bans, ILogger<WorldHub> log) : Hub
{
    private string User_ => Context.User!.Identity!.Name!;

    public override async Task OnConnectedAsync()
    {
        if (await bans.GetActiveAccountBanAsync(User_) is not null)
        {
            log.LogInformation("Refused banned account {User} at the world connection", User_);
            Context.Abort();
            return;
        }
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        await world.LeaveAsync(Context.ConnectionId);
        await base.OnDisconnectedAsync(exception);
    }

    public Task<EnterWorldResult> EnterWorld(string characterName)
        => world.EnterAsync(Context, User_, characterName ?? "");

    public Task LeaveWorld() => world.LeaveAsync(Context.ConnectionId);

    public void Input(InputMessage input) => world.Input(Context.ConnectionId, input);

    public void SetTarget(int? monsterId)
        => world.With(Context.ConnectionId, false, (sim, id) => { sim.SetTarget(id, monsterId); return true; });

    public void StartAutoAttack()
        => world.With(Context.ConnectionId, false, (sim, id) => { sim.StartAutoAttack(id); return true; });

    public void StopAutoAttack()
        => world.With(Context.ConnectionId, false, (sim, id) => { sim.StopAutoAttack(id); return true; });

    /// <summary>Uses one of the character's own skills by id; the answer is the sim's
    /// <see cref="SkillUse"/> (as its name).</summary>
    public string UseSkill(string skillId)
    {
        var result = world.With(Context.ConnectionId, SkillUse.Unavailable, (sim, id) =>
        {
            var p = sim.GetPlayer(id);
            var skill = p?.Character.Skills.FirstOrDefault(s => s.Id == skillId);
            return skill is null ? SkillUse.Unavailable : sim.UseSkill(id, skill);
        });
        return result.ToString();
    }

    public void Respawn() => world.Respawn(Context.ConnectionId);

    /// <summary>Fast travel from the shrine the player stands at to a discovered one; the answer is
    /// the sim's <see cref="TravelResult"/> (as its name).</summary>
    public string TravelTo(int roomId)
        => world.With(Context.ConnectionId, TravelResult.Unavailable, (sim, id) => sim.TravelTo(id, roomId)).ToString();

    // ── Non-combat actions (P4): the shared CharacterActions rules on the realm's character ──

    /// <summary>Reason code when the connection has no character in the world.</summary>
    public const string NotInWorld = "not_in_world";

    private string Conn => Context.ConnectionId;

    public ActionReply<GatherActionResult> Gather(int roomId)
        => world.Act(Conn, new GatherActionResult(false, NotInWorld, null, 0, 0, null), r => r.Gather(roomId), r => r.Success,
                     r => (r.JobId, r.SkillXpGained, 0));

    public ActionReply<CraftActionResult> Craft(string npcId, string recipeOutputId, int quantity)
        => world.Act(Conn, new CraftActionResult(false, NotInWorld, null, 0, 0, null),
                     r => r.Craft(npcId ?? "", recipeOutputId ?? "", quantity), r => r.Success,
                     r => (r.JobId, r.SkillXpGained, 0));

    public ActionReply<UpgradeActionResult> Upgrade(string npcId, ItemRef item)
        => world.Act(Conn, new UpgradeActionResult(false, NotInWorld, null, 0, 0, null),
                     r => r.Upgrade(npcId ?? "", Safe(item)), r => r.Success,
                     r => (r.JobId, r.SkillXpGained, 0));

    public ActionReply<NpcShopBuyResult> Buy(string npcId, string itemId, int quantity)
        => world.Act(Conn, new NpcShopBuyResult(false, NotInWorld, 0, 0),
                     r => r.Buy(npcId ?? "", itemId ?? "", quantity), r => r.Success,
                     r => (null, 0, r.TotalCost));

    public ActionReply<NpcSellResult> Sell(string npcId, ItemRef item, int quantity)
        => world.Act(Conn, new NpcSellResult(false, NotInWorld, 0, 0),
                     r => r.Sell(npcId ?? "", Safe(item), quantity), r => r.Success);

    public ActionReply<GameActionResult> AcceptQuest(string questId)
        => world.Act(Conn, GameActionResult.Fail(NotInWorld), r => r.AcceptQuest(questId ?? ""), r => r.Success);

    public ActionReply<GameActionResult> TurnInQuest(string questId)
        => world.Act(Conn, GameActionResult.Fail(NotInWorld), r => r.TurnInQuest(questId ?? ""), r => r.Success);

    public ActionReply<GameActionResult> AbandonQuest(string questId)
        => world.Act(Conn, GameActionResult.Fail(NotInWorld), r => r.AbandonQuest(questId ?? ""), r => r.Success);

    public ActionReply<EquipItemResult> Equip(ItemRef item, string? slot)
        => world.Act(Conn, new EquipItemResult(false, NotInWorld), r => r.Equip(Safe(item), slot), r => r.Success);

    public ActionReply<GameActionResult> UseItem(ItemRef item)
        => world.Act(Conn, GameActionResult.Fail(NotInWorld), r => r.UseItem(Safe(item)), r => r.Success);

    public ActionReply<GameActionResult> Unequip(string slot)
        => world.Act(Conn, GameActionResult.Fail(NotInWorld), r => r.Unequip(slot ?? ""), r => r.Success);

    public ActionReply<GameActionResult> ChangeClass(string npcId, string classId)
        => world.Act(Conn, GameActionResult.Fail(NotInWorld), r => r.ChangeClass(npcId ?? "", classId ?? ""), r => r.Success);

    public ActionReply<GameActionResult> SetActiveJob(string npcId, string jobId)
        => world.Act(Conn, GameActionResult.Fail(NotInWorld), r => r.SetActiveJob(npcId ?? "", jobId ?? ""), r => r.Success);

    public ActionReply<GameActionResult> ChooseJob(string? jobId)
        => world.Act(Conn, GameActionResult.Fail(NotInWorld), r => r.ChooseJob(jobId), r => r.Success);

    public ActionReply<GameActionResult> AllocateStat(string stat, int delta)
        => world.Act(Conn, GameActionResult.Fail(NotInWorld), r => r.AllocateStat(stat ?? "", delta), r => r.Success);

    public ActionReply<HealActionResult> Heal(string npcId)
        => world.Act(Conn, new HealActionResult(false, NotInWorld, 0, 0, 0, 0), r => r.Heal(npcId ?? ""), r => r.Success);

    public ActionReply<PickupResult> PickUpLoot() => world.PickUpLoot(Conn);

    // ── Trading (MP5) ─────────────────────────────────────────────────────────

    public Task ProposeTrade(string targetName) => world.ProposeTradeAsync(Conn, targetName);
    public Task AcceptTrade() => world.AcceptTradeAsync(Conn);
    public Task DeclineTrade() => world.DeclineTradeAsync(Conn);
    public Task OfferTradeItem(ItemRef item, int quantity) => world.OfferTradeItemAsync(Conn, Safe(item), quantity);
    public Task RemoveTradeLine(int index) => world.RemoveTradeLineAsync(Conn, index);
    public Task SetTradeGold(long amount) => world.SetTradeGoldAsync(Conn, amount);
    public Task ReadyTrade() => world.ReadyTradeAsync(Conn);
    public Task CancelTrade() => world.CancelTradeAsync(Conn);

    // ── Friends and blocks (MP8) ──────────────────────────────────────────────

    public Task RequestFriend(string characterName) => world.RequestFriendAsync(Conn, characterName ?? "");
    public Task AcceptFriend(string characterName) => world.AcceptFriendAsync(Conn, characterName ?? "");
    public Task RemoveFriend(string characterName) => world.RemoveFriendAsync(Conn, characterName ?? "");
    public Task BlockCharacter(string characterName) => world.BlockCharacterAsync(Conn, characterName ?? "");
    public Task UnblockCharacter(string characterName) => world.UnblockCharacterAsync(Conn, characterName ?? "");

    // ── Guilds (MP7) ──────────────────────────────────────────────────────────

    public Task CreateGuild(string tag, string name) => world.CreateGuildAsync(Conn, tag ?? "", name ?? "");
    public Task InviteToGuild(string characterName) => world.InviteToGuildAsync(Conn, characterName ?? "");
    public Task AcceptGuildInvite(int inviteId) => world.AcceptGuildInviteAsync(Conn, inviteId);
    public Task DeclineGuildInvite(int inviteId) => world.DeclineGuildInviteAsync(Conn, inviteId);
    public Task LeaveGuild() => world.LeaveGuildAsync(Conn);
    public Task KickFromGuild(string characterName) => world.KickFromGuildAsync(Conn, characterName ?? "");
    public Task PromoteInGuild(string characterName) => world.PromoteInGuildAsync(Conn, characterName ?? "");
    public Task DemoteInGuild(string characterName) => world.DemoteInGuildAsync(Conn, characterName ?? "");
    public Task TransferGuildLeader(string characterName) => world.TransferGuildLeaderAsync(Conn, characterName ?? "");
    public Task DisbandGuild() => world.DisbandGuildAsync(Conn);
    public Task InviteRookieToGuild(string characterName) => world.InviteRookieToGuildAsync(Conn, characterName ?? "");
    public Task ApplyToGuild(string tagOrName, string? message) => world.ApplyToGuildAsync(Conn, tagOrName ?? "", message);
    public Task ApproveGuildApplication(int applicationId) => world.ApproveGuildApplicationAsync(Conn, applicationId);
    public Task RejectGuildApplication(int applicationId) => world.RejectGuildApplicationAsync(Conn, applicationId);
    public Task SetGuildApplications(bool open) => world.SetGuildApplicationsAsync(Conn, open);
    public Task BuyGuildHouse() => world.BuyGuildHouseAsync(Conn);
    public Task FoundGuildBase() => world.FoundGuildBaseAsync(Conn);
    public Task BuildGuildRoom(GuildRoomType room) => world.BuildGuildRoomAsync(Conn, room);
    public Task SetGuildRoomRank(GuildRoomType room, GuildRank rank) => world.SetGuildRoomRankAsync(Conn, room, rank);
    public Task DonateToGuild(long bronze) => world.DonateToGuildAsync(Conn, bronze);
    public Task EnterGuildHall() => world.EnterGuildHallAsync(Conn);
    public void LeaveGuildHall() => world.LeaveGuildHall(Conn);

    // ── Player shops (MP6) ────────────────────────────────────────────────────

    public Task OpenShop() => world.OpenShopAsync(Conn);
    public Task CloseShop() => world.CloseShopAsync(Conn);
    public Task DepositShopItem(ItemRef item, int quantity) => world.DepositShopItemAsync(Conn, Safe(item), quantity);
    public Task WithdrawShopItem(int index, string itemId, int quantity) => world.WithdrawShopItemAsync(Conn, index, itemId ?? "", quantity);
    /// <summary>Lists a stock line at <paramref name="price"/> bronze a unit; 0 takes it off sale.</summary>
    public Task SetShopPrice(int index, string itemId, long price) => world.SetShopPriceAsync(Conn, index, itemId ?? "", price);
    public Task BrowseShop(string ownerName) => world.BrowseShopAsync(Conn, ownerName ?? "");
    public Task StopBrowsingShop() => world.StopBrowsingShopAsync(Conn);
    public Task BuyFromShop(string ownerName, int index, string itemId, int quantity)
        => world.BuyFromShopAsync(Conn, ownerName ?? "", index, itemId ?? "", quantity);

    // ── Chat and parties (P4) ─────────────────────────────────────────────────

    /// <summary>A chat line on <paramref name="channel"/> (<see cref="ChatChannels"/>);
    /// <paramref name="target"/> is the character name for whispers.</summary>
    public Task SendChat(string channel, string text, string? target = null)
        => world.ChatAsync(Conn, channel ?? "", text ?? "", target);

    public Task InviteToParty(string characterName) => world.InviteToPartyAsync(Conn, characterName ?? "");
    public Task AcceptPartyInvite()                 => world.AcceptPartyInviteAsync(Conn);
    public Task DeclinePartyInvite()                => world.DeclinePartyInviteAsync(Conn);
    public Task LeaveParty()                        => world.LeavePartyAsync(Conn);
    public Task KickFromParty(string characterName) => world.KickFromPartyAsync(Conn, characterName ?? "");
    public Task SetLootMaster(string? targetName) => world.SetLootMasterAsync(Conn, targetName);

    public Task TransferPartyLeader(string characterName) => world.TransferPartyLeaderAsync(Conn, characterName ?? "");

    /// <summary>An item reference from the wire, with a null id made harmless.</summary>
    private static ItemRef Safe(ItemRef item) => item with { Id = item.Id ?? "" };
}
