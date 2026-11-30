using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Myria.Lib.Core.Entities.Characters;
using Myria.Lib.Core.Systems.Enums;
using Myria.Mono.Lib.Characters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Myria.Server.MonoRealm.Data;
using Myria.Server.MonoRealm.Models;
using Myria.Server.MonoRealm.Services;
using Xunit;

namespace Myria.Server.MonoRealm.Tests;

/// <summary>P1: the account's characters on the Mono realm (list, create, load, delete).</summary>
public class CharactersTests : IDisposable
{
    private readonly RealmFactory _realm = new();
    private readonly HttpClient _alice;

    public CharactersTests() => _alice = _realm.ClientFor("alice"); // starts the realm: game data is loaded

    public void Dispose() => _realm.Dispose();

    private static (string Race, string Class) ValidPair()
    {
        foreach (var race in RaceProfile.All.Keys)
            foreach (var cls in ClassProfile.All.Keys)
                if (CharacterCreation.IsSelectableClass(race, cls))
                    return (race, cls);
        throw new InvalidOperationException("No selectable race/class pair in the game data.");
    }

    private static Task<HttpResponseMessage> Create(HttpClient client, string name, string? race = null, string? cls = null)
    {
        var (r, c) = ValidPair();
        return client.PostAsJsonAsync("/api/characters",
            new CreateCharacterRequest { Name = name, Race = race ?? r, Class = cls ?? c });
    }

