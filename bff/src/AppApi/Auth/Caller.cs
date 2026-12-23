using System.Security.Claims;

namespace AppApi.Auth;

public static class Caller
{
    /// <summary>True for the BFF's own client-credentials token: its subject is the client (RFC 9068).</summary>
    public static bool IsApp(ClaimsPrincipal user) =>
        user.FindFirst("sub")?.Value is { } sub
        && string.Equals(sub, user.FindFirst("azp")?.Value, StringComparison.Ordinal);
}
