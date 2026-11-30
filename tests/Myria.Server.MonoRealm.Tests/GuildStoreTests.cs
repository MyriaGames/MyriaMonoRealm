using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Myria.Server.MonoRealm.Models;
using Myria.Mono.Lib.Characters;
using Myria.Mono.Lib.Net;
using Myria.Server.MonoRealm.Data;
using Myria.Server.MonoRealm.Services;
using Xunit;

namespace Myria.Server.MonoRealm.Tests;

/// <summary>MP7: the guild rules on the realm's database (the classic realm's GuildService rules).</summary>
public class GuildStoreTests : IAsyncLifetime
{
    private readonly RealmFactory _realm = new();
    private readonly Dictionary<string, int> _ids = new();

    public async Task InitializeAsync()
    {
        _ = _realm.ClientFor("warmup");   // starts the realm: game data is loaded
        string race = "", cls = "";
        foreach (var r in Myria.Lib.Core.Entities.Characters.RaceProfile.All.Keys)
            foreach (var c in Myria.Lib.Core.Entities.Characters.ClassProfile.All.Keys)
                if (race == "" && CharacterCreation.IsSelectableClass(r, c)) (race, cls) = (r, c);

        foreach (var (user, name) in new[] { ("u1", "Lea"), ("u2", "Olaf"), ("u3", "Mia"), ("u4", "Nils") })
            (await _realm.ClientFor(user).PostAsJsonAsync("/api/characters",
                new CreateCharacterRequest { Name = name, Race = race, Class = cls })).EnsureSuccessStatusCode();
        using var scope = _realm.Services.CreateScope();
        foreach (var c in scope.ServiceProvider.GetRequiredService<MonoRealmDbContext>().Characters)
            _ids[c.Name] = c.Id;
    }

    public Task DisposeAsync() { _realm.Dispose(); return Task.CompletedTask; }

    private async Task<T> With<T>(Func<GuildStore, Task<T>> act)
    {
        using var scope = _realm.Services.CreateScope();
        return await act(scope.ServiceProvider.GetRequiredService<GuildStore>());
    }

    private async Task Ok(Func<GuildStore, Task<GuildResult>> act) => Assert.Null((await With(act)).Error);
    private async Task Refused(string reason, Func<GuildStore, Task<GuildResult>> act) => Assert.Equal(reason, (await With(act)).Error);

    private async Task<GuildRank?> RankOf(string name) => (await With(g => g.MembershipAsync(_ids[name])))?.Rank;

    /// <summary>Lea leads "Iron Wolves" &lt;IRW&gt; with Olaf and Mia as members.</summary>
    private async Task Guild()
    {
        await Ok(g => g.CreateAsync(_ids["Lea"], "irw", "Iron Wolves"));
        foreach (var name in new[] { "Olaf", "Mia" })
        {
            await Ok(g => g.InviteAsync(_ids["Lea"], "Lea", name));
            var invite = (await With(g => g.InfoAsync(_ids[name], _ => false))).Invites.Single();
            await Ok(g => g.AcceptAsync(_ids[name], invite.Id));
        }
    }

    [Fact]
    public async Task Founding_ChecksNameAndTag_AndMakesTheFounderLeader()
    {
        await Refused(GuildReasons.InvalidTag, g => g.CreateAsync(_ids["Lea"], "TOOLONG", "Iron Wolves"));
        await Refused(GuildReasons.InvalidName, g => g.CreateAsync(_ids["Lea"], "IRW", "x"));
        await Ok(g => g.CreateAsync(_ids["Lea"], "irw", "Iron Wolves"));
        Assert.Equal(new GuildMembership((await With(g => g.MembershipAsync(_ids["Lea"])))!.GuildId, "Iron Wolves", "IRW", GuildRank.Leader),
                     await With(g => g.MembershipAsync(_ids["Lea"])));
        await Refused(GuildReasons.AlreadyInGuild, g => g.CreateAsync(_ids["Lea"], "XX", "Another One"));
        await Refused(GuildReasons.NameTaken, g => g.CreateAsync(_ids["Olaf"], "XX", "iron wolves"));
        await Refused(GuildReasons.TagTaken, g => g.CreateAsync(_ids["Olaf"], "Irw", "Stone Bears"));
    }

    [Fact]
    public async Task GuildNames_AreUniqueIgnoringAccents()
    {
        await Ok(g => g.CreateAsync(_ids["Lea"], "EW", "Église Ward"));
        await Refused(GuildReasons.NameTaken, g => g.CreateAsync(_ids["Olaf"], "XX", "eglise ward"));
        await Ok(g => g.CreateAsync(_ids["Olaf"], "XX", "Eglise Wardens"));
    }

