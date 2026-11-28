using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Myria.Mono.Lib.Net;
using Myria.Mono.Lib.Simulation;
using Myria.Server.MonoRealm.Services;

namespace Myria.Server.MonoRealm.World;

/// <summary>
/// The game connection (P2): the client sends intents, <see cref="WorldHost"/> runs them on the
/// world and sends snapshots, events and character updates back. Method names are the shared
/// <see cref="WorldHubNames"/>. Authenticated with the Auth server's JWT (as <c>?access_token=</c>,
/// accepted on /hubs only); banned accounts are refused at connect.
/// </summary>
[Authorize]
public class WorldHub(WorldHost world, BanService bans, ILogger<WorldHub> log) : Hub
{
    private string User_ => Context.User!.Identity!.Name!;

    public override async Task OnConnectedAsync()
    {
        if (await bans.GetActiveAccountBanAsync(User_) is not null)
        {
            log.LogInformation("Refused banned account {User} at the world connection", User_);
            Context.Abort();
            return;
        }
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        await world.LeaveAsync(Context.ConnectionId);
        await base.OnDisconnectedAsync(exception);
    }

    public Task<EnterWorldResult> EnterWorld(string characterName)
        => world.EnterAsync(Context, User_, characterName ?? "");

    public Task LeaveWorld() => world.LeaveAsync(Context.ConnectionId);

    public void Input(InputMessage input) => world.Input(Context.ConnectionId, input);

    public void SetTarget(int? monsterId)
        => world.With(Context.ConnectionId, false, (sim, id) => { sim.SetTarget(id, monsterId); return true; });

    public void StartAutoAttack()
        => world.With(Context.ConnectionId, false, (sim, id) => { sim.StartAutoAttack(id); return true; });

    public void StopAutoAttack()
        => world.With(Context.ConnectionId, false, (sim, id) => { sim.StopAutoAttack(id); return true; });

    /// <summary>Uses one of the character's own skills by id; the answer is the sim's
    /// <see cref="SkillUse"/> (as its name).</summary>
    public string UseSkill(string skillId)
    {
        var result = world.With(Context.ConnectionId, SkillUse.Unavailable, (sim, id) =>
        {
            var p = sim.GetPlayer(id);
            var skill = p?.Character.Skills.FirstOrDefault(s => s.Id == skillId);
            return skill is null ? SkillUse.Unavailable : sim.UseSkill(id, skill);
        });
        return result.ToString();
    }

    public void Respawn() => world.Respawn(Context.ConnectionId);

    /// <summary>Fast travel from the shrine the player stands at to a discovered one; the answer is
    /// the sim's <see cref="TravelResult"/> (as its name).</summary>
    public string TravelTo(int roomId)
        => world.With(Context.ConnectionId, TravelResult.Unavailable, (sim, id) => sim.TravelTo(id, roomId)).ToString();
}
