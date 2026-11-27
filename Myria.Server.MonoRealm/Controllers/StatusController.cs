using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Myria.Server.MonoRealm.World;

namespace Myria.Server.MonoRealm.Controllers;

/// <summary>Polled anonymously by the realm-select screen, same shape as the classic realm's:
/// how many players are in the world right now.</summary>
[ApiController]
[Route("api/status")]
[EnableRateLimiting("public")]
public class StatusController(WorldHost world) : ControllerBase
{
    [HttpGet]
    public IActionResult Get() => Ok(new { playerCount = world.PlayerCount });
}