    [Fact]
    public async Task Invites_NeedAnOfficer_WaitForOfflineCharacters_AndJoinAsMember()
    {
        await Guild();
        var info = await With(g => g.InfoAsync(_ids["Lea"], n => n == "Olaf"));
        Assert.Equal(["Lea", "Mia", "Olaf"], info.Guild!.Members.Select(m => m.Name).Order());
        Assert.Equal(GuildRank.Leader, info.Guild.Members[0].Rank);         // highest rank first
        Assert.True(info.Guild.Members.Single(m => m.Name == "Olaf").Online);

        await Refused(GuildReasons.InsufficientRank, g => g.InviteAsync(_ids["Olaf"], "Olaf", "Nils"));
        await Refused(GuildReasons.NoSuchCharacter, g => g.InviteAsync(_ids["Lea"], "Lea", "Nobody"));
        await Refused(GuildReasons.TargetInGuild, g => g.InviteAsync(_ids["Lea"], "Lea", "Olaf"));
        await Ok(g => g.InviteAsync(_ids["Lea"], "Lea", "nils"));
        await Refused(GuildReasons.AlreadyInvited, g => g.InviteAsync(_ids["Lea"], "Lea", "Nils"));

        var invite = (await With(g => g.InfoAsync(_ids["Nils"], _ => false))).Invites.Single();
        Assert.Equal(("Iron Wolves", "IRW", "Lea"), (invite.GuildName, invite.Tag, invite.Inviter));
        await Ok(g => g.DeclineAsync(_ids["Nils"], invite.Id));
        Assert.Empty((await With(g => g.InfoAsync(_ids["Nils"], _ => false))).Invites);
        Assert.Null(await RankOf("Nils"));
    }

    [Fact]
    public async Task Ranks_FollowTheClassicRules()
    {
        await Guild();
        await Refused(GuildReasons.InsufficientRank, g => g.PromoteAsync(_ids["Olaf"], "Mia"));
        await Ok(g => g.PromoteAsync(_ids["Lea"], "Olaf"));               // Member → Elite
        await Ok(g => g.PromoteAsync(_ids["Lea"], "Olaf"));               // → Ward
        await Ok(g => g.PromoteAsync(_ids["Lea"], "Olaf"));               // → Officer
        await Refused(GuildReasons.CantPromote, g => g.PromoteAsync(_ids["Lea"], "Olaf"));   // leading is a hand-over
        Assert.Equal(GuildRank.Officer, await RankOf("Olaf"));

        // An officer makes members elite only, and kicks lower ranks only.
        await Ok(g => g.PromoteAsync(_ids["Olaf"], "Mia"));
        await Refused(GuildReasons.CantPromote, g => g.PromoteAsync(_ids["Olaf"], "Mia"));
        await Refused(GuildReasons.InsufficientRank, g => g.DemoteAsync(_ids["Olaf"], "Mia"));
        await Refused(GuildReasons.EqualOrHigherRank, g => g.KickAsync(_ids["Olaf"], "Lea"));

        await Ok(g => g.DemoteAsync(_ids["Lea"], "Mia"));
        await Refused(GuildReasons.CantDemote, g => g.DemoteAsync(_ids["Lea"], "Mia"));     // not below member
        await Ok(g => g.KickAsync(_ids["Olaf"], "Mia"));
        Assert.Null(await RankOf("Mia"));
    }

    [Fact]
    public async Task TheLeader_HandsOverOrDisbands_InsteadOfLeaving()
    {
        await Guild();
        await Refused(GuildReasons.LeaderMustTransfer, g => g.LeaveAsync(_ids["Lea"]));
        await Ok(g => g.TransferLeadAsync(_ids["Lea"], "Olaf"));
        Assert.Equal((GuildRank.Officer, GuildRank.Leader), (await RankOf("Lea"), await RankOf("Olaf")));
        await Ok(g => g.LeaveAsync(_ids["Lea"]));
        Assert.Null(await RankOf("Lea"));

        await Refused(GuildReasons.InsufficientRank, g => g.DisbandAsync(_ids["Mia"]));
        var disbanded = await With(g => g.DisbandAsync(_ids["Olaf"]));
        Assert.Equal(["Mia", "Olaf"], disbanded.Former!.Select(id => _ids.Single(kv => kv.Value == id).Key).Order());
        Assert.Null(await RankOf("Mia"));
        using var scope = _realm.Services.CreateScope();
        Assert.Empty(scope.ServiceProvider.GetRequiredService<MonoRealmDbContext>().Guilds);
    }

