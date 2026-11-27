using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Myria.Server.MonoRealm.Models;
using Myria.Server.MonoRealm.Services;

namespace Myria.Server.MonoRealm.Controllers;

/// <summary>Registered globally: every authenticated call is refused for an account under an
/// operator ban (a ban can't be expressed in Auth's token). Anonymous endpoints pass through.</summary>
public sealed class RejectBannedAccountFilter(BanService bans) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var username = context.HttpContext.User.Identity is { IsAuthenticated: true } id ? id.Name : null;
        if (username is not null && await bans.GetActiveAccountBanAsync(username) is { } ban)
        {
            context.Result = new ObjectResult(new
            {
                code = "AccountBanned",
                message = "This account is banned from this realm" +
                          (Bans.IsPermanent(ban.Until) ? "." : $" until {ban.Until:u}.") +
                          (string.IsNullOrEmpty(ban.Reason) ? "" : $" Reason: {ban.Reason}"),
                bannedUntil = Bans.IsPermanent(ban.Until) ? (DateTime?)null : ban.Until,
                reason = ban.Reason
            })
            { StatusCode = StatusCodes.Status403Forbidden };
            return;
        }
        await next();
    }
}
