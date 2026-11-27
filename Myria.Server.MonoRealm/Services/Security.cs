using System.Net;
using System.Text;

namespace Myria.Server.MonoRealm.Services;

// Ported from the classic realm (Myria.Server.ClassicRealm/Services), which went through the
// 2026-11 security reviews; keep the two in step when one changes.

/// <summary>Every committed placeholder secret starts with "REPLACE_ME".</summary>
public static class ProductionSecrets
{
    public static bool IsPlaceholder(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.TrimStart().StartsWith("REPLACE_ME", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Security events in the same parseable shape as Auth and the classic realm:
/// <c>security &lt;event&gt; user=&lt;name&gt; outcome=&lt;outcome&gt; detail=&lt;text&gt;</c>.
/// Refusals are warnings, allowed operator calls information. Never tokens, secrets or IP addresses.
/// </summary>
public static class SecurityLog
{
    public const string Template = "security {Event} user={User} outcome={Outcome} detail={Detail}";
    public const string Category = "Myria.Server.MonoRealm.Security";

    public static void Warn(ILogger? logger, string evt, string? user, string outcome, string? detail = null) =>
        logger?.LogWarning(Template, evt, Safe(user), Safe(outcome), Safe(detail));

    public static void Info(ILogger? logger, string evt, string? user, string outcome, string? detail = null) =>
        logger?.LogInformation(Template, evt, Safe(user), Safe(outcome), Safe(detail));

    public static ILogger? For(HttpContext? http) =>
        http?.RequestServices?.GetService<ILoggerFactory>()?.CreateLogger(Category);

    /// <summary>Short, fixed reason for a rejected JWT, never the token or the exception text.</summary>
    public static string TokenRejectionReason(Exception exception) => exception switch
    {
        Microsoft.IdentityModel.Tokens.SecurityTokenExpiredException => "expired",
        Microsoft.IdentityModel.Tokens.SecurityTokenNotYetValidException => "not-yet-valid",
        Microsoft.IdentityModel.Tokens.SecurityTokenInvalidSignatureException
            or Microsoft.IdentityModel.Tokens.SecurityTokenSignatureKeyNotFoundException => "invalid-signature",
        Microsoft.IdentityModel.Tokens.SecurityTokenInvalidIssuerException => "wrong-issuer",
        Microsoft.IdentityModel.Tokens.SecurityTokenInvalidAudienceException => "wrong-audience",
        _ => "malformed"
    };

    /// <summary>One token per field: no control characters or whitespace, at most 64 characters.</summary>
    public static string Safe(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "-";
        var sb = new StringBuilder(Math.Min(value.Length, 65));
        foreach (var c in value)
        {
            if (sb.Length == 64) { sb.Append('~'); break; }
            var bad = char.IsControl(c) || char.IsWhiteSpace(c) || c == (char)0x2028 || c == (char)0x2029;
            sb.Append(bad ? '_' : c);
        }
        return sb.ToString();
    }
}

/// <summary>Plain-HTTP endpoints listening beyond this machine (fine on loopback behind a local TLS proxy).</summary>
public static class PlainHttpEndpoints
{
    public static IReadOnlyList<string> ReachableFromNetwork(IConfiguration config)
    {
        var urls = config.GetSection("Kestrel:Endpoints").GetChildren()
            .Select(e => e["Url"])
            .Concat((config["urls"] ?? "").Split(';'))
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(u => u!.Trim());
        return urls.Where(IsPlainAndNotLoopback).Distinct().ToList();
    }

    public static bool IsPlainAndNotLoopback(string url)
    {
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return false;
        var rest = url["http://".Length..];
        var host = rest.StartsWith('[') ? rest[..(rest.IndexOf(']') + 1)] : rest.Split(':', '/')[0];
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return false;
        return !(IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));
    }
}
