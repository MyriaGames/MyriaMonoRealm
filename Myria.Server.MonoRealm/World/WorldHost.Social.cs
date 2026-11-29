using System.Numerics;
using Microsoft.AspNetCore.SignalR;
using Myria.Mono.Lib.Net;
using Myria.Mono.Lib.Simulation;

namespace Myria.Server.MonoRealm.World;

// Chat and parties (P4). Routing decisions happen under the world's lock; the sends after it.
public sealed partial class WorldHost
{
    /// <summary>Longest chat message (the classic realm's limit); longer ones are dropped.</summary>
    public const int ChatMaxLength = 500;
    /// <summary>At most this many messages per <see cref="ChatWindow"/> per player.</summary>
    public const int ChatBurst = 5;
    public static readonly TimeSpan ChatWindow = TimeSpan.FromSeconds(5);

    private readonly Parties _parties = new();

    private readonly record struct Send(string Connection, string Method, object? Payload);

    // ── Chat ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// A chat message from the connection's character: <see cref="ChatChannels.Say"/> to everyone
    /// within sight (<see cref="WorldMessages.PlayerInterestRadius"/>), party, global, or a whisper
    /// to <paramref name="target"/> (a character name). Empty, overlong or unknown-channel messages
    /// are dropped; too many in a row get a notice instead.
    /// </summary>
    public async Task ChatAsync(string connectionId, string channel, string text, string? target)
    {
        var sends = new List<Send>();
        lock (_gate) RouteChat(connectionId, channel, text, target, sends);
        await DispatchAsync(sends);
    }

    private void RouteChat(string connectionId, string channel, string text, string? target, List<Send> sends)
    {
        if (!_byConnection.TryGetValue(connectionId, out var s) || _sim.GetPlayer(s.PlayerId) is not { } me) return;
        text = CleanChat(text);
        if (text.Length == 0 || text.Length > ChatMaxLength || !ChatChannels.IsSendable(channel)) return;
        if (!AllowChat(s)) { sends.Add(Notice(s, ChatCodes.TooFast)); return; }

        var line = new ChatLine(channel, s.Name, text);
        switch (channel)
        {
            case ChatChannels.Say:
                foreach (var other in _sessions.Values)
                    if (_sim.GetPlayer(other.PlayerId) is { } o
                        && Vector2.Distance(o.Position, me.Position) <= WorldMessages.PlayerInterestRadius)
                        sends.Add(new(other.ConnectionId, WorldHubNames.Chat, line));
                break;

            case ChatChannels.Global:
                foreach (var other in _sessions.Values) sends.Add(new(other.ConnectionId, WorldHubNames.Chat, line));
                break;

            case ChatChannels.Party:
                if (_parties.Of(s.PlayerId) is not { } party) { sends.Add(Notice(s, ChatCodes.NotInParty)); break; }
                foreach (int member in party.Members)
                    if (_sessions.TryGetValue(member, out var ms)) sends.Add(new(ms.ConnectionId, WorldHubNames.Chat, line));
                break;

            case ChatChannels.Guild:
                if (s.Guild is not { } guild) { sends.Add(Notice(s, ChatCodes.NotInGuild)); break; }
                foreach (var other in _sessions.Values)
                    if (other.Guild?.GuildId == guild.GuildId) sends.Add(new(other.ConnectionId, WorldHubNames.Chat, line));
                break;

            case ChatChannels.Whisper:
                var to = ByName(target);
                if (to is null) { sends.Add(Notice(s, ChatCodes.NotOnline, target?.Trim() ?? "")); break; }
                if (to == s)    { sends.Add(Notice(s, ChatCodes.CantTargetSelf)); break; }
                if (Blocks(to, s)) { sends.Add(Notice(s, ChatCodes.CantMessage, to.Name)); break; }
                sends.Add(new(to.ConnectionId, WorldHubNames.Chat, line));
                sends.Add(new(s.ConnectionId, WorldHubNames.Chat, line with { To = to.Name }));
                break;
        }
    }

