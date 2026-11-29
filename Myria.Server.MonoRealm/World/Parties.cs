using Myria.Mono.Lib.Net;

namespace Myria.Server.MonoRealm.World;

/// <summary>
/// The realm's parties (P4), by player id: up to <see cref="MaxSize"/> members, one leader,
/// invitations that expire after <see cref="InviteLifetime"/>. The same rules as the classic
/// realm's PartyService (invite, accept, decline, leave, kick, hand over the lead; a party of one
/// is disbanded), plus an optional loot master (MP5) the leader picks. Not thread-safe: <see cref="WorldHost"/> calls it under the world's lock.
/// Every change answers with what to tell whom, as chat codes (<see cref="ChatCodes"/>).
/// </summary>
public sealed class Parties
{
    public const int MaxSize = 5;
    public static readonly TimeSpan InviteLifetime = TimeSpan.FromSeconds(60);

    public sealed class Party(int id, int leader)
    {
        public int Id { get; } = id;
        public int Leader { get; internal set; } = leader;
        public List<int> Members { get; } = [leader];
        /// <summary>Who gets the members' loot rolls (when it fought too), or null: own rolls.</summary>
        public int? LootMaster { get; internal set; }
    }

    /// <summary>A notice for one player: a chat code and its arguments.</summary>
    public readonly record struct Notice(int PlayerId, string Code, params string[] Args);

    /// <summary>What a change did: the notices to send, and the players whose party changed (the
    /// host updates the sim's <c>PartyId</c> and loot master for them).</summary>
    public sealed record Outcome(List<Notice> Notices, List<int> Changed)
    {
        public static Outcome Tell(int player, string code, params string[] args) => new([new(player, code, args)], []);
    }

    private readonly Dictionary<int, Party> _byPlayer = new();
    private readonly Dictionary<int, (int From, DateTime Expires)> _invites = new();
    private readonly Func<DateTime> _now;
    private int _nextId;

    public Parties(Func<DateTime>? now = null) => _now = now ?? (() => DateTime.UtcNow);

    public Party? Of(int player) => _byPlayer.GetValueOrDefault(player);

    /// <summary><paramref name="from"/> invites <paramref name="to"/>; <paramref name="nameOf"/>
    /// names players in notices. The invitee is told by the host (an invite, not a chat line).</summary>
    public Outcome Invite(int from, int to, Func<int, string> nameOf)
    {
        if (from == to) return Outcome.Tell(from, ChatCodes.CantTargetSelf);
        if (_byPlayer.ContainsKey(to)) return Outcome.Tell(from, ChatCodes.AlreadyInParty, nameOf(to));
        if (_byPlayer.TryGetValue(from, out var party))
        {
            if (party.Leader != from) return Outcome.Tell(from, ChatCodes.NotLeader);
            if (party.Members.Count >= MaxSize) return Outcome.Tell(from, ChatCodes.PartyFull);
        }
        _invites[to] = (from, _now() + InviteLifetime);
        return Outcome.Tell(from, ChatCodes.InviteSent, nameOf(to));
    }

    /// <summary>Whether <paramref name="to"/> has a live invitation from <paramref name="from"/>.</summary>
    public bool HasInvite(int to, int from)
        => _invites.TryGetValue(to, out var i) && i.From == from && i.Expires > _now();

    public Outcome Accept(int player, Func<int, string> nameOf, Func<int, bool> inWorld)
    {
        if (!_invites.Remove(player, out var invite) || invite.Expires <= _now() || !inWorld(invite.From))
            return Outcome.Tell(player, ChatCodes.NoInvite);
        if (_byPlayer.ContainsKey(player)) return Outcome.Tell(player, ChatCodes.AlreadyInParty, nameOf(player));

        if (!_byPlayer.TryGetValue(invite.From, out var party))
        {
            party = new Party(++_nextId, invite.From);
            _byPlayer[invite.From] = party;
        }
        if (party.Members.Count >= MaxSize) return Outcome.Tell(player, ChatCodes.PartyFull);

        party.Members.Add(player);
        _byPlayer[player] = party;
        return new Outcome(party.Members.Select(m => new Notice(m, ChatCodes.Joined, nameOf(player))).ToList(),
                           party.Members.ToList());
    }

