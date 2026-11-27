using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Myria.Server.MonoRealm.Data;
using Myria.Server.MonoRealm.Models;

namespace Myria.Server.MonoRealm.Services;

/// <summary>
/// Per-account "tokens issued before X are no longer valid", set by Auth after a password change or
/// reset. Tokens are validated without calling Auth, so without this an old token kept working for
/// its whole lifetime. Checked on every authenticated request (Program.cs, OnTokenValidated), so it
/// answers from memory; the table only survives restarts. Same logic as the classic realm's.
/// </summary>
public class SessionRevocationService(IServiceScopeFactory scopes, IConfiguration config)
{
    private readonly ConcurrentDictionary<string, DateTime> _validAfter = new(StringComparer.OrdinalIgnoreCase);

    // A revocation only matters while a token issued before it can still be unexpired.
    private TimeSpan KeepFor =>
        TimeSpan.FromHours(Math.Max(1, config.GetValue("Jwt:ExpirationHours", 24))) + TimeSpan.FromHours(1);

    public async Task LoadAsync()
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonoRealmDbContext>();
        await PurgeExpiredAsync(db);
        foreach (var r in await db.SessionRevocations.AsNoTracking().ToListAsync())
            _validAfter[r.Username] = DateTime.SpecifyKind(r.TokensValidAfter, DateTimeKind.Utc);
    }

    /// <summary>Refuses the account's tokens issued before <paramref name="validAfterUtc"/> (Auth's
    /// clock, the same that writes "iat"). A later call never moves the cut-off backwards.</summary>
    public async Task RevokeAsync(string username, DateTime validAfterUtc)
    {
        var cutoff = TruncateToSeconds(validAfterUtc);

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonoRealmDbContext>();
        await PurgeExpiredAsync(db);

        var row = await db.SessionRevocations.FindAsync(username);
        if (row is null)
            db.SessionRevocations.Add(row = new SessionRevocation { Username = username, TokensValidAfter = cutoff });
        else if (cutoff > row.TokensValidAfter)
            row.TokensValidAfter = cutoff;
        await db.SaveChangesAsync();

        _validAfter.AddOrUpdate(username, row.TokensValidAfter,
            (_, existing) => existing > row.TokensValidAfter ? existing : row.TokensValidAfter);
    }

    /// <summary>False if the account's sessions were revoked after this token was issued. A token
    /// without "iat" is refused once the account has any revocation.</summary>
    public bool IsTokenAccepted(string? username, DateTime? issuedAtUtc)
    {
        if (string.IsNullOrEmpty(username) || !_validAfter.TryGetValue(username, out var validAfter))
            return true;
        return issuedAtUtc is not null && TruncateToSeconds(issuedAtUtc.Value) >= validAfter;
    }

    private async Task PurgeExpiredAsync(MonoRealmDbContext db)
    {
        var before = DateTime.UtcNow - KeepFor;
        var expired = await db.SessionRevocations.Where(r => r.TokensValidAfter < before).ToListAsync();
        if (expired.Count == 0) return;
        db.SessionRevocations.RemoveRange(expired);
        await db.SaveChangesAsync();
        foreach (var r in expired)
            _validAfter.TryRemove(r.Username, out _);
    }

    private static DateTime TruncateToSeconds(DateTime t)
    {
        var utc = t.Kind == DateTimeKind.Local ? t.ToUniversalTime() : DateTime.SpecifyKind(t, DateTimeKind.Utc);
        return new DateTime(utc.Ticks - utc.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
    }
}
