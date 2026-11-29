using System.Net;
using Myria.Server.MonoRealm.Services;
using Xunit;

namespace Myria.Server.MonoRealm.Tests;

/// <summary>Outdated Myria World clients are refused with 426 and a readable message.</summary>
public class ClientVersionGateTests
{
    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("garbage", true)]
    [InlineData("0.3.4", true)]
    [InlineData("0.3.5", false)]
    [InlineData("0.3.5.9", false)]   // the fourth part doesn't count
    [InlineData("0.4.0", false)]
    public void IsOutdated_ComparesMajorMinorPatch(string? client, bool outdated) =>
        Assert.Equal(outdated, ClientVersionGate.IsOutdated(client, new Version(0, 3, 5)));

    [Fact]
    public void Required_PrefersTheConfiguredMinimum_ThenTheInstalledMarker_ElseNothing()
    {
        Assert.Equal(new Version(0, 3, 2), ClientVersionGate.Required("0.3.2", "0.3.9"));
        Assert.Equal(new Version(0, 3, 9), ClientVersionGate.Required(null, "0.3.9\n"));
        Assert.Null(ClientVersionGate.Required(null, null));   // dev: not enforced
    }

    [Fact]
    public async Task TheRealm_RefusesOldOrMissingVersions_ButNotTheOperatorApi()
    {
        using var realm = new RealmFactory { MinimumClientVersion = "0.3.5" };

        var none = realm.ClientFor("alice");
        var refused = await none.GetAsync("/api/characters");
        Assert.Equal(HttpStatusCode.UpgradeRequired, refused.StatusCode);
        Assert.Contains("out of date", await refused.Content.ReadAsStringAsync());

        var old = realm.ClientFor("alice");
        old.DefaultRequestHeaders.Add(ClientVersionGate.Header, "0.3.4");
        Assert.Equal(HttpStatusCode.UpgradeRequired, (await old.GetAsync("/api/characters")).StatusCode);

        var current = realm.ClientFor("alice");
        current.DefaultRequestHeaders.Add(ClientVersionGate.Header, "0.3.5");
        Assert.Equal(HttpStatusCode.OK, (await current.GetAsync("/api/characters")).StatusCode);

        // The world hub's negotiate endpoint is gated too.
        Assert.Equal(HttpStatusCode.UpgradeRequired, (await none.PostAsync("/hubs/world/negotiate?negotiateVersion=1", null)).StatusCode);

        // The public status the website polls stays open.
        Assert.Equal(HttpStatusCode.OK, (await realm.CreateClient().GetAsync("/api/status")).StatusCode);

        // Auth server and admin site call the operator API without a client version.
        Assert.Equal(HttpStatusCode.OK, (await realm.AdminClient().GetAsync("/api/admin/bans")).StatusCode);
    }

    [Fact]
    public async Task WithoutAMinimum_NothingIsEnforced()
    {
        using var realm = new RealmFactory();
        Assert.Equal(HttpStatusCode.OK, (await realm.ClientFor("alice").GetAsync("/api/characters")).StatusCode);
    }
}
