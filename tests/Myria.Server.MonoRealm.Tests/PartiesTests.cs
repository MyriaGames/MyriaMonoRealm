using Myria.Mono.Lib.Net;
using Myria.Server.MonoRealm.World;
using Xunit;

namespace Myria.Server.MonoRealm.Tests;

/// <summary>P4: the realm's parties, the classic realm's rules.</summary>
public class PartiesTests
{
    private DateTime _now = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
    private static string Name(int id) => $"P{id}";
    private static bool InWorld(int _) => true;

    private Parties New() => new(() => _now);

    /// <summary>A party of 1 (leader) and 2.</summary>
    private Parties Pair()
    {
        var parties = New();
        parties.Invite(1, 2, Name);
        parties.Accept(2, Name, InWorld);
        return parties;
    }

    [Fact]
    public void Invite_ThenAccept_MakesAPartyLedByTheInviter()
    {
        var parties = New();
        var sent = parties.Invite(1, 2, Name);
        Assert.Equal(ChatCodes.InviteSent, Assert.Single(sent.Notices).Code);
        Assert.True(parties.HasInvite(2, 1));

        var joined = parties.Accept(2, Name, InWorld);
        var party = parties.Of(2)!;
        Assert.Same(party, parties.Of(1));
        Assert.Equal(1, party.Leader);
        Assert.Equal([1, 2], party.Members);
        Assert.All(joined.Notices, n => Assert.Equal((ChatCodes.Joined, "P2"), (n.Code, n.Args[0])));
        Assert.Equal([1, 2], joined.Changed.Order());
    }

    [Fact]
    public void Invites_Expire_AndCanBeDeclined()
    {
        var parties = New();
        parties.Invite(1, 2, Name);
        _now += Parties.InviteLifetime + TimeSpan.FromSeconds(1);
        Assert.Equal(ChatCodes.NoInvite, Assert.Single(parties.Accept(2, Name, InWorld).Notices).Code);

        parties.Invite(1, 3, Name);
        var declined = parties.Decline(3, Name);
        Assert.Equal((1, ChatCodes.InviteDeclined), (Assert.Single(declined.Notices).PlayerId, declined.Notices[0].Code));
        Assert.Null(parties.Of(1));
    }

    [Fact]
    public void OnlyTheLeaderInvites_AndAPartyHoldsFive()
    {
        var parties = Pair();
        Assert.Equal(ChatCodes.NotLeader, Assert.Single(parties.Invite(2, 3, Name).Notices).Code);
        for (int id = 3; id <= Parties.MaxSize; id++)
        {
            parties.Invite(1, id, Name);
            parties.Accept(id, Name, InWorld);
        }
        Assert.Equal(Parties.MaxSize, parties.Of(1)!.Members.Count);
        Assert.Equal(ChatCodes.PartyFull, Assert.Single(parties.Invite(1, 99, Name).Notices).Code);
    }

    [Fact]
    public void Cant_InviteSomeoneInAParty_OrYourself()
    {
        var parties = Pair();
        Assert.Equal(ChatCodes.AlreadyInParty, parties.Invite(3, 1, Name).Notices[0].Code);
        Assert.Equal(ChatCodes.CantTargetSelf, parties.Invite(3, 3, Name).Notices[0].Code);
    }

    [Fact]
    public void TheLeaderLeaving_PassesTheLead_AndAPartyOfOneBreaksUp()
    {
        var parties = Pair();
        parties.Invite(1, 3, Name);
        parties.Accept(3, Name, InWorld);

        var left = parties.Leave(1, Name);
        Assert.Null(parties.Of(1));
        Assert.Equal(2, parties.Of(2)!.Leader);
        Assert.Contains(left.Notices, n => n.Code == ChatCodes.NewLeader && n.Args[0] == "P2");

        var broke = parties.Leave(3, Name);
        Assert.Null(parties.Of(2));
        Assert.Contains(broke.Notices, n => n.PlayerId == 2 && n.Code == ChatCodes.Disbanded);
        Assert.Contains(2, broke.Changed);
    }

    [Fact]
    public void TheLeaderPicksALootMaster_AmongTheMembers_AndCanClearIt()
    {
        var parties = Pair();
        Assert.Equal(ChatCodes.NotLeader, parties.SetLootMaster(2, 2, Name).Notices[0].Code);
        Assert.Equal(ChatCodes.NotAMember, parties.SetLootMaster(1, 9, Name).Notices[0].Code);

        var set = parties.SetLootMaster(1, 2, Name);
        Assert.Equal(2, parties.Of(1)!.LootMaster);
        Assert.All(set.Notices, n => Assert.Equal((ChatCodes.LootMasterSet, "P2"), (n.Code, n.Args[0])));
        Assert.Equal([1, 2], set.Changed.Order());                  // the sim learns it for everyone

        parties.SetLootMaster(1, null, Name);
        Assert.Null(parties.Of(1)!.LootMaster);
    }

    [Fact]
    public void TheLootMasterLeaving_GoesBackToOwnRolls()
    {
        var parties = Pair();
        parties.Invite(1, 3, Name);
        parties.Accept(3, Name, InWorld);
        parties.SetLootMaster(1, 3, Name);

        var left = parties.Leave(3, Name);
        Assert.Null(parties.Of(1)!.LootMaster);
        Assert.Contains(left.Notices, n => n.PlayerId == 2 && n.Code == ChatCodes.LootMasterOff);
        Assert.Contains(1, left.Changed);
        Assert.Contains(2, left.Changed);
    }

    [Fact]
    public void Kick_AndTransfer_AreForTheLeader()
    {
        var parties = Pair();
        parties.Invite(1, 3, Name);
        parties.Accept(3, Name, InWorld);

        Assert.Equal(ChatCodes.NotLeader, parties.Kick(2, 3, Name).Notices[0].Code);
        var kicked = parties.Kick(1, 3, Name);
        Assert.Null(parties.Of(3));
        Assert.Contains(kicked.Notices, n => n.PlayerId == 3 && n.Code == ChatCodes.YouWereKicked);

        Assert.Equal(ChatCodes.NotAMember, parties.TransferLeader(1, 3, Name).Notices[0].Code);
        parties.TransferLeader(1, 2, Name);
        Assert.Equal(2, parties.Of(1)!.Leader);
    }
}
