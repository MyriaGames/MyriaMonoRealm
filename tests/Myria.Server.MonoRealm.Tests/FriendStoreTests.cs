using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Myria.Mono.Lib.Characters;
using Myria.Mono.Lib.Net;
using Myria.Server.MonoRealm.Data;
using Myria.Server.MonoRealm.Models;
using Myria.Server.MonoRealm.Services;
using Xunit;

namespace Myria.Server.MonoRealm.Tests;

/// <summary>MP8: friends and blocks on the realm's database (the classic realm's rules).</summary>
public class FriendStoreTests : IAsyncLifetime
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
        foreach (var (user, name) in new[] { ("u1", "Lea"), ("u2", "Olaf"), ("u3", "Mia") })
            (await _realm.ClientFor(user).PostAsJsonAsync("/api/characters",
                new CreateCharacterRequest { Name = name, Race = race, Class = cls })).EnsureSuccessStatusCode();
        using var scope = _realm.Services.CreateScope();
        foreach (var c in scope.ServiceProvider.GetRequiredService<MonoRealmDbContext>().Characters) _ids[c.Name] = c.Id;
    }

    public Task DisposeAsync() { _realm.Dispose(); return Task.CompletedTask; }

    private async Task<T> With<T>(Func<FriendStore, Task<T>> act)
    {
        using var scope = _realm.Services.CreateScope();
        return await act(scope.ServiceProvider.GetRequiredService<FriendStore>());
    }

    private async Task Ok(Func<FriendStore, Task<FriendResult>> act) => Assert.Null((await With(act)).Error);
    private async Task Refused(string reason, Func<FriendStore, Task<FriendResult>> act) => Assert.Equal(reason, (await With(act)).Error);
    private Task<FriendsInfo> Info(string name) => With(f => f.InfoAsync(_ids[name], n => n == "Olaf" ? "Royas" : null, n => n == "Olaf"));

    [Fact]
    public async Task ARequest_IsAccepted_ByTheOtherSide_AndEitherSideCanEndIt()
    {
        await Refused(FriendReasons.Self, f => f.RequestAsync(_ids["Lea"], "lea"));
        await Refused(FriendReasons.NoSuchCharacter, f => f.RequestAsync(_ids["Lea"], "Nobody"));
        await Ok(f => f.RequestAsync(_ids["Lea"], "olaf"));
        await Refused(FriendReasons.AlreadyFriends, f => f.RequestAsync(_ids["Olaf"], "Lea"));   // one per pair, either way

        Assert.Equal(["Olaf"], (await Info("Lea")).Outgoing);
        Assert.Equal(["Lea"], (await Info("Olaf")).Incoming);
        await Refused(FriendReasons.NoRequest, f => f.AcceptAsync(_ids["Lea"], "Olaf"));         // only the one asked accepts
        await Ok(f => f.AcceptAsync(_ids["Olaf"], "Lea"));

        var lea = await Info("Lea");
        Assert.Equal(new FriendState("Olaf", 1, lea.Friends[0].Class, true, "Royas"), Assert.Single(lea.Friends));
        Assert.Empty(lea.Outgoing);
        Assert.Equal([_ids["Olaf"]], await With(f => f.FriendIdsAsync(_ids["Lea"])));

        await Ok(f => f.RemoveAsync(_ids["Olaf"], "Lea"));
        Assert.Empty((await Info("Lea")).Friends);
        await Refused(FriendReasons.NotFriends, f => f.RemoveAsync(_ids["Lea"], "Olaf"));
    }

    [Fact]
    public async Task ABlock_HidesTheBlocker_FromRequests_AndEndsTheFriendship()
    {
        await Ok(f => f.RequestAsync(_ids["Lea"], "Mia"));
        await Ok(f => f.AcceptAsync(_ids["Mia"], "Lea"));
        await Ok(f => f.BlockAsync(_ids["Mia"], "Lea"));
        await Refused(FriendReasons.AlreadyBlocked, f => f.BlockAsync(_ids["Mia"], "Lea"));
        Assert.Empty((await Info("Lea")).Friends);
        Assert.Equal(["Lea"], (await Info("Mia")).Blocked);
        Assert.Equal([_ids["Mia"]], await With(f => f.BlockedByAsync(_ids["Lea"])));

        await Refused(FriendReasons.NoSuchCharacter, f => f.RequestAsync(_ids["Lea"], "Mia"));   // Mia can't be found by Lea
        await Ok(f => f.UnblockAsync(_ids["Mia"], "Lea"));
        await Refused(FriendReasons.NotBlocked, f => f.UnblockAsync(_ids["Mia"], "Lea"));
        await Ok(f => f.RequestAsync(_ids["Lea"], "Mia"));
    }
}
