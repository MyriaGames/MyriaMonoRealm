using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Myria.Server.MonoRealm.Controllers;

/// <summary>Polled anonymously by the realm-select screen, same shape as the classic realm's.
/// No game connections exist before P2, so nobody is online yet.</summary>
[ApiController]
[Route("api/status")]
[EnableRateLimiting("public")]
public class StatusController : ControllerBase
{
    [HttpGet]
    public IActionResult Get() => Ok(new { playerCount = 0 });
}
