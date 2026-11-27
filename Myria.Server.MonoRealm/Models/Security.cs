namespace Myria.Server.MonoRealm.Models;

// Same rules as the classic realm (Myria.Server.ClassicRealm/Models), so the Auth server and the
// admin site treat both kinds of realm alike.

/// <summary>Bars an account from this realm. It can still log in at Auth and manage itself; it's
/// only refused here. A row means banned until <see cref="BannedUntil"/>; expired rows are ignored.</summary>
public class AccountBan
{
    public int Id { get; set; }
    public string Username { get; set; } = string.Empty;
    public DateTime BannedUntil { get; set; }
    public string? Reason { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>"Tokens of this account issued before <see cref="TokensValidAfter"/> are refused here."
/// Set by Auth after a password change or reset, so a session opened with the old password ends.</summary>
public class SessionRevocation
{
    public string Username { get; set; } = string.Empty;

    /// <summary>Whole seconds (UTC), the resolution of a JWT's "iat".</summary>
    public DateTime TokensValidAfter { get; set; }
}

public static class Bans
{
    /// <summary>"Permanent" is a far-future date, so every check stays a plain comparison.</summary>
    public static readonly DateTime Permanent = new(9999, 12, 31, 0, 0, 0, DateTimeKind.Utc);

    public static bool IsPermanent(DateTime until) => until >= Permanent;

    public static bool IsActive(DateTime? until, DateTime nowUtc) => until is not null && until > nowUtc;

    /// <summary>Null or non-positive minutes means permanent; at most ten years.</summary>
    public static DateTime UntilFromMinutes(int? minutes, DateTime nowUtc) =>
        minutes is > 0 ? nowUtc.AddMinutes(Math.Min(minutes.Value, 60 * 24 * 365 * 10)) : Permanent;
}
