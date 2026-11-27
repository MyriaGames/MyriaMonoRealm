using System.Net;
using System.Net.Http.Json;
using Myria.Lib.Core.Entities.Characters;
using Myria.Mono.Lib.Characters;
using Myria.Server.MonoRealm.Models;
using Xunit;

namespace Myria.Server.MonoRealm.Tests;

/// <summary>
/// The operator API: Auth calls it on every configured realm (account delete/rename, session
/// revocation), the admin site uses it for bans and lookups. Same routes and gates as the classic realm.
/// </summary>
public class AdminTests : IDisposable
{
    private readonly RealmFactory _realm = new();
    private readonly HttpClient _alice;
    private readonly HttpClient _admin;

    public AdminTests()
    {
        _alice = _realm.ClientFor("alice");
        _admin = _realm.AdminClient();
    }

    public void Dispose() => _realm.Dispose();

    private async Task CreateAsync(HttpClient client, string name)
    {
        var race = RaceProfile.All.Keys.First(r => ClassProfile.All.Keys.Any(c => CharacterCreation.IsSelectableClass(r, c)));
        var cls = ClassProfile.All.Keys.First(c => CharacterCreation.IsSelectableClass(race, c));
        var resp = await client.PostAsJsonAsync("/api/characters", new CreateCharacterRequest { Name = name, Race = race, Class = cls });
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
    }

    private async Task<List<string>> NamesOf(HttpClient client) =>
        (await client.GetFromJsonAsync<List<CharacterSummary>>("/api/characters") ?? []).Select(c => c.Name).ToList();

    [Fact]
    public async Task WithoutTheSecret_WithAWrongOne_OrFromAnotherMachine_IsRefused()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await _realm.AdminClient(secret: null).GetAsync("/api/admin/bans")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _realm.AdminClient(secret: "wrong").GetAsync("/api/admin/bans")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await _realm.AdminClient(remoteIp: "203.0.113.7").GetAsync("/api/admin/bans")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _admin.GetAsync("/api/admin/bans")).StatusCode);
    }

    [Fact]
    public async Task AccountDeletedAtAuth_PurgesItsCharactersOnly()
    {
        await CreateAsync(_alice, "Aria");
        var bob = _realm.ClientFor("bob");
        await CreateAsync(bob, "Bram");

        Assert.Equal(HttpStatusCode.NoContent, (await _admin.DeleteAsync("/api/admin/characters/alice")).StatusCode);
        Assert.Empty(await NamesOf(_alice));
        Assert.Equal(["Bram"], await NamesOf(bob));
    }

    [Fact]
    public async Task AccountRenamedAtAuth_TakesItsCharactersAndItsBan()
    {
        await CreateAsync(_alice, "Aria");
        await _admin.PutAsJsonAsync("/api/admin/accounts/alice/ban", new BanRequest { Reason = "test" });

        var resp = await _admin.PutAsJsonAsync("/api/admin/characters/rename",
            new RenameUserRequest { OldUsername = "alice", NewUsername = "alicia" });
        Assert.Equal(HttpStatusCode.NoContent, resp.StatusCode);

        var account = await _admin.GetFromJsonAsync<RealmAccountInfo>("/api/admin/accounts/alicia");
        Assert.Equal(["Aria"], account!.Characters.Select(c => c.Name));
        Assert.NotNull(account.Ban);
        Assert.Empty((await _admin.GetFromJsonAsync<RealmAccountInfo>("/api/admin/accounts/alice"))!.Characters);
    }

    [Fact]
    public async Task RevokedSessions_OldTokensFail_NewOnesWork()
    {
        var issuedBefore = DateTime.UtcNow.AddMinutes(-10);
        var oldSession = _realm.ClientFor("alice", issuedBefore);
        Assert.Equal(HttpStatusCode.OK, (await oldSession.GetAsync("/api/characters")).StatusCode);

        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds();
        var resp = await _admin.PostAsJsonAsync("/api/admin/accounts/alice/revoke-sessions",
            new RevokeSessionsRequest { TokensValidAfter = cutoff });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await oldSession.GetAsync("/api/characters")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _realm.ClientFor("alice").GetAsync("/api/characters")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _realm.ClientFor("bob", issuedBefore).GetAsync("/api/characters")).StatusCode);
    }

    [Fact]
    public async Task RevocationInTheFuture_IsRefused()
    {
        var resp = await _admin.PostAsJsonAsync("/api/admin/accounts/alice/revoke-sessions",
            new RevokeSessionsRequest { TokensValidAfter = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds() });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task AccountBan_LocksTheAccountOut_UntilLifted()
    {
        await CreateAsync(_alice, "Aria");
        await _admin.PutAsJsonAsync("/api/admin/accounts/alice/ban", new BanRequest { Minutes = 60, Reason = "spam" });
        var refused = await _alice.GetAsync("/api/characters");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("AccountBanned", await refused.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.NoContent, (await _admin.DeleteAsync("/api/admin/accounts/alice/ban")).StatusCode);
        Assert.Equal(["Aria"], await NamesOf(_alice));
    }

    [Fact]
    public async Task CharacterBan_BlocksLoadAndDelete_OfThatCharacterOnly()
    {
        await CreateAsync(_alice, "Aria");
        await CreateAsync(_alice, "Brin");
        Assert.Equal(HttpStatusCode.OK,
            (await _admin.PutAsJsonAsync("/api/admin/characters/Aria/ban", new BanRequest())).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await _alice.GetAsync("/api/characters/Aria")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _alice.DeleteAsync("/api/characters/Aria")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _alice.GetAsync("/api/characters/Brin")).StatusCode);

        var bans = await _admin.GetFromJsonAsync<RealmBansInfo>("/api/admin/bans");
        var ban = Assert.Single(bans!.Characters);
        Assert.Equal(("Aria", "alice", true), (ban.Character, ban.Username, ban.Ban.Permanent));

        Assert.Equal(HttpStatusCode.NoContent, (await _admin.DeleteAsync("/api/admin/characters/Aria/ban")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _alice.GetAsync("/api/characters/Aria")).StatusCode);
    }

    [Fact]
    public async Task Search_AndOnline_UseTheClassicRealmsShapes()
    {
        await CreateAsync(_alice, "Aria");
        var found = await _admin.GetFromJsonAsync<List<RealmCharacterInfo>>("/api/admin/characters/search?q=ari");
        var hit = Assert.Single(found!);
        Assert.Equal(("Aria", "alice", 1, false), (hit.Name, hit.Username, hit.Level, hit.Online));

        Assert.Empty(await _admin.GetFromJsonAsync<List<OnlinePlayer>>("/api/admin/online") ?? []);
    }
}
