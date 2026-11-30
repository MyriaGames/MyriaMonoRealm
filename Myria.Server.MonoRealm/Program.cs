using System.Net;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Myria.Lib.Core.Services;
using Myria.Lib.Core.Services.Manager;
using Myria.Server.MonoRealm.Controllers;
using Myria.Server.MonoRealm.Data;
using Myria.Server.MonoRealm.Services;
using Myria.Server.MonoRealm.World;
using Myria.Mono.Lib.Net;

// Myria.Lib loads its game data relative to the working directory (Data/common/...), and this
// realm's database path is relative too: anchor both to the output folder, wherever it's started from.
Directory.SetCurrentDirectory(AppContext.BaseDirectory);

var builder = WebApplication.CreateBuilder(args);

// ── Production guards (same as the classic realm) ──────────────────────────
// The committed appsettings.json is public, so its secrets are placeholders; real ones come from
// environment variables. Production must also be HTTPS-only.
if (builder.Environment.IsProduction())
{
    var jwtKey_ = builder.Configuration["Jwt:Key"];
    if (ProductionSecrets.IsPlaceholder(jwtKey_))
        throw new InvalidOperationException(
            "Jwt:Key is still the dev placeholder (or unset) while running in Production. Set Jwt__Key " +
            "(the same secret as the Auth server) before starting this realm.");
    if (Encoding.UTF8.GetByteCount(jwtKey_!) < 32)
        throw new InvalidOperationException("Jwt:Key is shorter than 32 bytes. Use the same long secret as the Auth server.");
    if (ProductionSecrets.IsPlaceholder(builder.Configuration["Admin:InternalSecret"]))
        throw new InvalidOperationException(
            "Admin:InternalSecret is still the dev placeholder (or unset) while running in Production. " +
            "Set Admin__InternalSecret (the same secret as the Auth server).");

    var certPath = builder.Configuration["Kestrel:Endpoints:Https:Certificate:Path"];
    if (string.IsNullOrWhiteSpace(builder.Configuration["Kestrel:Endpoints:Https:Url"]) ||
        string.IsNullOrWhiteSpace(certPath) ||
        string.IsNullOrWhiteSpace(builder.Configuration["Kestrel:Endpoints:Https:Certificate:Password"]))
        throw new InvalidOperationException(
            "No Kestrel:Endpoints:Https (with a Certificate:Path/Password) is configured while running in " +
            "Production. This realm would otherwise serve Bearer tokens over plain HTTP.");
    if (!File.Exists(Path.IsPathRooted(certPath) ? certPath : Path.Combine(AppContext.BaseDirectory, certPath)))
        throw new InvalidOperationException($"Kestrel:Endpoints:Https:Certificate:Path '{certPath}' does not exist.");
}

// ── Database: a local SQLite file, path resolved against the output folder ──
var sqlite = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(
    builder.Configuration.GetConnectionString("DefaultConnection"));
if (!Path.IsPathRooted(sqlite.DataSource) && !sqlite.DataSource.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
{
    sqlite.DataSource = Path.Combine(AppContext.BaseDirectory, sqlite.DataSource);
    Directory.CreateDirectory(Path.GetDirectoryName(sqlite.DataSource)!);
}
builder.Services.AddDbContext<MonoRealmDbContext>(opt => opt.UseSqlite(sqlite.ConnectionString));

builder.Services.AddScoped<BanService>();
builder.Services.AddScoped<CharacterStore>();
builder.Services.AddScoped<GuildStore>();
builder.Services.AddScoped<FriendStore>();
builder.Services.AddSingleton<SessionRevocationService>();

// The world (P2): one authoritative simulation, ticked by a hosted service; players connect to it
// through WorldHub. Built after the game data has loaded (below), when the host starts.
builder.Services.AddSignalR();
builder.Services.AddSingleton<WorldHost>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<WorldHost>());