    private async Task SetLevel(string name, int level)
    {
        using var scope = _realm.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonoRealmDbContext>();
        db.Characters.Single(c => c.Name == name).Level = level;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Rookies_AreInvitedByElites_BelowLevel20_PromotedByOfficers_AndLetGoByElites()
    {
        await Guild();
        await Refused(GuildReasons.InsufficientRank, g => g.InviteAsync(_ids["Olaf"], "Olaf", "Nils", asRookie: true));
        await Ok(g => g.PromoteAsync(_ids["Lea"], "Olaf"));               // Olaf: Elite
        await SetLevel("Nils", 20);
        await Refused(GuildReasons.TooHighForRookie, g => g.InviteAsync(_ids["Olaf"], "Olaf", "Nils", asRookie: true));
        await SetLevel("Nils", 19);
        await Ok(g => g.InviteAsync(_ids["Olaf"], "Olaf", "Nils", asRookie: true));

        var invite = (await With(g => g.InfoAsync(_ids["Nils"], _ => false))).Invites.Single();
        Assert.True(invite.AsRookie);
        await Ok(g => g.AcceptAsync(_ids["Nils"], invite.Id));
        Assert.Equal(GuildRank.Rookie, await RankOf("Nils"));

        await Refused(GuildReasons.CantDemote, g => g.DemoteAsync(_ids["Lea"], "Mia"));   // members never become rookies
        await Refused(GuildReasons.CantPromote, g => g.TransferLeadAsync(_ids["Lea"], "Nils"));
        await Refused(GuildReasons.InsufficientRank, g => g.KickAsync(_ids["Olaf"], "Mia")); // an elite can't remove members
        await Ok(g => g.PromoteAsync(_ids["Lea"], "Nils"));               // Rookie → Member
        Assert.Equal(GuildRank.Member, await RankOf("Nils"));
    }

    [Fact]
    public async Task ARookiesPurchases_PayACommission_IntoTheTreasury()
    {
        await Guild();
        await SetLevel("Nils", 5);
        await Ok(g => g.InviteAsync(_ids["Lea"], "Lea", "Nils", asRookie: true));
        var invite = (await With(g => g.InfoAsync(_ids["Nils"], _ => false))).Invites.Single();
        await Ok(g => g.AcceptAsync(_ids["Nils"], invite.Id));

        Assert.Equal(30, await With(g => g.AddCommissionAsync(_ids["Nils"], 1_000)));
        Assert.Equal(0, await With(g => g.AddCommissionAsync(_ids["Mia"], 1_000)));   // members pay none
        Assert.Equal(30, (await With(g => g.InfoAsync(_ids["Lea"], _ => false))).Guild!.Treasury);
    }

    [Fact]
    public async Task Applications_AreForOpenGuilds_AndOfficersAnswerThem()
    {
        await Ok(g => g.CreateAsync(_ids["Lea"], "IRW", "Iron Wolves"));
        await Refused(GuildReasons.NotInGuild, g => g.SetApplicationsOpenAsync(_ids["Olaf"], false));
        await Ok(g => g.SetApplicationsOpenAsync(_ids["Lea"], false));
        await Refused(GuildReasons.NotAccepting, g => g.ApplyAsync(_ids["Olaf"], "irw", null));
        await Ok(g => g.SetApplicationsOpenAsync(_ids["Lea"], true));
        await Refused(GuildReasons.NoSuchGuild, g => g.ApplyAsync(_ids["Olaf"], "NOPE", null));

        await Ok(g => g.ApplyAsync(_ids["Olaf"], "irw", "  strong arm, good company "));
        await Refused(GuildReasons.AlreadyApplied, g => g.ApplyAsync(_ids["Olaf"], "Iron Wolves", null));
        await Ok(g => g.ApplyAsync(_ids["Mia"], "IRW", null));

        var apps = (await With(g => g.InfoAsync(_ids["Lea"], _ => false))).Guild!.Applications!;
        Assert.Equal([("Olaf", "strong arm, good company"), ("Mia", (string?)null)], apps.Select(a => (a.Name, a.Message)));
        var approved = await With(g => g.ApproveAsync(_ids["Lea"], apps[0].Id));
        Assert.Equal("Olaf", approved.TargetName);
        Assert.Equal(GuildRank.Member, await RankOf("Olaf"));
        Assert.Null((await With(g => g.InfoAsync(_ids["Olaf"], _ => false))).Guild!.Applications);   // members don't see them
        await Refused(GuildReasons.InsufficientRank, g => g.SetApplicationsOpenAsync(_ids["Olaf"], false));   // wards and up

        await Ok(g => g.RejectAsync(_ids["Lea"], apps[1].Id));
        Assert.Null(await RankOf("Mia"));
        Assert.Empty((await With(g => g.InfoAsync(_ids["Lea"], _ => false))).Guild!.Applications!);
    }

    [Fact]
    public async Task AHouse_IsPaidFromTheTreasury_OnePerGuildAndPlot_AndItsRoomsToo()
    {
        await Guild();
        const long silver = Myria.Mono.Lib.Guilds.GuildHallRules.Silver;
        await Refused(GuildReasons.NotEnoughInTreasury, g => g.AcquireHallAsync(_ids["Lea"], GuildPropertyType.House, 0, 1, 2, 9));
        await Refused(GuildReasons.InsufficientRank, g => g.AcquireHallAsync(_ids["Olaf"], GuildPropertyType.House, 0, 1, 2, 9));
        await Ok(g => g.DonateAsync(_ids["Olaf"], 260 * silver));
        await Ok(g => g.AcquireHallAsync(_ids["Lea"], GuildPropertyType.House, 0, 1, 2, 9));
        await Refused(GuildReasons.HasProperty, g => g.AcquireHallAsync(_ids["Lea"], GuildPropertyType.Base, 1, 1, 2, null));

        int guildId = (await With(g => g.MembershipAsync(_ids["Lea"])))!.GuildId;
        var hall = (await With(g => g.HallAsync(guildId)))!;
        Assert.Equal((GuildPropertyType.House, 0, 1f, 2f), (hall.Type, hall.Plot, hall.DoorX, hall.DoorZ));
        Assert.Equal(GuildRank.Member, Assert.Single(hall.Rooms, r => r.Key == GuildRoomType.GatheringPlace).Value);

        // Rooms: wards and up; 50 silver for the deposit leaves 10, too little for the treasury.
        await Refused(GuildReasons.InsufficientRank, g => g.BuildRoomAsync(_ids["Olaf"], GuildRoomType.Deposit, false));
        await Ok(g => g.BuildRoomAsync(_ids["Lea"], GuildRoomType.Deposit, false));
        await Refused(GuildReasons.RoomBuilt, g => g.BuildRoomAsync(_ids["Lea"], GuildRoomType.Deposit, false));
        await Refused(GuildReasons.NotEnoughInTreasury, g => g.BuildRoomAsync(_ids["Lea"], GuildRoomType.Treasury, false));
        await Refused(GuildReasons.MissingMaterials, g => g.BuildRoomAsync(_ids["Lea"], GuildRoomType.Treasury, true));   // a house's rooms cost coins
        var info = (await With(g => g.InfoAsync(_ids["Lea"], _ => false))).Guild!;
        Assert.Equal(10 * silver, info.Treasury);
        Assert.Equal([true, true, false, false, false], info.Hall!.Rooms.Select(r => r.Built));

        // Room ranks: wards and up, built rooms, members at least; the leader's office stays the leader's.
        await Ok(g => g.SetRoomRankAsync(_ids["Lea"], GuildRoomType.Deposit, GuildRank.Elite));
        await Refused(GuildReasons.InvalidRank, g => g.SetRoomRankAsync(_ids["Lea"], GuildRoomType.Deposit, GuildRank.Rookie));
        await Refused(GuildReasons.InvalidRank, g => g.SetRoomRankAsync(_ids["Lea"], GuildRoomType.LeaderOffice, GuildRank.Officer));
        await Refused(GuildReasons.RoomNotBuilt, g => g.SetRoomRankAsync(_ids["Lea"], GuildRoomType.Treasury, GuildRank.Member));

        // Another guild can't have the same plot; a base is free, its rooms come from materials.
        await Ok(g => g.CreateAsync(_ids["Nils"], "SB", "Stone Bears"));
        await Refused(GuildReasons.NoFreePlot, g => g.AcquireHallAsync(_ids["Nils"], GuildPropertyType.Base, 0, 50, 50, null));
        await Ok(g => g.AcquireHallAsync(_ids["Nils"], GuildPropertyType.Base, 1, 50, 50, null));
        await Refused(GuildReasons.MissingMaterials, g => g.BuildRoomAsync(_ids["Nils"], GuildRoomType.Deposit, false));
        await Ok(g => g.BuildRoomAsync(_ids["Nils"], GuildRoomType.Deposit, true));

        await Ok(g => g.DisbandAsync(_ids["Nils"]));
        Assert.Single(await With(g => g.HallsAsync()));                   // the base went with its guild
    }

    [Fact]
    public async Task DeletingTheLeader_PassesTheGuildOn()
    {
        await Guild();
        await Ok(g => g.PromoteAsync(_ids["Lea"], "Mia"));                // Mia outranks Olaf
        Assert.True((await _realm.ClientFor("u1").DeleteAsync("/api/characters/Lea")).IsSuccessStatusCode);
        Assert.Equal(GuildRank.Leader, await RankOf("Mia"));
        Assert.Equal(GuildRank.Member, await RankOf("Olaf"));
    }
}
