using System.ComponentModel.DataAnnotations;

namespace Myria.Server.MonoRealm.Models;

// ── Game client (Mono) ──────────────────────────────────────────────────────

/// <summary>One row of the character list.</summary>
public record CharacterSummary(string Name, string Race, string Class, int Level);

/// <summary>Everything the client decides about a new character. The starting state is built here.</summary>
public class CreateCharacterRequest
{
    // The real rule (letters, digits, '_' and '-', at most 18) is CharacterCreation.CheckName, shared
    // with the client and answered with a code the client can show; this only bounds the input.
    [Required, MaxLength(50)]
    public string Name { get; set; } = string.Empty;

    [Required, MaxLength(50)]
    public string Race { get; set; } = string.Empty;

    [Required, MaxLength(50)]
    public string Class { get; set; } = string.Empty;
}

// ── Operator API: the same wire shapes as the classic realm's, so the admin site reads both ──

public record RealmBanInfo(DateTime Until, bool Permanent, string? Reason)
{
    public static RealmBanInfo? From(DateTime? until, string? reason, DateTime nowUtc) =>
        Bans.IsActive(until, nowUtc) ? new RealmBanInfo(until!.Value, Bans.IsPermanent(until.Value), reason) : null;
}

public record RealmCharacterInfo(
    string Name, string Username, int Level, string Class, string Race,
    DateTime LastSaved, bool Online, RealmBanInfo? Ban, string? Guild = null);

public record RealmAccountInfo(
    string Username, bool Online, string? OnlineCharacter,
    RealmBanInfo? Ban, List<RealmCharacterInfo> Characters);

public record AccountBanInfo(string Username, RealmBanInfo Ban);

public record CharacterBanInfo(string Character, string Username, RealmBanInfo Ban);

public record RealmBansInfo(List<AccountBanInfo> Accounts, List<CharacterBanInfo> Characters);

public record OnlinePlayer(string Account, string? Character);

public class BanRequest
{
    /// <summary>Ban length in minutes; omitted or 0 means permanent.</summary>
    [Range(0, 60 * 24 * 365 * 10)]
    public int? Minutes { get; set; }

    [MaxLength(500)]
    public string? Reason { get; set; }
}

public class RenameUserRequest
{
    public string OldUsername { get; set; } = string.Empty;
    public string NewUsername { get; set; } = string.Empty;
}

public class RevokeSessionsRequest
{
    /// <summary>Unix seconds (Auth's clock): tokens issued before this are refused.</summary>
    public long TokensValidAfter { get; set; }
}