    public Outcome Decline(int player, Func<int, string> nameOf)
    {
        if (!_invites.Remove(player, out var invite)) return Outcome.Tell(player, ChatCodes.NoInvite);
        return Outcome.Tell(invite.From, ChatCodes.InviteDeclined, nameOf(player));
    }

    /// <summary>Leaves the party (also when leaving the world). The lead passes to the next member.</summary>
    public Outcome Leave(int player, Func<int, string> nameOf)
    {
        _invites.Remove(player);
        if (!_byPlayer.TryGetValue(player, out var party)) return Outcome.Tell(player, ChatCodes.NotInParty);
        return Remove(party, player, ChatCodes.Left, nameOf);
    }

    public Outcome Kick(int leader, int target, Func<int, string> nameOf)
    {
        if (!_byPlayer.TryGetValue(leader, out var party)) return Outcome.Tell(leader, ChatCodes.NotInParty);
        if (party.Leader != leader) return Outcome.Tell(leader, ChatCodes.NotLeader);
        if (leader == target) return Outcome.Tell(leader, ChatCodes.CantTargetSelf);
        if (!party.Members.Contains(target)) return Outcome.Tell(leader, ChatCodes.NotAMember, nameOf(target));

        var outcome = Remove(party, target, ChatCodes.Kicked, nameOf);
        outcome.Notices.Add(new Notice(target, ChatCodes.YouWereKicked));
        return outcome;
    }

    public Outcome TransferLeader(int leader, int target, Func<int, string> nameOf)
    {
        if (!_byPlayer.TryGetValue(leader, out var party)) return Outcome.Tell(leader, ChatCodes.NotInParty);
        if (party.Leader != leader) return Outcome.Tell(leader, ChatCodes.NotLeader);
        if (leader == target) return Outcome.Tell(leader, ChatCodes.CantTargetSelf);
        if (!party.Members.Contains(target)) return Outcome.Tell(leader, ChatCodes.NotAMember, nameOf(target));

        party.Leader = target;
        return new Outcome(party.Members.Select(m => new Notice(m, ChatCodes.NewLeader, nameOf(target))).ToList(), []);
    }

    /// <summary>
    /// The leader names the loot master (MP5), or with null goes back to everyone rolling their own
    /// loot. The loot master must be a member; it gets the members' loot rolls of kills it fought in.
    /// </summary>
    public Outcome SetLootMaster(int leader, int? target, Func<int, string> nameOf)
    {
        if (Of(leader) is not { } party) return Outcome.Tell(leader, ChatCodes.NotInParty);
        if (party.Leader != leader) return Outcome.Tell(leader, ChatCodes.NotLeader);
        if (target is int t && !party.Members.Contains(t)) return Outcome.Tell(leader, ChatCodes.NotAMember, nameOf(t));
        party.LootMaster = target;
        var notices = party.Members.Select(m => target is int who
            ? new Notice(m, ChatCodes.LootMasterSet, nameOf(who))
            : new Notice(m, ChatCodes.LootMasterOff)).ToList();
        return new Outcome(notices, party.Members.ToList());
    }

    private Outcome Remove(Party party, int player, string code, Func<int, string> nameOf)
    {
        party.Members.Remove(player);
        _byPlayer.Remove(player);
        var notices = party.Members.Select(m => new Notice(m, code, nameOf(player))).ToList();
        var changed = new List<int> { player };

        if (party.Members.Count < 2)
        {
            // A party of one is no party.
            foreach (int last in party.Members)
            {
                _byPlayer.Remove(last);
                notices.Add(new Notice(last, ChatCodes.Disbanded));
                changed.Add(last);
            }
            party.Members.Clear();
        }
        else
        {
            if (party.Leader == player)
            {
                party.Leader = party.Members[0];
                notices.AddRange(party.Members.Select(m => new Notice(m, ChatCodes.NewLeader, nameOf(party.Leader))));
            }
            if (party.LootMaster == player)
            {
                // The loot master left: back to own rolls until the leader picks another.
                party.LootMaster = null;
                notices.AddRange(party.Members.Select(m => new Notice(m, ChatCodes.LootMasterOff)));
                changed.AddRange(party.Members);
            }
        }
        return new Outcome(notices, changed);
    }
}
