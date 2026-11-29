using Microsoft.AspNetCore.Http;

namespace Myria.Server.MonoRealm.Services;

/// <summary>
/// Refuses Myria World clients older than this realm (the same rule as Myria.Server.ClassicRealm's
/// and Auth's ClientVersionGate, for the Mono version line): clients only update when they start, so
/// one left running would keep playing an old version against a newer realm. The required version is
/// Clients:MinimumVersion or the installed release (.installed_version next to the server, written by
/// the deploy); without either (local/dev runs) nothing is enforced. Clients send their version in
/// <see cref="Header"/>; none counts as outdated. The answer is 426 with a plain-text explanation the
/// client shows.
/// </summary>
public static class ClientVersionGate
{
    public const string Header = "X-Myria-Client-Version";

    public static Version? Required(string? configured, string? installedMarker) =>
        Parse(configured) ?? Parse(installedMarker);

    public static Version? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !Version.TryParse(text.Trim(), out var v)) return null;
        return new Version(v.Major, v.Minor, Math.Max(0, v.Build));   // compare major.minor.patch only
    }

    public static bool IsOutdated(string? clientVersion, Version required) =>
        Parse(clientVersion) is not { } v || v < required;

    /// <summary>Every game endpoint and the world hub, but not the operator API (/api/admin is called
    /// by the auth server and the admin site, which send no client version) nor the public, read-only
    /// /api/status the website polls for its realm list (the classic realm's gate made the homepage
    /// show every realm "Offline", see web.md).</summary>
    public static bool Applies(PathString path) =>
        (path.StartsWithSegments("/api") || path.StartsWithSegments("/hubs"))
        && !path.StartsWithSegments("/api/admin") && !path.StartsWithSegments("/api/status");

    public static string Message(Version required) =>
        $"Your Myria World is out of date - this realm needs version {required} or newer. " +
        "Close the game and start it again: it installs the update when it starts.";

    public static void Use(WebApplication app, Version? required)
    {
        if (required is null) return;
        app.Logger.LogInformation("Client version gate: Myria World {Version} or newer", required);
        app.Use(async (ctx, next) =>
        {
            if (Applies(ctx.Request.Path) && IsOutdated(ctx.Request.Headers[Header].FirstOrDefault(), required))
            {
                ctx.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
                ctx.Response.ContentType = "text/plain; charset=utf-8";
                await ctx.Response.WriteAsync(Message(required));
                return;
            }
            await next();
        });
    }
}
