namespace Myria.Server.MonoRealm.Models;

/// <summary>A friend request (MP8), and once accepted a friendship; one per pair of characters,
/// whichever asked.</summary>
public class MonoFriendship
{
    public int Id { get; set; }
    public int RequesterId { get; set; }
    public MonoCharacter Requester { get; set; } = null!;
    public int AddresseeId { get; set; }
    public MonoCharacter Addressee { get; set; } = null!;
    public bool Accepted { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>One character blocking another (MP8): no whispers, party invites or trades from it.</summary>
public class MonoBlock
{
    public int BlockerId { get; set; }
    public MonoCharacter Blocker { get; set; } = null!;
    public int BlockedId { get; set; }
    public MonoCharacter Blocked { get; set; } = null!;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
