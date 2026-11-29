using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Xunit;

// Myria.Lib's game data lives in process-wide statics, and every realm instance loads it at startup.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Myria.Server.MonoRealm.Tests;

/// <summary>
/// The real realm pipeline (JWT, filters, rate limits, controllers, EF Core on SQLite) in memory,
/// with a private database file per instance. Tokens are minted the way the Auth server does.
/// </summary>
public sealed class RealmFactory : WebApplicationFactory<Program>
{
    public const string JwtKey = "test-jwt-key-that-is-at-least-32-bytes-long!";
    public const string Issuer = "MyriaServer";
    public const string Audience = "MyriaClient";
    public const string AdminSecret = "test-internal-secret";

    /// <summary>Header the test middleware reads to pretend a request came from another machine.</summary>
    public const string RemoteIpHeader = "X-Test-Remote-Ip";

    /// <summary>Set before the first request to turn the client version gate on.</summary>
    public string? MinimumClientVersion { get; init; }

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"monorealm-test-{Guid.NewGuid():N}.db");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseContentRoot(AppContext.BaseDirectory);
        builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={_dbPath}");
        builder.UseSetting("Jwt:Key", JwtKey);
        builder.UseSetting("Jwt:Issuer", Issuer);
        builder.UseSetting("Jwt:Audience", Audience);
        builder.UseSetting("Jwt:ExpirationHours", "24");
        builder.UseSetting("Admin:InternalSecret", AdminSecret);
        if (MinimumClientVersion is { } min) builder.UseSetting("Clients:MinimumVersion", min);
        // TestServer has no peer address; the operator API wants a local one.
        builder.ConfigureServices(s => s.AddTransient<IStartupFilter, FakeRemoteIpStartupFilter>());
    }

    /// <summary>A client acting as the Auth-issued session of <paramref name="username"/>.</summary>
    public HttpClient ClientFor(string username, DateTime? issuedAtUtc = null)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(username, issuedAtUtc));
        return client;
    }

    /// <summary>A client calling the operator API from this machine with the shared secret.</summary>
    public HttpClient AdminClient(string? secret = AdminSecret, string? remoteIp = null)
    {
        var client = CreateClient();
        if (secret is not null) client.DefaultRequestHeaders.Add("X-Internal-Secret", secret);
        if (remoteIp is not null) client.DefaultRequestHeaders.Add(RemoteIpHeader, remoteIp);
        return client;
    }

    public static string Token(string username, DateTime? issuedAtUtc = null, string key = JwtKey)
    {
        var now = issuedAtUtc ?? DateTime.UtcNow;
        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, "1"),
            new Claim(JwtRegisteredClaimNames.UniqueName, username),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new Claim(JwtRegisteredClaimNames.Iat, new DateTimeOffset(now).ToUnixTimeSeconds().ToString(),
                ClaimValueTypes.Integer64),
        };
        var token = new JwtSecurityToken(Issuer, Audience, claims, notBefore: now.AddMinutes(-1),
            expires: now.AddHours(24),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)),
                SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { /* temp file, best effort */ }
    }

    private sealed class FakeRemoteIpStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((HttpContext ctx, Func<Task> nextMw) =>
            {
                ctx.Connection.RemoteIpAddress = ctx.Request.Headers.TryGetValue(RemoteIpHeader, out var ip)
                    ? IPAddress.Parse(ip.ToString())
                    : IPAddress.Loopback;
                return nextMw();
            });
            next(app);
        };
    }
}