    /// <summary>Trimmed, without control characters (line breaks included).</summary>
    internal static string CleanChat(string? text)
        => new string((text ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();

    private static bool AllowChat(Session s)
    {
        var now = DateTime.UtcNow;
        while (s.ChatTimes.Count > 0 && now - s.ChatTimes.Peek() > ChatWindow) s.ChatTimes.Dequeue();
        if (s.ChatTimes.Count >= ChatBurst) return false;
        s.ChatTimes.Enqueue(now);
        return true;
    }

    // ── Parties ───────────────────────────────────────────────────────────────

    public Task InviteToPartyAsync(string connectionId, string targetName) => PartyAsync(connectionId, (s, sends) =>
    {
        if (ByName(targetName) is not { } to)
            return Parties.Outcome.Tell(s.PlayerId, ChatCodes.NotOnline, targetName?.Trim() ?? "");
        // MP8: an invite to someone who blocks you looks sent and goes nowhere (the classic rule).
        if (Blocks(to, s)) return Parties.Outcome.Tell(s.PlayerId, ChatCodes.InviteSent, to.Name);
        var outcome = _parties.Invite(s.PlayerId, to.PlayerId, NameOf);
        if (_parties.HasInvite(to.PlayerId, s.PlayerId))
            sends.Add(new(to.ConnectionId, WorldHubNames.PartyInvite, s.Name));
        return outcome;
    });

    public Task AcceptPartyInviteAsync(string connectionId)
        => PartyAsync(connectionId, (s, _) => _parties.Accept(s.PlayerId, NameOf, _sessions.ContainsKey));

    public Task DeclinePartyInviteAsync(string connectionId)
        => PartyAsync(connectionId, (s, _) => _parties.Decline(s.PlayerId, NameOf));

    public Task LeavePartyAsync(string connectionId)
        => PartyAsync(connectionId, (s, _) => _parties.Leave(s.PlayerId, NameOf));

    public Task KickFromPartyAsync(string connectionId, string targetName) => PartyAsync(connectionId, (s, _) =>
        ByName(targetName) is { } t ? _parties.Kick(s.PlayerId, t.PlayerId, NameOf)
                                    : Parties.Outcome.Tell(s.PlayerId, ChatCodes.NotAMember, targetName?.Trim() ?? ""));

    public Task TransferPartyLeaderAsync(string connectionId, string targetName) => PartyAsync(connectionId, (s, _) =>
        ByName(targetName) is { } t ? _parties.TransferLeader(s.PlayerId, t.PlayerId, NameOf)
                                    : Parties.Outcome.Tell(s.PlayerId, ChatCodes.NotAMember, targetName?.Trim() ?? ""));

    /// <summary>The leader picks the loot master by name, or clears it (null or empty).</summary>
    public Task SetLootMasterAsync(string connectionId, string? targetName) => PartyAsync(connectionId, (s, _) =>
    {
        if (string.IsNullOrWhiteSpace(targetName)) return _parties.SetLootMaster(s.PlayerId, null, NameOf);
        return ByName(targetName) is { } t ? _parties.SetLootMaster(s.PlayerId, t.PlayerId, NameOf)
                                           : Parties.Outcome.Tell(s.PlayerId, ChatCodes.NotAMember, targetName.Trim());
    });

    private async Task PartyAsync(string connectionId, Func<Session, List<Send>, Parties.Outcome> change)
    {
        var sends = new List<Send>();
        lock (_gate)
        {
            if (!_byConnection.TryGetValue(connectionId, out var s)) return;
            Apply(change(s, sends), sends);
        }
        await DispatchAsync(sends);
    }

    /// <summary>Puts a party change into effect (the sim's party ids) and queues its notices.
    /// Under the lock.</summary>
    private void Apply(Parties.Outcome outcome, List<Send> sends, int? skip = null)
    {
        foreach (int id in outcome.Changed)
        {
            var party = _parties.Of(id);
            _sim.SetParty(id, party?.Id);
            _sim.SetLootMaster(id, party?.LootMaster);
        }
        foreach (var n in outcome.Notices)
            if (n.PlayerId != skip && _sessions.TryGetValue(n.PlayerId, out var to))
                sends.Add(Notice(to, n.Code, n.Args));
    }

    /// <summary>A player leaving the world leaves its party too (under the lock, while its
    /// session still exists, so the others' notices can name it).</summary>
    private List<Send> LeavePartyOnExit(Session s)
    {
        var sends = new List<Send>();
        var outcome = _parties.Leave(s.PlayerId, NameOf);   // also drops a pending invite
        if (outcome.Changed.Count > 0) Apply(outcome, sends, skip: s.PlayerId);
        return sends;
    }

    /// <summary>The party frames' view of <paramref name="viewer"/>'s party, or null. Under the lock.</summary>
    private PartyState? PartyStateFor(SimPlayer viewer)
    {
        if (_parties.Of(viewer.Id) is not { } party) return null;
        var members = new List<PartyMemberState>(party.Members.Count);
        foreach (int id in party.Members)
        {
            if (_sim.GetPlayer(id) is not { } m) continue;
            var c = m.Character;
            bool near = m == viewer || Vector2.Distance(m.Position, viewer.Position) <= WorldMessages.PlayerInterestRadius;
            members.Add(new PartyMemberState(c.Name, c.Class, c.Level, c.CurrentHealth, c.MaxHealth, m.IsDead, near));
        }
        return new PartyState(NameOf(party.Leader), members, party.LootMaster is int lm ? NameOf(lm) : null);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private string NameOf(int playerId) => _sessions.TryGetValue(playerId, out var s) ? s.Name : "?";

    private Session? ByName(string? name)
    {
        name = name?.Trim();
        return string.IsNullOrEmpty(name) ? null
             : _sessions.Values.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private static Send Notice(Session to, string code, params string[] args)
        => new(to.ConnectionId, WorldHubNames.Chat, new ChatLine(ChatChannels.System, null, "", Code: code, Args: args.ToList()));

    private async Task DispatchAsync(List<Send> sends)
    {
        foreach (var (connection, method, payload) in sends)
        {
            try { await _hub.Clients.Client(connection).SendAsync(method, payload); }
            catch (Exception ex) { _log.LogDebug(ex, "Send {Method} failed", method); }
        }
    }
}
