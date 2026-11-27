using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Myria.Server.MonoRealm.Data;
using Myria.Server.MonoRealm.Models;
using Myria.Server.MonoRealm.Services;

namespace Myria.Server.MonoRealm.Controllers;

/// <summary>
/// The internal operator API, with the same routes and wire shapes as the classic realm's, because
/// the Auth server calls it on every configured realm (account delete/rename, session revocation)
/// and the localhost admin site uses it for bans and lookups. Never called by game clients.
///
/// Before P2 there are no game connections: nobody is online and kicks find no one. P2 hooks the
/// tick loop's sessions in here (save before rename, kick on ban/revocation).
/// </summary>
[ApiController]
[Route("api/admin")]
public class AdminController(MonoRealmDbContext db, IConfiguration config, BanService bans,
    SessionRevocationService revocations) : ControllerBase
{
    private const string SecretHeader = "X-Internal-Secret";

    // Two gates, both required, as on the classic realm and Auth:
    // 1. the caller is on this machine (loopback, or the peer address equals the local one). Behind
    //    the same-host reverse proxy RemoteIpAddress is the real visitor (ForwardedHeaders), so
    //    proxied requests never pass; callers use the realm's internal address;
    // 2. the shared Admin:InternalSecret, compared in constant time.
    public static bool IsOnThisMachine(IPAddress? remote, IPAddress? local) =>
        remote is not null && (IPAddress.IsLoopback(remote) || (local is not null && remote.Equals(local)));

    private bool IsAuthorized()
    {
        var log = SecurityLog.For(HttpContext);
        var call = $"{Request.Method}:{Request.Path}";
        if (!IsOnThisMachine(HttpContext.Connection.RemoteIpAddress, HttpContext.Connection.LocalIpAddress))
        {
            SecurityLog.Warn(log, "realm.admin.denied", null, "refused", $"not-on-this-machine;{call}");
            return false;
        }

        var expected = config["Admin:InternalSecret"];
        var provided = Request.Headers[SecretHeader].ToString();
        var ok = !string.IsNullOrWhiteSpace(expected) && !string.IsNullOrEmpty(provided) &&
                 CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(provided), Encoding.UTF8.GetBytes(expected));
        if (!ok)
        {
            SecurityLog.Warn(log, "realm.admin.denied", null, "refused",
                $"{(string.IsNullOrEmpty(provided) ? "no-secret" : "wrong-secret")};{call}");
            return false;
        }

        if (!HttpMethods.IsGet(Request.Method))
            SecurityLog.Info(log, "realm.admin.call", null, "allowed", call);
        return true;
    }

    // ── Called by Auth ──────────────────────────────────────────────────────

    /// <summary>Account deleted at Auth: purge its characters. Any account ban stays, so deleting the
    /// account and registering the name again doesn't shed it.</summary>
    [HttpDelete("characters/{username}")]
    public async Task<IActionResult> DeleteAllForUser(string username)
    {
        if (!IsAuthorized()) return Forbid();
        var rows = await db.Characters.Where(c => c.UserId == username).ToListAsync();
        if (rows.Count > 0)
        {
            db.Characters.RemoveRange(rows);
            await db.SaveChangesAsync();
        }
        return NoContent();
    }

    /// <summary>Account renamed at Auth: its characters and its ban move to the new name.</summary>
    [HttpPut("characters/rename")]
    public async Task<IActionResult> RenameUser(RenameUserRequest req)
    {
        if (!IsAuthorized()) return Forbid();
        if (string.IsNullOrWhiteSpace(req.OldUsername) || string.IsNullOrWhiteSpace(req.NewUsername))
            return BadRequest();

        await using var tx = await db.Database.BeginTransactionAsync();
        var rows = await db.Characters.Where(c => c.UserId == req.OldUsername).ToListAsync();
        foreach (var row in rows)
            row.UserId = req.NewUsername;

        // Otherwise a banned player could rename their way out. A stale ban already on the new name
        // (left by a deleted account) is replaced.
        var ban = await db.AccountBans.SingleOrDefaultAsync(b => b.Username == req.OldUsername);
        if (ban is not null)
        {
            var stale = await db.AccountBans.SingleOrDefaultAsync(b => b.Username == req.NewUsername);
            if (stale is not null)
            {
                db.AccountBans.Remove(stale);
                await db.SaveChangesAsync(); // unique index: the stale row goes first
            }
            ban.Username = req.NewUsername;
        }

        if (rows.Count > 0 || ban is not null)
            await db.SaveChangesAsync();
        await tx.CommitAsync();
        return NoContent();
    }

    /// <summary>After a password change or reset: the account's tokens issued before
    /// TokensValidAfter (Auth's clock, Unix seconds) stop working here.</summary>
    [HttpPost("accounts/{username}/revoke-sessions")]
    public async Task<IActionResult> RevokeSessions(string username, RevokeSessionsRequest req)
    {
        if (!IsAuthorized()) return Forbid();
        if (req.TokensValidAfter <= 0 || req.TokensValidAfter > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
            return BadRequest();
        var validAfter = DateTimeOffset.FromUnixTimeSeconds(req.TokensValidAfter).UtcDateTime;
        // Not beyond normal clock drift into the future: that would lock the account out.
        if (string.IsNullOrWhiteSpace(username) || validAfter > DateTime.UtcNow.AddMinutes(5))
            return BadRequest();

        await revocations.RevokeAsync(username, validAfter);
        return Ok(new { kicked = false });
    }

    // ── Used by the localhost admin site ────────────────────────────────────

    [HttpGet("online")]
    public IActionResult Online() => IsAuthorized() ? Ok(Array.Empty<OnlinePlayer>()) : Forbid();

    [HttpPost("accounts/{username}/kick")]
    public IActionResult Kick(string username) => IsAuthorized() ? Ok(new { kicked = false }) : Forbid();

    [HttpGet("accounts/{username}")]
    public async Task<IActionResult> GetAccount(string username)
    {
        if (!IsAuthorized()) return Forbid();
        var now = DateTime.UtcNow;
        var rows = await db.Characters.AsNoTracking()
            .Where(c => c.UserId == username).OrderBy(c => c.Name).ToListAsync();
        var accountBan = await db.AccountBans.AsNoTracking().SingleOrDefaultAsync(b => b.Username == username);

        return Ok(new RealmAccountInfo(
            username, Online: false, OnlineCharacter: null,
            accountBan is null ? null : RealmBanInfo.From(accountBan.BannedUntil, accountBan.Reason, now),
            rows.Select(c => ToInfo(c, now)).ToList()));
    }

    [HttpGet("characters/search")]
    public async Task<IActionResult> SearchCharacters(string q, int take = 25)
    {
        if (!IsAuthorized()) return Forbid();
        if (string.IsNullOrWhiteSpace(q)) return Ok(Array.Empty<RealmCharacterInfo>());
        // LIKE, not Contains: EF turns Contains into SQLite's instr(), which is case-sensitive even on
        // a NOCASE column, so "ari" wouldn't find "Aria". The pattern's own wildcards are escaped.
        var pattern = "%" + q.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
        var now = DateTime.UtcNow;
        var rows = await db.Characters.AsNoTracking()
            .Where(c => EF.Functions.Like(c.Name, pattern, "\\")).OrderBy(c => c.Name)
            .Take(Math.Clamp(take, 1, 100)).ToListAsync();
        return Ok(rows.Select(c => ToInfo(c, now)));
    }

    [HttpGet("bans")]
    public async Task<IActionResult> ActiveBans()
    {
        if (!IsAuthorized()) return Forbid();
        var now = DateTime.UtcNow;
        var accounts = await db.AccountBans.AsNoTracking()
            .Where(b => b.BannedUntil > now).OrderBy(b => b.Username).ToListAsync();
        var characters = await db.Characters.AsNoTracking()
            .Where(c => c.BannedUntil > now).OrderBy(c => c.Name).ToListAsync();

        return Ok(new RealmBansInfo(
            accounts.Select(b => new AccountBanInfo(
                b.Username, new RealmBanInfo(b.BannedUntil, Bans.IsPermanent(b.BannedUntil), b.Reason))).ToList(),
            characters.Select(c => new CharacterBanInfo(
                c.Name, c.UserId, new RealmBanInfo(c.BannedUntil!.Value, Bans.IsPermanent(c.BannedUntil.Value), c.BanReason))).ToList()));
    }

    [HttpPut("accounts/{username}/ban")]
    public async Task<IActionResult> BanAccount(string username, BanRequest req)
    {
        if (!IsAuthorized()) return Forbid();
        var ban = await bans.BanAccountAsync(username, req.Minutes, req.Reason);
        return Ok(new { ban = new RealmBanInfo(ban.Until, Bans.IsPermanent(ban.Until), ban.Reason), kicked = false });
    }

    [HttpDelete("accounts/{username}/ban")]
    public async Task<IActionResult> LiftAccountBan(string username) =>
        !IsAuthorized() ? Forbid() : await bans.LiftAccountBanAsync(username) ? NoContent() : NotFound();

    [HttpPut("characters/{name}/ban")]
    public async Task<IActionResult> BanCharacter(string name, BanRequest req)
    {
        if (!IsAuthorized()) return Forbid();
        if (await bans.BanCharacterAsync(name, req.Minutes, req.Reason) is not var (_, ban))
            return NotFound();
        return Ok(new { ban = new RealmBanInfo(ban.Until, Bans.IsPermanent(ban.Until), ban.Reason), kicked = false });
    }

    [HttpDelete("characters/{name}/ban")]
    public async Task<IActionResult> LiftCharacterBan(string name) =>
        !IsAuthorized() ? Forbid() : await bans.LiftCharacterBanAsync(name) is null ? NotFound() : NoContent();

    private static RealmCharacterInfo ToInfo(MonoCharacter c, DateTime now) =>
        new(c.Name, c.UserId, c.Level, c.Class, c.Race, c.LastSaved, Online: false,
            RealmBanInfo.From(c.BannedUntil, c.BanReason, now));
}