    private static async Task<string?> Code(HttpResponseMessage resp)
    {
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    [Fact]
    public async Task Create_ThenList_ThenLoad_GivesTheCharacterBuiltByTheSharedRules()
    {
        var (race, cls) = ValidPair();
        var created = await Create(_alice, "Aria", race, cls);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var list = await _alice.GetFromJsonAsync<List<CharacterSummary>>("/api/characters");
        Assert.Equal([new CharacterSummary("Aria", race, cls, 1)], list);

        var json = await _alice.GetStringAsync("/api/characters/Aria");
        var loaded = CharacterJson.Deserialize(json);
        var expected = CharacterCreation.CreateNew("Aria", race, cls);
        Assert.NotNull(loaded);
        Assert.Equal(("Aria", race, cls, 1), (loaded.Name, loaded.Race, loaded.Class, loaded.Level));
        Assert.Equal(expected.MaxHealth, loaded.MaxHealth);
        Assert.Equal(loaded.MaxHealth, loaded.CurrentHealth);
        Assert.Equal(expected.Skills.Count, loaded.Skills.Count);
    }

    [Fact]
    public async Task WithoutAToken_OrWithAForeignKey_EverythingIsRefused()
    {
        var anonymous = _realm.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/characters")).StatusCode);

        var forged = _realm.CreateClient();
        forged.DefaultRequestHeaders.Authorization =
            new("Bearer", RealmFactory.Token("alice", key: "some-other-key-that-is-at-least-32-bytes!!"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await forged.GetAsync("/api/characters")).StatusCode);
    }

    [Theory]
    [InlineData("Bad Name", "name_invalid")]
    [InlineData("../evil", "name_invalid")]
    [InlineData("ThisNameIsWayTooLong", "name_too_long")]
    public async Task BadNames_AreRefusedWithACode(string name, string code)
    {
        var resp = await Create(_alice, name);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Equal(code, await Code(resp));
    }

    [Fact]
    public async Task UnknownRace_RunicMage_AndForbiddenClasses_AreRefused()
    {
        var (race, _) = ValidPair();
        Assert.Equal("race_invalid", await Code(await Create(_alice, "Ann", race: "Dragon")));
        Assert.Equal("class_invalid", await Code(await Create(_alice, "Ann", race, CharacterClass.RunicMage)));

        var forbidden = RaceProfile.All.FirstOrDefault(r => r.Value.ForbiddenClasses.Count > 0);
        if (forbidden.Value is not null)
            Assert.Equal("class_invalid",
                await Code(await Create(_alice, "Ann", forbidden.Key, forbidden.Value.ForbiddenClasses.First())));

        Assert.Empty(await _alice.GetFromJsonAsync<List<CharacterSummary>>("/api/characters") ?? []);
    }

    [Fact]
    public async Task Names_AreUniqueAcrossAccounts_IgnoringCase()
    {
        Assert.Equal(HttpStatusCode.Created, (await Create(_alice, "Aria")).StatusCode);
        var bob = _realm.ClientFor("bob");
        var resp = await Create(bob, "ARIA");
        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
        Assert.Equal("name_taken", await Code(resp));
    }

    [Fact]
    public async Task Names_AreUniqueIgnoringAccents_ButKeepThemForDisplay()
    {
        Assert.Equal(HttpStatusCode.Created, (await Create(_alice, "Émile")).StatusCode);
        var bob = _realm.ClientFor("bob");
        foreach (var clash in new[] { "emile", "ÉMILE", "Emîle" })
        {
            var resp = await Create(bob, clash);
            Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
            Assert.Equal("name_taken", await Code(resp));
        }
        Assert.Equal(HttpStatusCode.Created, (await Create(_alice, "Søren")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Create(bob, "Soren")).StatusCode);
        Assert.Contains("Émile", await _alice.GetStringAsync("/api/characters"));
    }

    [Fact]
    public async Task Backfill_KeysOldRows_AndSkipsOldCollisionsInsteadOfFailing()
    {
        Assert.Equal(HttpStatusCode.Created, (await Create(_alice, "Émile")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await Create(_alice, "Noor")).StatusCode);
        using var scope = _realm.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonoRealmDbContext>();
        // As if from before NameKey: no keys, and a second "emile" got in while NOCASE was the only rule.
        foreach (var c in db.Characters) c.NameKey = null;
        db.Characters.Add(new MonoCharacter { UserId = "bob", Name = "emile", Race = "x", Class = "y", Data = "{}" });
        db.SaveChanges();

        Assert.Equal(["emile"], NameKeyBackfill.Run(db));
        var keys = db.Characters.AsNoTracking().ToDictionary(c => c.Name, c => c.NameKey);
        Assert.Equal("EMILE", keys["Émile"]);
        Assert.Equal("NOOR", keys["Noor"]);
        Assert.Null(keys["emile"]);
        Assert.Equal(["emile"], NameKeyBackfill.Run(db));   // still reported at every start, nothing else changes
    }

    [Fact]
    public async Task AnAccountHasAtMostFiveCharacters()
    {
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Created, (await Create(_alice, $"Hero{i}")).StatusCode);
        var resp = await Create(_alice, "Hero5");
        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
        Assert.Equal("too_many", await Code(resp));
    }

    [Fact]
    public async Task AnotherAccount_CannotSeeLoadOrDeleteTheCharacter()
    {
        await Create(_alice, "Aria");
        var bob = _realm.ClientFor("bob");
        Assert.Empty(await bob.GetFromJsonAsync<List<CharacterSummary>>("/api/characters") ?? []);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync("/api/characters/Aria")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.DeleteAsync("/api/characters/Aria")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _alice.GetAsync("/api/characters/Aria")).StatusCode);
    }

    [Fact]
    public async Task Delete_RemovesTheCharacter_AndFreesTheName()
    {
        await Create(_alice, "Aria");
        Assert.Equal(HttpStatusCode.NoContent, (await _alice.DeleteAsync("/api/characters/Aria")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _alice.GetAsync("/api/characters/Aria")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await Create(_realm.ClientFor("bob"), "Aria")).StatusCode);
    }

    [Fact]
    public async Task Status_IsAnonymous()
    {
        var resp = await _realm.CreateClient().GetFromJsonAsync<JsonElement>("/api/status");
        Assert.Equal(0, resp.GetProperty("playerCount").GetInt32());
    }
}
