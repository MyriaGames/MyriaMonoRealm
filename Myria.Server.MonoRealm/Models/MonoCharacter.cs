namespace Myria.Server.MonoRealm.Models;

/// <summary>
/// One Mono character. This realm is the only writer of its characters (server-authoritative,
/// option A): the client never uploads one, it only sends name/race/class to create and then plays.
/// So the character is stored whole, as one JSON document in Myria.Lib's own save format
/// (<see cref="Data"/>), instead of the classic realm's many child tables that exist to validate
/// client uploads. The columns next to it are copies for listing, lookups and the operator API.
/// </summary>
public class MonoCharacter
{
    public int Id { get; set; }

    /// <summary>The owning account: the Auth server's username (the JWT's name), binary collation,
    /// like the classic realm. "Alice" and "alice" are different accounts.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Globally unique, case-insensitive (NOCASE): other players address characters by name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary><see cref="Services.NameKey"/> of <see cref="Name"/>, unique: decides "taken" with accents
    /// and case ignored ("Émile" vs "emile"), which NOCASE alone (ASCII only) doesn't. Null only for rows
    /// from before it existed until the startup backfill.</summary>
    public string? NameKey { get; set; }

    public string Race { get; set; } = string.Empty;
    public string Class { get; set; } = string.Empty;
    public int Level { get; set; }

    /// <summary>The character in Myria.Lib's save format (see <c>ICharacterCodec</c>).</summary>
    public string Data { get; set; } = string.Empty;

    /// <summary>Where the character stood when last saved in the world (navmesh XZ); null until it
    /// has played. The world places it there again, or in its room if that spot is unusable.</summary>
    public float? PosX { get; set; }
    public float? PosZ { get; set; }

    /// <summary>Room ids of the waypoint shrines the character has discovered, comma-separated. The
    /// realm owns discovery (the client can't claim one), and respawn and fast travel use it.</summary>
    public string DiscoveredWaypoints { get; set; } = string.Empty;

    /// <summary>Navmesh faces the character has explored, comma-separated (the world map reveals
    /// their labels). Recorded by the realm as it walks.</summary>
    public string VisitedFaces { get; set; } = string.Empty;

    /// <summary>The character's player shop (MP6) as JSON (Mono.Lib <c>ShopRules.Serialize</c>: the
    /// stall's place and its stock, items in Lib's format), or null. Kept in this row so moving stock
    /// between bags and shop is one write.</summary>
    public string? Shop { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime LastSaved { get; set; } = DateTime.UtcNow;

    /// <summary>Operator ban of this one character (the account's others stay playable).</summary>
    public DateTime? BannedUntil { get; set; }
    public string? BanReason { get; set; }
}