// ── Rate limits (same numbers as the classic realm) ─────────────────────────
builder.Services.AddRateLimiter(opt =>
{
    opt.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    opt.AddPolicy("public", ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    // Per account, not per IP: callers here have proven who they are, and players behind one NAT
    // must not share a bucket.
    opt.AddPolicy("authenticated", ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.User.Identity?.Name ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

// Loopback is trusted by default; a reverse proxy elsewhere goes in ForwardedHeaders:TrustedProxies.
var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor };
foreach (var proxy in builder.Configuration.GetSection("ForwardedHeaders:TrustedProxies").Get<string[]>() ?? [])
    if (IPAddress.TryParse(proxy, out var proxyIp))
        forwarded.KnownProxies.Add(proxyIp);

// ── Auth: the Auth server's JWTs, validated with the shared key (no call back to Auth) ──
var jwtKey = builder.Configuration["Jwt:Key"]!;
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(opt =>
    {
        opt.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = builder.Configuration["Jwt:Issuer"],
            ValidAudience = builder.Configuration["Jwt:Audience"],
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey))
        };
        opt.Events = new JwtBearerEvents
        {
            // P2's game connection (SignalR/WebSocket) can't send headers: the token comes as
            // ?access_token=..., accepted only on /hubs.
            OnMessageReceived = ctx =>
            {
                var token = ctx.Request.Query["access_token"];
                if (!string.IsNullOrEmpty(token) && ctx.HttpContext.Request.Path.StartsWithSegments("/hubs"))
                    ctx.Token = token;
                return Task.CompletedTask;
            },
            // Signature and lifetime are fine; now refuse tokens issued before a password change.
            OnTokenValidated = ctx =>
            {
                var issuedAt = ctx.SecurityToken switch
                {
                    Microsoft.IdentityModel.JsonWebTokens.JsonWebToken j => j.IssuedAt,
                    System.IdentityModel.Tokens.Jwt.JwtSecurityToken t => t.IssuedAt,
                    _ => DateTime.MinValue
                };
                var revocations = ctx.HttpContext.RequestServices.GetRequiredService<SessionRevocationService>();
                if (!revocations.IsTokenAccepted(ctx.Principal?.Identity?.Name,
                        issuedAt == DateTime.MinValue ? null : issuedAt))
                {
                    SecurityLog.Warn(SecurityLog.For(ctx.HttpContext), "realm.token.rejected",
                        ctx.Principal?.Identity?.Name, "refused", "revoked");
                    ctx.Fail("Session revoked (password changed).");
                }
                return Task.CompletedTask;
            },
            OnAuthenticationFailed = ctx =>
            {
                var reason = SecurityLog.TokenRejectionReason(ctx.Exception);
                var log = SecurityLog.For(ctx.HttpContext);
                if (reason == "expired") SecurityLog.Info(log, "realm.token.rejected", null, "refused", reason);
                else SecurityLog.Warn(log, "realm.token.rejected", null, "refused", reason);
                return Task.CompletedTask;
            }
        };
    });
builder.Services.AddAuthorization();
builder.Services.AddControllers(opt => opt.Filters.Add<RejectBannedAccountFilter>())
    .AddJsonOptions(opt => opt.JsonSerializerOptions.PropertyNameCaseInsensitive = true);

var app = builder.Build();

app.Logger.LogInformation("Myria.Server.MonoRealm starting - version {Version}",
    typeof(Program).Assembly.GetName().Version);
if (app.Environment.IsProduction())
    foreach (var url in PlainHttpEndpoints.ReachableFromNetwork(builder.Configuration))
        app.Logger.LogWarning(
            "PLAIN HTTP ON THE NETWORK: endpoint {Url} is unencrypted and not bound to loopback. Bind it to " +
            "127.0.0.1 behind a local TLS proxy, or session tokens cross the network in clear text.", url);

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<MonoRealmDbContext>();
    db.Database.Migrate();
    foreach (var dup in NameKeyBackfill.Run(db))
        app.Logger.LogWarning("Name {Name} collides with another once accents and case are ignored; it keeps no NameKey.", dup);
}
await app.Services.GetRequiredService<SessionRevocationService>().LoadAsync();

// Game content (races, classes, items, rooms, quests ...) from Myria.Lib's shared JSON, the same way
// the Mono client loads it offline (WorldDataService.Load).
GameService.InitializeGame();
QuestManager.LoadQuests();

app.UseForwardedHeaders(forwarded);
// Outdated Myria World clients are refused (see ClientVersionGate) - before auth and rate limiting,
// so they get the readable "please update" answer rather than some later error.
var versionMarker = Path.Combine(AppContext.BaseDirectory, ".installed_version");
Myria.Server.MonoRealm.Services.ClientVersionGate.Use(app, Myria.Server.MonoRealm.Services.ClientVersionGate.Required(
    app.Configuration["Clients:MinimumVersion"],
    File.Exists(versionMarker) ? File.ReadAllText(versionMarker) : null));
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapControllers();
app.MapHub<WorldHub>(WorldHubNames.Path);

app.Run();

/// <summary>Visible to the integration tests' WebApplicationFactory.</summary>
public partial class Program;
